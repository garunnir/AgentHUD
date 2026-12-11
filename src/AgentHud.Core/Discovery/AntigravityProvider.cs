using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AgentHud.Models;
using Microsoft.Data.Sqlite;

namespace AgentHud.Discovery;

// Antigravity CLI(agy, Windows 2026-11-30 빌드)와 VS Code 확장(google.google-antigravity 1.13.0,
// `agy --hub --app_data_dir=antigravity`)에서 확인:
//   - VS Code 확장: ~/.gemini/antigravity/   (workspace_uris가 file:///z%3A/... 형태, 대화 URI 지원)
//   - CLI:         ~/.gemini/antigravity-cli/
// 두 루트 모두 conversation_summaries.db의 conversation_summaries 한 행이 대화 하나.
// status는 CASCADE_RUN_STATUS_{IDLE,RUNNING,BUSY,CANCELING,WAITING_FOR_USER,WAITING_FOR_APPROVAL},
// not_fully_idle은 서브에이전트·백그라운드 작업이 아직 도는 중(Monitoring),
// parent_conversation_id가 있으면 서브에이전트(목록에서는 숨김).
// 요약 행은 실행 중에는 늦게(headless `agy -p`는 끝난 뒤에야) 쓰이므로, 대화 DB(conversations/<id>.db)가 열려
// 있다는 표시인 -wal 파일로 실행 중인 대화를 보충한다. VS Code 확장 등이 열어 둔 대화는 presence/<id>.lock에
// OS 파일 잠금을 쥐고 있으므로 Idle이어도 활성(IsActive)으로 표시한다.
// `ask_question` 대기는 요약 status가 RUNNING 그대로이므로 brain/<id>/.system_generated/logs/transcript.jsonl의
// 미완료 ask_question 호출로 WaitingForInput(노란색)을 잡는다(2026-12-01 Windows 빌드에서 확인).
public sealed class AntigravityProvider : IAgentProvider
{
    private const string Prefix = "antigravity:";
    // -wal은 이 시간 안에 갱신된 것만 실행 중으로 본다(비정상 종료로 남은 오래된 -wal 배제)
    private static readonly TimeSpan LiveWalWindow = TimeSpan.FromMinutes(10);
    private readonly (string Root, bool IsVsCode)[] _roots;
    private readonly TimeProvider _time;
    private readonly Func<bool> _agyRunning;
    // 실행 중 대화의 워크스페이스·제목은 바뀌지 않으므로 한 번만 읽는다
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Project, string? Title, bool Subagent)> _liveInfo = new(StringComparer.OrdinalIgnoreCase);
    // transcript.jsonl별 미완료 ask_question 캐시(크기·수정시각이 같으면 재파싱 생략)
    private readonly Dictionary<string, (long Length, DateTime Modified, bool Pending)> _transcriptQuestions = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan CompletedWindow = TimeSpan.FromMinutes(2);
    public AgentType AgentType => AgentType.Antigravity;
    public IEnumerable<string> WatchRoots { get; }
    public TimeSpan ActiveWindow { get; set; } = TimeSpan.FromHours(1);

    public AntigravityProvider(string home, TimeProvider? time = null, Func<bool>? agyRunning = null)
    {
        var gemini = Path.Combine(home, ".gemini");
        // VS Code 루트를 먼저 스캔해 양쪽 DB에 같은 대화(마이그레이션 복사본 등)가 동률로 있을 때 대화 URI를 유지한다
        _roots = [(Path.Combine(gemini, "antigravity"), true), (Path.Combine(gemini, "antigravity-cli"), false)];
        WatchRoots = _roots.Select(x => x.Root).ToArray();
        _time = time ?? TimeProvider.System;
        _agyRunning = agyRunning ?? (() => { var p = Process.GetProcessesByName("agy"); foreach (var x in p) x.Dispose(); return p.Length > 0; });
    }

    public async Task<IReadOnlyList<AgentSession>> DiscoverAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = _time.GetUtcNow().UtcDateTime;
        bool? running = null;
        bool Running() => running ??= _agyRunning();
        var byId = new Dictionary<string, AgentSession>(StringComparer.OrdinalIgnoreCase);
        var liveKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenTranscripts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (root, isVsCode) in _roots)
            await DiscoverRootAsync(root, isVsCode, now, Running, byId, liveKeys, seenTranscripts, cancellationToken);
        foreach (var stale in _liveInfo.Keys.Where(k => !liveKeys.Contains(k)).ToArray()) _liveInfo.TryRemove(stale, out _);
        foreach (var stale in _transcriptQuestions.Keys.Where(k => !seenTranscripts.Contains(k)).ToArray()) _transcriptQuestions.Remove(stale);
        return byId.Values.ToArray();
    }

    private async Task DiscoverRootAsync(string root, bool isVsCode, DateTime now, Func<bool> running, Dictionary<string, AgentSession> byId, HashSet<string> liveKeys, HashSet<string> seenTranscripts, CancellationToken cancellationToken)
    {
        var database = Path.Combine(root, "conversation_summaries.db");
        var conversations = Path.Combine(root, "conversations");
        var wal = LiveWal(conversations, now);
        if (File.Exists(database))
        {
            try
            {
                using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = database, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1 }.ToString());
                await db.OpenAsync(cancellationToken);
                using var command = db.CreateCommand();
                command.CommandText = """
                    SELECT conversation_id, title, preview, last_modified_time, workspace_uris, status, parent_conversation_id, not_fully_idle, killed, last_user_input_time
                    FROM conversation_summaries ORDER BY last_modified_time DESC LIMIT 100
                    """;
                using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    var id = reader.GetString(0);
                    if (string.IsNullOrWhiteSpace(id) || ParseTime(reader.GetValue(3)) is not { } updated) continue;
                    // 요약보다 뒤에 대화 DB가 쓰였으면 요약이 아직 못 따라온 실행 중 대화
                    var walAfter = wal.TryGetValue(id, out var walAt) && walAt > updated.AddSeconds(1);
                    wal.Remove(id);
                    if (now - updated > ActiveWindow && !walAfter) continue;
                    // 서브에이전트(image-generator 등)는 따로 줄을 만들지 않는다. 도는 동안 부모가 not_fully_idle로 작업 중을 유지
                    if (reader.GetString(6).Length > 0) continue;
                    if (ProjectPath(reader.GetString(4)) is not { } project) continue;
                    var killed = reader.GetInt64(8) != 0;
                    var rawStatus = reader.GetString(5);
                    var waitingApproval = !killed && rawStatus == "CASCADE_RUN_STATUS_WAITING_FOR_APPROVAL";
                    var waitingInput = !killed && rawStatus is "CASCADE_RUN_STATUS_WAITING_FOR_USER" or "CASCADE_RUN_STATUS_WAITING";
                    var working = !killed && !waitingApproval && !waitingInput
                        && (walAfter || rawStatus is "CASCADE_RUN_STATUS_RUNNING" or "CASCADE_RUN_STATUS_BUSY" or "CASCADE_RUN_STATUS_CANCELING");
                    var monitoring = !killed && !waitingApproval && !waitingInput && !working && reader.GetInt64(7) != 0;
                    // 프로세스가 죽으면 RUNNING/not_fully_idle/대기 상태가 그대로 남으므로 agy가 하나라도 떠 있을 때만 진행 중으로 본다
                    var activeRun = (waitingApproval || waitingInput || working || monitoring) && running();
                    if (!activeRun) waitingApproval = waitingInput = working = monitoring = false;
                    var open = !killed && (activeRun || (running() && IsPresenceLocked(root, id)));
                    var questionAt = DateTime.MinValue;
                    if (open && !waitingApproval && !waitingInput && HasPendingQuestion(root, id, out questionAt, seenTranscripts))
                    {
                        waitingInput = true;
                        working = monitoring = false;
                    }
                    // 방금 끝난 대화만 Completed(초록 체크). 오래전에 끝난 대화는 HUD 시작 시 한꺼번에 완료로 뜨지 않게 Idle
                    var state = killed ? AgentState.Stopped
                        : waitingApproval ? AgentState.WaitingForApproval
                        : waitingInput ? AgentState.WaitingForInput
                        : working ? AgentState.Working
                        : monitoring ? AgentState.Monitoring
                        : now - updated < CompletedWindow ? AgentState.Completed : AgentState.Idle;
                    var lastActivity = updated;
                    if ((working || waitingInput || waitingApproval) && walAt > lastActivity) lastActivity = walAt;
                    if (waitingInput && questionAt > lastActivity) lastActivity = questionAt;
                    var title = reader.GetString(1);
                    if (string.IsNullOrWhiteSpace(title)) title = FirstLine(reader.GetString(2));
                    Merge(byId, new AgentSession
                    {
                        Id = Prefix + id, AgentType = AgentType, State = state,
                        ProjectPath = GitRoot.Find(project) ?? project, WorktreePath = project,
                        SessionTitle = title, StartedAt = ParseTime(reader.GetValue(9)) is { Year: > 1 } input ? input : updated,
                        LastActivityAt = lastActivity, IsActive = open,
                        SupportsConversationUri = isVsCode
                    });
                }
            }
            catch (SqliteException) { } // 스키마가 바뀌었거나 잠김: 실행 중 대화만이라도 보여 주고 다음 주기에 다시
        }
        // 요약 행이 아직 없는 실행 중 대화(headless 실행 중 등)
        foreach (var (id, walAt) in wal)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = root + "\0" + id;
            liveKeys.Add(key);
            if (!running()) continue;
            if (!_liveInfo.TryGetValue(key, out var info))
            {
                if (IsSubagent(root, id)) { _liveInfo[key] = ("", null, true); continue; }
                if (await ReadWorkspaceAsync(Path.Combine(conversations, id + ".db"), cancellationToken) is not { } project) continue;
                _liveInfo[key] = info = (project, ReadFirstRequest(root, id), false);
            }
            if (info.Subagent) continue;
            var pendingQuestion = HasPendingQuestion(root, id, out var liveQuestionAt, seenTranscripts);
            Merge(byId, new AgentSession
            {
                Id = Prefix + id, AgentType = AgentType, State = pendingQuestion ? AgentState.WaitingForInput : AgentState.Working,
                ProjectPath = GitRoot.Find(info.Project) ?? info.Project, WorktreePath = info.Project,
                SessionTitle = info.Title, StartedAt = File.GetCreationTimeUtc(Path.Combine(conversations, id + ".db-wal")),
                LastActivityAt = pendingQuestion && liveQuestionAt > walAt ? liveQuestionAt : walAt, IsActive = true,
                SupportsConversationUri = isVsCode
            });
        }
    }

    private static void Merge(Dictionary<string, AgentSession> byId, AgentSession candidate)
    {
        if (!byId.TryGetValue(candidate.Id, out var existing)) { byId[candidate.Id] = candidate; return; }
        static int Rank(AgentSession s) => s.State switch
        {
            AgentState.WaitingForApproval => 5,
            AgentState.WaitingForInput => 4,
            AgentState.Working => 3,
            AgentState.Monitoring => 2,
            _ => s.IsActive ? 1 : 0
        };
        if ((Rank(candidate), candidate.LastActivityAt).CompareTo((Rank(existing), existing.LastActivityAt)) > 0) byId[candidate.Id] = candidate;
    }

    // brain/<id>/.system_generated/logs/transcript.jsonl에 아직 결과가 기록되지 않은 ask_question이 있으면 입력 대기
    private bool HasPendingQuestion(string root, string id, out DateTime updatedAt, HashSet<string> seenTranscripts)
    {
        updatedAt = DateTime.MinValue;
        var path = Path.Combine(root, "brain", id, ".system_generated", "logs", "transcript.jsonl");
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return false;
            seenTranscripts.Add(path);
            updatedAt = info.LastWriteTimeUtc;
            if (_transcriptQuestions.TryGetValue(path, out var cached) && cached.Length == info.Length && cached.Modified == info.LastWriteTimeUtc)
                return cached.Pending;
            var pending = ReadPendingQuestion(path);
            _transcriptQuestions[path] = (info.Length, info.LastWriteTimeUtc, pending);
            return pending;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool ReadPendingQuestion(string path)
    {
        var pendingSteps = new HashSet<int>();
        var pendingUnindexed = 0;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            if (pendingSteps.Count == 0 && pendingUnindexed == 0 && !line.Contains("\"ask_question\"", StringComparison.Ordinal))
                continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                var type = GetString(root, "type");
                if (type == "PLANNER_RESPONSE")
                {
                    pendingSteps.Clear();
                    pendingUnindexed = 0;
                    if (!root.TryGetProperty("tool_calls", out var calls) || calls.ValueKind != JsonValueKind.Array) continue;
                    var baseIndex = 0;
                    var hasIndex = root.TryGetProperty("step_index", out var stepProp) && stepProp.TryGetInt32(out baseIndex);
                    var hasAsk = false;
                    var index = 0;
                    foreach (var call in calls.EnumerateArray())
                    {
                        if (GetString(call, "name") == "ask_question")
                        {
                            hasAsk = true;
                            if (hasIndex) pendingSteps.Add(baseIndex + 1 + index);
                        }
                        index++;
                    }
                    if (!hasIndex && hasAsk) pendingUnindexed = index;
                }
                else if (type is "USER_INPUT" or "SYSTEM_MESSAGE")
                {
                    pendingSteps.Clear();
                    pendingUnindexed = 0;
                }
                else if (type == "GENERIC")
                {
                    var status = GetString(root, "status");
                    if (status is "RUNNING" or "PENDING" or "WAITING" or "WAITING_FOR_USER") continue;
                    if (root.TryGetProperty("step_index", out var stepProp) && stepProp.TryGetInt32(out var step) && pendingSteps.Remove(step))
                        continue;
                    if (pendingUnindexed > 0) pendingUnindexed--;
                }
            }
            catch (JsonException) { }
        }
        return pendingSteps.Count > 0 || pendingUnindexed > 0;
    }

    private static string? GetString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // VS Code 확장(agy --hub) 등이 열어 둔 대화는 presence/<id>.lock 핸들을 쥐고 있어 FileShare.None 열기가 공유 위반으로 실패한다
    private static bool IsPresenceLocked(string root, string id)
    {
        var path = Path.Combine(root, "presence", id + ".lock");
        if (!File.Exists(path)) return false;
        try { using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None); return false; }
        catch (IOException e) when (e is not FileNotFoundException and not DirectoryNotFoundException) { return true; }
        catch (UnauthorizedAccessException) { return false; }
    }

    // 부모가 서브에이전트를 띄우면 brain/<부모>/.system_generated/subagents/<자식>.json이 바로 생긴다(요약 행보다 먼저)
    private static bool IsSubagent(string root, string id)
    {
        try
        {
            var brain = Path.Combine(root, "brain");
            return Directory.Exists(brain) && Directory.EnumerateDirectories(brain)
                .Any(dir => File.Exists(Path.Combine(dir, ".system_generated", "subagents", id + ".json")));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    // conversations/<id>.db-wal → 마지막 쓰기 시각 (비정상 종료로 남은 오래된 -wal 배제)
    private static Dictionary<string, DateTime> LiveWal(string conversations, DateTime now)
    {
        var result = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!Directory.Exists(conversations)) return result;
            // 읽기 전용으로 연 쪽(다른 도구 등)이 남긴 빈 -wal과 오래된 -wal은 쓰기 중이 아니므로 제외
            foreach (var file in new DirectoryInfo(conversations).EnumerateFiles("*.db-wal"))
                if (file.Length > 0 && now - file.LastWriteTimeUtc <= LiveWalWindow)
                    result[file.Name[..^".db-wal".Length]] = file.LastWriteTimeUtc;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return result;
    }

    // trajectory_metadata_blob(protobuf)의 필드 1(워크스페이스) 안 필드 1이 workspace URI. 요약의 workspace_uris[0]과 같다
    private static async Task<string?> ReadWorkspaceAsync(string database, CancellationToken cancellationToken)
    {
        if (!File.Exists(database)) return null;
        try
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = database, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1 }.ToString());
            await db.OpenAsync(cancellationToken);
            using var command = db.CreateCommand();
            command.CommandText = "SELECT data FROM trajectory_metadata_blob LIMIT 1";
            return await command.ExecuteScalarAsync(cancellationToken) is byte[] blob ? WorkspaceFromMetadata(blob) : null;
        }
        catch (SqliteException) { return null; }
    }

    public static string? WorkspaceFromMetadata(ReadOnlySpan<byte> blob)
    {
        if (!TryField(ref blob, out var workspace) || !TryField(ref workspace, out var uri)) return null;
        var text = Encoding.UTF8.GetString(uri);
        return ProjectPath(JsonSerializer.Serialize(new[] { text }));
    }

    // 맨 앞이 필드 1(length-delimited, 태그 0x0a)이면 그 내용으로 좁힌다
    private static bool TryField(ref ReadOnlySpan<byte> span, out ReadOnlySpan<byte> value)
    {
        value = default;
        if (span.Length < 2 || span[0] != 0x0a) return false;
        ulong length = 0; var i = 1;
        for (var shift = 0; i < span.Length && shift < 35; shift += 7)
        {
            var b = span[i++]; length |= (ulong)(b & 0x7f) << shift;
            if ((b & 0x80) == 0) { if (length > (ulong)(span.Length - i)) return false; value = span.Slice(i, (int)length); return true; }
        }
        return false;
    }

    // brain/<id>/.system_generated/logs/transcript.jsonl 첫 USER_INPUT의 <USER_REQUEST> 첫 줄
    private static string? ReadFirstRequest(string root, string id)
    {
        var path = Path.Combine(root, "brain", id, ".system_generated", "logs", "transcript.jsonl");
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var line = reader.ReadLine();
            if (line is null) return null;
            using var doc = JsonDocument.Parse(line);
            if (!doc.RootElement.TryGetProperty("content", out var c) || c.GetString() is not { } content) return null;
            const string open = "<USER_REQUEST>";
            var start = content.IndexOf(open, StringComparison.Ordinal);
            return FirstLine(start < 0 ? content : content[(start + open.Length)..].TrimStart('\r', '\n'));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { return null; }
    }

    private static string? ProjectPath(string workspaceUris)
    {
        try
        {
            using var doc = JsonDocument.Parse(workspaceUris);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
            foreach (var item in doc.RootElement.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { } raw
                    && Uri.TryCreate(NormalizeFileUri(raw), UriKind.Absolute, out var uri) && uri.IsFile)
                {
                    var local = uri.LocalPath.TrimEnd(Path.DirectorySeparatorChar);
                    return local.Length >= 2 && local[1] == ':' && char.IsAsciiLetterLower(local[0])
                        ? char.ToUpperInvariant(local[0]) + local[1..] : local;
                }
        }
        catch (JsonException) { }
        return null;
    }

    // VS Code URI는 드라이브 콜론을 %3A로 인코딩(file:///z%3A/...)하는데 .NET Uri.LocalPath는 드라이브로 인식하지 못해 "/z:/..."가 된다
    private static string NormalizeFileUri(string raw) =>
        raw.Length >= 12 && raw.StartsWith("file:///", StringComparison.OrdinalIgnoreCase) && char.IsAsciiLetter(raw[8])
        && raw.AsSpan(9, 3).Equals("%3A", StringComparison.OrdinalIgnoreCase)
            ? $"file:///{char.ToUpperInvariant(raw[8])}:{raw[12..]}"
            : raw;

    private static DateTime? ParseTime(object value) => value switch
    {
        DateTime dt => dt.ToUniversalTime(),
        string s when DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto) => dto.UtcDateTime,
        _ => null
    };

    private static string? FirstLine(string text)
    {
        var line = text.Split('\n', 2)[0].Trim();
        return line.Length == 0 ? null : line.Length > 80 ? line[..80] + "…" : line;
    }
}
