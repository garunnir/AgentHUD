using AgentHud.Discovery;
using AgentHud.Models;

namespace AgentHud.Sessions;

// Paseo 실시간 스트림과 로컬 보완 스캔(헤드리스·외부/누락 활성 세션)의 병합·중복 제거 전담
public sealed class SessionMerger
{
    private readonly object _gate = new();
    private IReadOnlyList<AgentSession> _paseoSessions = [];
    private IReadOnlyList<AgentSession> _localFound = [];
    private IReadOnlySet<string> _currentPaseoNativeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _removedPaseoNativeKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _headlessIds = [];
    private readonly HashSet<string> _fallbackIds = [];

    public void Reset()
    {
        lock (_gate)
        {
            _paseoSessions = [];
            _localFound = [];
            _currentPaseoNativeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _removedPaseoNativeKeys.Clear();
            _headlessIds.Clear();
            _fallbackIds.Clear();
        }
    }

    public IReadOnlyList<AgentSession> UpdatePaseo(IReadOnlyList<AgentSession> sessions, IReadOnlySet<string> knownNativeKeys)
    {
        lock (_gate)
        {
            _paseoSessions = sessions;
            foreach (var old in _currentPaseoNativeKeys)
                if (!knownNativeKeys.Contains(old)) _removedPaseoNativeKeys.Add(old);
            foreach (var current in knownNativeKeys)
                _removedPaseoNativeKeys.Remove(current);
            _currentPaseoNativeKeys = knownNativeKeys;
            return BuildMergedUnlocked();
        }
    }

    public IReadOnlyList<AgentSession> UpdateLocal(IReadOnlyList<AgentSession> localFound)
    {
        lock (_gate)
        {
            _localFound = localFound;
            foreach (var session in localFound)
            {
                if (session.IsHeadless) _headlessIds.Add(session.Id);
                else if (session.IsActive) _headlessIds.Remove(session.Id);
            }
            var foundIds = localFound.Select(x => x.Id).ToHashSet();
            _headlessIds.IntersectWith(foundIds);
            _fallbackIds.IntersectWith(foundIds);
            return BuildMergedUnlocked();
        }
    }

    private IReadOnlyList<AgentSession> BuildMergedUnlocked()
    {
        var merged = new List<AgentSession>(_paseoSessions.Count + _localFound.Count);
        merged.AddRange(_paseoSessions);
        foreach (var session in _localFound)
        {
            if (IsKnownByPaseoUnlocked(session))
            {
                _fallbackIds.Remove(session.Id);
                continue;
            }
            if (_headlessIds.Contains(session.Id))
            {
                merged.Add(session with { IsHeadless = true });
                continue;
            }
            if (session.IsActive) _fallbackIds.Add(session.Id);
            if (_fallbackIds.Contains(session.Id)) merged.Add(session);
        }
        return merged;
    }

    private bool IsKnownByPaseoUnlocked(AgentSession session)
    {
        var activeWork = session.State is AgentState.Working or AgentState.Thinking
            or AgentState.WaitingForInput or AgentState.WaitingForApproval or AgentState.Starting;

        bool Matches(string? conversationId)
        {
            if (conversationId is not { Length: > 0 }) return false;
            var key = PaseoMapper.NativeKey(session.AgentType, conversationId);
            // 현재 Paseo가 들고 있는 에이전트는 무조건 제외. 방금 remove(아카이브 등)된 에이전트는
            // Idle/Stopped 잔상(Codex 5분 창 등)만 막고, 외부에서 실제로 다시 작업하면 표시
            return _currentPaseoNativeKeys.Contains(key) || (!activeWork && _removedPaseoNativeKeys.Contains(key));
        }

        var parentId = session.ParentSessionId is { } parent && parent.IndexOf(':') is >= 0 and var sep
            ? parent[(sep + 1)..] : null;
        return Matches(session.ConversationId) || Matches(parentId);
    }
}
