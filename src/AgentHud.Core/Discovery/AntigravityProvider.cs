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
// status는 CASCADE_RUN_STATUS_{IDLE,RUNNING,BUSY,CANCELING}, not_fully_idle은 서브에이전트가 아직 도는 중,
// parent_conversation_id가 있으면 서브에이전트(목록에서는 숨김).
// 요약 행은 실행 중에는 늦게(headless `agy -p`는 끝난 뒤에야) 쓰이므로, 대화 DB(conversations/<id>.db)가 열려
// 있다는 표시인 -wal 파일로 실행 중인 대화를 보충한다. VS Code 확장 등이 열어 둔 대화는 presence/<id>.lock에
// OS 파일 잠금을 쥐고 있으므로 Idle이어도 활성(IsActive)으로 표시한다. 승인 대기는 기록되지 않는다.
public sealed class AntigravityProvider : IAgentProvider
{
    private const string Prefix = "antigravity:";
    // 요약 행이 없는 -wal은 이 시간 안에 갱신된 것만 실행 중으로 본다(비정상 종료로 남은 -wal 배제)
    private static readonly TimeSpan LiveWalWindow = TimeSpan.FromMinutes(10);
    private readonly (string Root, bool IsVsCode)[] _roots;
    private readonly TimeProvider _time;
    private readonly Func<bool> _agyRunning;
    // 실행 중 대화의 워크스페이스·제목은 바뀌지 않으므로 한 번만 읽는다
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Project, string? Title, bool Subagent)> _liveInfo = new(StringComparer.OrdinalIgnoreCase);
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
        foreach (var (root, isVsCode) in _roots)
            await DiscoverRootAsync(root, isVsCode, now, Running, byId, liveKeys, cancellationToken);
        foreach (var stale in _liveInfo.Keys.Where(k => !liveKeys.Contains(k)).ToArray()) _liveInfo.TryRemove(stale, out _);
        return byId.Values.ToArray();
    }

    private async Task DiscoverRootAsync(string root, bool isVsCode, DateTime now, Func<bool> running, Dictionary<string, AgentSession> byId, HashSet<string> liveKeys, CancellationToken cancellationToken)
    {
        var database = Path.Combine(root, "conversation_summaries.db");
        var conversations = Path.Combine(root, "conversations");
        var wal = LiveWal(conversations);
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
                    var busy = !killed && (walAfter || reader.GetString(5) is "CASCADE_RUN_STATUS_RUNNING" or "CASCADE_RUN_STATUS_BUSY" or "CASCADE_RUN_STATUS_CANCELING" || reader.GetInt64(7) != 0);
                    // 프로세스가 죽으면 RUNNING이 그대로 남으므로 agy가 하나라도 떠 있을 때만 작업 중으로 본다
                    if (busy) busy = running();
                    // 방금 끝난 대화만 Completed(초록 체크). 오래전에 끝난 대화는 HUD 시작 시 한꺼번에 완료로 뜨지 않게 Idle
                    var state = killed ? AgentState.Stopped : busy ? AgentState.Working
                        : now - updated < CompletedWindow ? AgentState.Completed : AgentState.Idle;
                    var open = !killed && (busy || (running() && IsPresenceLocked(root, id)));
                    var title = reader.GetString(1);
                    if (string.IsNullOrWhiteSpace(title)) title = FirstLine(reader.GetString(2));
                    Merge(byId, new AgentSession
                    {
                        Id = Prefix + id, AgentType = AgentType, State = state,
                        ProjectPath = GitRoot.Find(project) ?? project, WorktreePath = project,
                        SessionTitle = title, StartedAt = ParseTime(reader.GetValue(9)) is { Year: > 1 } input ? input : updated,
                        LastActivityAt = busy && walAt > updated ? walAt : updated, IsActive = open,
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
            if (now - walAt > LiveWalWindow || !running()) continue;
            if (!_liveInfo.TryGetValue(key, out var info))
            {
                if (IsSubagent(root, id)) { _liveInfo[key] = ("", null, true); continue; }
                if (await ReadWorkspaceAsync(Path.Combine(conversations, id + ".db"), cancellationToken) is not { } project) continue;
                _liveInfo[key] = info = (project, ReadFirstRequest(root, id), false);
            }
            if (info.Subagent) continue;
            Merge(byId, new AgentSession
            {
                Id = Prefix + id, AgentType = AgentType, State = AgentState.Working,
                ProjectPath = GitRoot.Find(info.Project) ?? info.Project, WorktreePath = info.Project,
                SessionTitle = info.Title, StartedAt = File.GetCreationTimeUtc(Path.Combine(conversations, id + ".db-wal")), LastActivityAt = walAt, IsActive = true,
                SupportsConversationUri = isVsCode
            });
        }
    }

    private static void Merge(Dictionary<string, AgentSession> byId, AgentSession candidate)
    {
        if (!byId.TryGetValue(candidate.Id, out var existing)) { byId[candidate.Id] = candidate; return; }
        var cRank = (candidate.State == AgentState.Working ? 2 : candidate.IsActive ? 1 : 0, candidate.LastActivityAt);
        var eRank = (existing.State == AgentState.Working ? 2 : existing.IsActive ? 1 : 0, existing.LastActivityAt);
        if (cRank.CompareTo(eRank) > 0) byId[candidate.Id] = candidate;
    }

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

    // conversations/<id>.db-wal → 마지막 쓰기 시각
    private static Dictionary<string, DateTime> LiveWal(string conversations)
    {
        var result = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!Directory.Exists(conversations)) return result;
            // 읽기 전용으로 연 쪽(다른 도구 등)이 남긴 빈 -wal은 쓰기 중이 아니므로 제외
            foreach (var file in new DirectoryInfo(conversations).EnumerateFiles("*.db-wal"))
                if (file.Length > 0) result[file.Name[..^".db-wal".Length]] = file.LastWriteTimeUtc;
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
