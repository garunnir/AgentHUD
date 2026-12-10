using AgentHud.Models;

namespace AgentHud.Sessions;

public sealed record SessionTransitionEvent(AgentSession Session, AgentState State, TimeSpan? TurnElapsed);

public sealed record SkippedTransitionLog(AgentSession Session, AgentState State, string Reason);

public sealed record HeadlessGroupSummary(
    AgentType AgentType,
    int RunningCount,
    IReadOnlyList<AgentSession> Running,
    IReadOnlyList<AgentSession> RecentCompleted,
    bool HasProblem);

public sealed record SessionSnapshot(
    IReadOnlyList<AgentSession> All,
    IReadOnlyList<AgentSession> Visible,
    IReadOnlyList<HeadlessGroupSummary> HeadlessGroups,
    IReadOnlySet<AgentType> ShownAgents,
    int ActiveVisibleCount,
    int HiddenCount,
    IReadOnlyList<SessionTransitionEvent> Transitions,
    IReadOnlyList<SkippedTransitionLog> SkippedTransitions,
    IReadOnlyList<AgentSession> DueLimitResets,
    bool ShouldInhibitSleep)
{
    public static SessionSnapshot Empty { get; } = new(
        [], [], [], new HashSet<AgentType>(), 0, 0, [], [], [], false);
}

// HUD 세션 상태의 단일 진실 원천:
// 완료 추적(5분), 정렬, 헤드리스 고정·묶음, 숨김(×) 관리, 상태 전이 알림 감지, 한도 리셋 알림, 절전 방지 판정을 일관되게 계산한다.
public sealed class SessionStore
{
    public static readonly TimeSpan UnreadCompletionWindow = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan RecentActivityVisibleWindow = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan HeadlessRecentWindow = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan NotificationFreshnessWindow = TimeSpan.FromSeconds(60);

    private readonly TimeProvider _time;
    private readonly TurnTimer _turns;
    private readonly RateLimitNotifier _limitNotifier;
    private readonly object _gate = new();

    private Dictionary<string, AgentSession> _sessions = [];
    private readonly Dictionary<string, AgentState> _dismissed = [];
    private readonly Dictionary<string, AgentState> _lastStates = [];
    private readonly HashSet<string> _headlessIds = [];
    private bool _notificationsPrimed;

    private bool _notifyVisibleOnly = true;
    private SessionSnapshot _current = SessionSnapshot.Empty;

    public SessionStore(TimeProvider? timeProvider = null)
    {
        _time = timeProvider ?? TimeProvider.System;
        _turns = new TurnTimer(_time);
        _limitNotifier = new RateLimitNotifier(_time);
    }

    public event Action<SessionSnapshot>? Updated;

    public SessionSnapshot Current { get { lock (_gate) return _current; } }

    public bool NotifyLimitReset
    {
        get { lock (_gate) return _limitNotifier.Enabled; }
        set { lock (_gate) _limitNotifier.Enabled = value; }
    }

    public bool NotifyVisibleOnly
    {
        get { lock (_gate) return _notifyVisibleOnly; }
        set { lock (_gate) _notifyVisibleOnly = value; }
    }

    // 출처 전환(로컬 ↔ Paseo) 시 새 출처의 첫 목록이 한꺼번에 알림으로 울리지 않도록 준비 상태를 초기화한다
    public void ResetNotificationPriming()
    {
        lock (_gate) _notificationsPrimed = false;
    }

    public IReadOnlyList<AgentSession> GetAllAgents() { lock (_gate) return _current.All; }
    public IReadOnlyList<AgentSession> GetActiveAgents() => GetAllAgents().Where(x => x.IsActive).ToArray();
    public IReadOnlyList<AgentSession> GetByAgentType(AgentType type) => GetAllAgents().Where(x => x.AgentType == type).ToArray();
    public AgentSession? GetByProcessId(int pid) => GetAllAgents().FirstOrDefault(x => x.ProcessId == pid);
    public AgentSession? FindSession(string id) => GetAllAgents().FirstOrDefault(x => x.Id == id);

    public SessionSnapshot Register(AgentSession session) => Update(session);

    public SessionSnapshot Update(AgentSession session)
    {
        SessionSnapshot snapshot;
        lock (_gate)
        {
            _sessions[session.Id] = TrackCompletionUnlocked(session);
            snapshot = BuildSnapshotUnlocked(emitTransitions: true);
        }
        Updated?.Invoke(snapshot);
        return snapshot;
    }

    public bool Remove(string id)
    {
        SessionSnapshot snapshot;
        lock (_gate)
        {
            if (!_sessions.Remove(id)) return false;
            snapshot = BuildSnapshotUnlocked(emitTransitions: false);
        }
        Updated?.Invoke(snapshot);
        return true;
    }

