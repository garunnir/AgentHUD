using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentHud;

// Antigravity(CLI + VS Code 확장) 이미지 생성 한도. `/usage`에는 이미지 모델 버킷이 없어
// `~/.gemini/{antigravity,antigravity-cli}/brain/<id>/.system_generated/logs/transcript.jsonl`에서 집계한다
// (2026-11-30 / 2026-12-01 Windows 빌드에서 확인).
// cli-*.log의 비스트리밍 `v1internal:generateContent`는 `search_web` 등 다른 도구도 함께 쓰므로 사용하지 않고,
// 실제 `generate_image` 도구 호출(PLANNER_RESPONSE.tool_calls) 직후의 GENERIC 결과만 센다:
//  - 성공: status == "DONE" 이고 줄 시작이 `Generated image is saved at `
//  - 소진: status == "ERROR" 이고 `image generation quota exceeded` + `RESOURCE_EXHAUSTED` + `reset after <dur>`
// 창은 첫 생성 시각부터 5시간. 한도 숫자는 서버가 알려 주지 않으므로 마지막으로 소진됐을 때 그 창에서 성공한 장수를 한도로 배운다.
public sealed record AntigravityImageQuota(int Used, int? Cap, DateTime ResetsAt, bool Exhausted)
{
    public static readonly TimeSpan Window = TimeSpan.FromHours(5);
    public sealed record Event(DateTime AtUtc, DateTime? ExhaustedUntilUtc);

    private static readonly Regex ResetAfter = new(@"reset after (?:(\d+)h)?(?:(\d+)m)?(?:(\d+)s)?", RegexOptions.Compiled);
    private static readonly Regex CompletedAtLine = new(@"^Completed At:\s*(\S+)", RegexOptions.Compiled | RegexOptions.Multiline);

    public static IEnumerable<Event> ParseTranscript(IEnumerable<string> lines)
    {
        var pending = 0;
        foreach (var line in lines)
        {
            if (pending == 0 && !line.Contains("\"generate_image\"", StringComparison.Ordinal)) continue;
            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); }
            catch (JsonException) { continue; }
            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                var type = GetString(root, "type");
                if (type == "PLANNER_RESPONSE")
                {
                    pending = CountGenerateImageCalls(root);
                    continue;
                }
                if (type == "USER_INPUT") { pending = 0; continue; }
                if (type != "GENERIC" || pending <= 0) continue;

                var status = GetString(root, "status");
                var content = GetString(root, "content") ?? "";
                var error = GetString(root, "error") ?? "";
                if (status == "DONE" && HasSavedImageLine(content))
                {
                    pending--;
                    if (StepTime(root, content) is { } at) yield return new(at, null);
                }
                else if (status == "ERROR")
                {
                    var text = error.Length > 0 ? error : content;
                    if (!text.Contains("image generation quota exceeded", StringComparison.OrdinalIgnoreCase)
                        || !text.Contains("RESOURCE_EXHAUSTED", StringComparison.Ordinal)) continue;
                    pending--;
                    var r = ResetAfter.Match(text);
                    if (!r.Success || r.Length <= "reset after ".Length || StepTime(root, content) is not { } at) continue;
                    static int N(Group g) => g.Success ? int.Parse(g.Value, CultureInfo.InvariantCulture) : 0;
                    yield return new(at, at + new TimeSpan(N(r.Groups[1]), N(r.Groups[2]), N(r.Groups[3])));
                }
            }
        }
    }

    // 표시할 창이 없으면(5시간 안에 생성·소진 기록 없음) null
    public static AntigravityImageQuota? FromEvents(IEnumerable<Event> events, DateTime nowUtc)
    {
        DateTime? windowEnd = null, exhaustedUntil = null;
        int count = 0;
        int? cap = null;
        foreach (var e in events.OrderBy(x => x.AtUtc))
        {
            if (windowEnd is null || e.AtUtc >= windowEnd) { windowEnd = e.AtUtc + Window; count = 0; }
            if (e.ExhaustedUntilUtc is not { } until) { count++; continue; }
            // 서버가 알려 준 리셋 시각이 창의 실제 끝
            windowEnd = until;
            exhaustedUntil = until;
            if (count > 0) cap = count;
        }
        if (windowEnd is not { } end || nowUtc >= end) return null;
        var exhausted = exhaustedUntil > nowUtc;
        return new(exhausted && cap is { } c ? Math.Max(c, count) : count, cap, end, exhausted);
    }

    // 최근 7일 안에 갱신된 대화 transcript만 본다(한도를 배운 소진 기록이 그 안에 있어야 게이지가 나옴)
    public static AntigravityImageQuota? Scan(string brainDirectory, DateTime nowUtc) => Scan([brainDirectory], nowUtc);

    public static AntigravityImageQuota? Scan(IEnumerable<string> brainDirectories, DateTime nowUtc)
    {
        var events = new List<Event>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cutoff = nowUtc.AddDays(-7);
        foreach (var brainDirectory in brainDirectories)
        {
            if (!Directory.Exists(brainDirectory)) continue;
            IEnumerable<string> conversations;
            try { conversations = Directory.EnumerateDirectories(brainDirectory); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            foreach (var dir in conversations)
            {
                var id = Path.GetFileName(dir);
                var path = Path.Combine(dir, ".system_generated", "logs", "transcript.jsonl");
                try
                {
                    if (!File.Exists(path) || File.GetLastWriteTimeUtc(path) < cutoff || !seen.Add(id)) continue;
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(stream);
                    events.AddRange(ParseTranscript(ReadLines(reader)));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        return FromEvents(events, nowUtc);
    }

    private static int CountGenerateImageCalls(JsonElement root)
    {
        if (!root.TryGetProperty("tool_calls", out var calls) || calls.ValueKind != JsonValueKind.Array) return 0;
        var count = 0;
        foreach (var call in calls.EnumerateArray())
            if (GetString(call, "name") == "generate_image") count++;
        return count;
    }

    private static bool HasSavedImageLine(string content) =>
        content.StartsWith("Generated image is saved at ", StringComparison.Ordinal)
        || content.Contains("\nGenerated image is saved at ", StringComparison.Ordinal);

    private static DateTime? StepTime(JsonElement root, string content)
    {
        if (CompletedAtLine.Match(content) is { Success: true } m
            && DateTimeOffset.TryParse(m.Groups[1].Value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var completed))
            return completed.UtcDateTime;
        return GetString(root, "created_at") is { } created
            && DateTimeOffset.TryParse(created, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)
            ? dto.UtcDateTime : null;
    }

    private static string? GetString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static IEnumerable<string> ReadLines(StreamReader reader) { while (reader.ReadLine() is { } line) yield return line; }
}