    // retainUnread=false: 세션 출처가 바뀔 때(로컬 파일 ↔ Paseo) 이전 출처의 완료 표시를 남기지 않음
    public SessionSnapshot Replace(IEnumerable<AgentSession> sessions, bool retainUnread = true)
    {
        var latest = sessions.GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.LastActivityAt).First());
        SessionSnapshot snapshot;
        lock (_gate)
        {
            var tracked = latest.ToDictionary(x => x.Key, x => TrackCompletionUnlocked(x.Value));
            foreach (var previous in _sessions.Values.Where(x => retainUnread && x.HasUnreadCompletion && !tracked.ContainsKey(x.Id)))
            {
                var retained = TrackCompletionUnlocked(previous with { IsActive = false });
                if (retained.HasUnreadCompletion) tracked[previous.Id] = retained;
            }
            _sessions = tracked;
            snapshot = BuildSnapshotUnlocked(emitTransitions: true);
        }
        Updated?.Invoke(snapshot);
        return snapshot;
    }

    public void AcknowledgeCompletion(string id)
    {
        SessionSnapshot? snapshot = null;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(id, out var session) || !session.HasUnreadCompletion) return;
            _sessions[id] = session with { HasUnreadCompletion = false, CompletionDetectedAt = null };
            snapshot = BuildSnapshotUnlocked(emitTransitions: false);
        }
        if (snapshot is not null) Updated?.Invoke(snapshot);
    }

    public void Dismiss(string id)
    {
        SessionSnapshot snapshot;
        lock (_gate)
        {
            if (_sessions.TryGetValue(id, out var session))
            {
                // 완료 표시는 확인 처리해 숨긴 직후 다시 나타나지 않게 함
                _dismissed[id] = session.HasUnreadCompletion ? AgentState.Idle : session.DisplayState;
                if (session.HasUnreadCompletion)
                    _sessions[id] = session with { HasUnreadCompletion = false, CompletionDetectedAt = null };
            }
            snapshot = BuildSnapshotUnlocked(emitTransitions: false);
        }
        Updated?.Invoke(snapshot);
    }

    public void ResetDismissed()
    {
        SessionSnapshot snapshot;
        lock (_gate)
        {
            if (_dismissed.Count == 0) return;
            _dismissed.Clear();
            snapshot = BuildSnapshotUnlocked(emitTransitions: false);
        }
        Updated?.Invoke(snapshot);
    }

    private AgentSession TrackCompletionUnlocked(AgentSession session)
    {
        _sessions.TryGetValue(session.Id, out var previous);
        if (session.State is AgentState.Starting or AgentState.Working or AgentState.Thinking
            or AgentState.Monitoring or AgentState.WaitingForInput or AgentState.WaitingForApproval)
            return session with { HasUnreadCompletion = false, CompletionDetectedAt = null };

        var now = _time.GetUtcNow();
        if (session.State == AgentState.Idle && (session.HasBackgroundTasks || session.WakeupAt > now.UtcDateTime))
            return session with { HasUnreadCompletion = false, CompletionDetectedAt = null };

        var completed = session.State is AgentState.Idle or AgentState.Completed
            && previous?.State is AgentState.Working or AgentState.Thinking or AgentState.Monitoring or AgentState.WaitingForApproval;
        var newlyCompleted = completed || (session.State == AgentState.Completed && previous?.State != AgentState.Completed);
        var detectedAt = newlyCompleted ? now : previous?.CompletionDetectedAt;
        var unread = (previous?.HasUnreadCompletion == true || newlyCompleted)
            && detectedAt is { } time && now - time < UnreadCompletionWindow;

        return session with { HasUnreadCompletion = unread, CompletionDetectedAt = unread ? detectedAt : null };
    }

    private SessionSnapshot BuildSnapshotUnlocked(bool emitTransitions)
    {
        var nowUtc = _time.GetUtcNow().UtcDateTime;
        // 백그라운드(Paseo background 에이전트·Monitoring 상태) 세션은 일반 세션 뒤에 정렬한다
        var all = _sessions.Values
            .OrderBy(x => x.IsBackground || x.DisplayState == AgentState.Monitoring ? 1 : 0)
            .ThenByDescending(x => x.LastActivityAt.ToUniversalTime())
            .ThenByDescending(x => x.StartedAt)
            .ToArray();

        // 헤드리스(claude -p, codex exec)는 한 번 헤드리스로 본 대화가 대화형으로 재개될 때까지 헤드리스로 유지
        foreach (var s in all)
        {
            if (s.IsHeadless) _headlessIds.Add(s.Id);
            else if (s.IsActive) _headlessIds.Remove(s.Id);
        }
        _headlessIds.IntersectWith(all.Select(x => x.Id));

        var headless = all.Where(x => _headlessIds.Contains(x.Id)).ToArray();
        var interactive = all.Where(x => !_headlessIds.Contains(x.Id)).ToArray();

        var headlessGroups = BuildHeadlessGroups(headless, nowUtc);
        var (transitions, skipped) = emitTransitions
            ? DetectTransitionsUnlocked(interactive, nowUtc)
            : (Array.Empty<SessionTransitionEvent>(), Array.Empty<SkippedTransitionLog>());

        // 숨긴 세션은 초기화 전까지 숨기되, 새로 대기·완료 상태가 되면 다시 표시
        foreach (var (id, seen) in _dismissed.ToArray())
        {
            if (all.FirstOrDefault(x => x.Id == id) is not { } s) _dismissed.Remove(id);
            else if (s.DisplayState != seen && NeedsAttention(s.DisplayState)) _dismissed.Remove(id);
            else _dismissed[id] = s.DisplayState;
        }

        var visible = interactive
            .Where(x => !_dismissed.ContainsKey(x.Id)
                && (x.HasUnreadCompletion || x.IsActive || nowUtc - x.LastActivityAt.ToUniversalTime() < RecentActivityVisibleWindow))
            .ToArray();

        var shownAgents = visible
            .Concat(headless.Where(x => x.IsActive))
            .Select(x => x.AgentType)
            .ToHashSet();

        var dueResets = emitTransitions
            ? _limitNotifier.TakeDue(_notifyVisibleOnly ? visible : interactive)
            : [];

        var inhibitSleep = all.Any(x => x.DisplayState is AgentState.Working or AgentState.Thinking or AgentState.Monitoring);

        var snapshot = new SessionSnapshot(
            All: all,
            Visible: visible,
            HeadlessGroups: headlessGroups,
            ShownAgents: shownAgents,
            ActiveVisibleCount: visible.Count(x => x.IsActive),
            HiddenCount: _dismissed.Count,
            Transitions: transitions,
            SkippedTransitions: skipped,
            DueLimitResets: dueResets,
            ShouldInhibitSleep: inhibitSleep);

        // Current에는 엣지 트리거 이벤트를 비워 두고 최신 상태만 보관한다
        _current = snapshot with { Transitions = [], SkippedTransitions = [], DueLimitResets = [] };
        return snapshot;
    }

    private static HeadlessGroupSummary[] BuildHeadlessGroups(AgentSession[] headless, DateTime nowUtc)
    {
        var recent = headless
            .Where(x => !x.IsActive && nowUtc - x.LastActivityAt.ToUniversalTime() < HeadlessRecentWindow)
            .ToArray();
        return headless
            .Where(x => x.IsActive)
            .GroupBy(x => x.AgentType)
            .OrderBy(g => g.Key)
            .Select(g =>
            {
                var running = g.ToArray();
                var done = recent.Where(x => x.AgentType == g.Key).ToArray();
                var problem = running.Concat(done).Any(x => x.DisplayState is AgentState.Error or AgentState.RateLimited);
                return new HeadlessGroupSummary(g.Key, running.Length, running, done, problem);
            })
            .ToArray();
    }

    private (SessionTransitionEvent[] Events, SkippedTransitionLog[] Skipped) DetectTransitionsUnlocked(AgentSession[] interactive, DateTime nowUtc)
    {
        var events = new List<SessionTransitionEvent>();
        var skipped = new List<SkippedTransitionLog>();
        var seen = new HashSet<string>();

        foreach (var s in interactive)
        {
            seen.Add(s.Id);
            var state = s.DisplayState;
            var known = _lastStates.TryGetValue(s.Id, out var prev);
            _lastStates[s.Id] = state;
            var elapsed = _turns.Observe(s.Id, state, _notificationsPrimed);

            if (!_notificationsPrimed || (known && prev == state)) continue;
            if (!NeedsAttention(state)) continue;

            var age = nowUtc - s.LastActivityAt.ToUniversalTime();
            if (s.ParentSessionId is not null)
            {
                skipped.Add(new(s, state, "subagent"));
                continue;
            }
            if (age > NotificationFreshnessWindow)
            {
                skipped.Add(new(s, state, $"last activity {age.TotalSeconds:0}s ago"));
                continue;
            }
            events.Add(new(s, state, elapsed));
        }

        foreach (var id in _lastStates.Keys.Where(id => !seen.Contains(id)).ToArray())
        {
            _lastStates.Remove(id);
            _turns.Forget(id);
        }

        // 출처 전환 중의 빈 목록으로는 준비 완료로 보지 않음
        _notificationsPrimed |= interactive.Length > 0;
        return (events.ToArray(), skipped.ToArray());
    }

    public static bool NeedsAttention(AgentState state) =>
        state is AgentState.WaitingForInput or AgentState.WaitingForApproval or AgentState.Completed;
}
