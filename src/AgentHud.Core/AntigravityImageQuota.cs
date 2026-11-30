using System.Globalization;
using System.Text.RegularExpressions;

namespace AgentHud;

// Antigravity CLI(agy) 이미지 생성 한도. `/usage`에는 이미지 모델 버킷이 없어 ~/.gemini/antigravity-cli/log/cli-*.log에서 추정한다
// (2026-11-30 Windows 빌드에서 확인한 형식).
//  - 성공: 이미지 생성은 비스트리밍 `v1internal:generateContent` 호출 한 번(대화·모니터 호출은 streamGenerateContent)
//  - 소진: `generate_image.go:... error generating image: ... (ResourceExhausted, HTTP 429): ... Your quota will reset after 4h43m7s.`
// 창은 첫 생성 시각부터 5시간. 한도 숫자는 서버가 알려 주지 않으므로 마지막으로 소진됐을 때 그 창에서 성공한 장수를 한도로 배운다.
public sealed record AntigravityImageQuota(int Used, int? Cap, DateTime ResetsAt, bool Exhausted)
{
    public static readonly TimeSpan Window = TimeSpan.FromHours(5);
    public sealed record Event(DateTime AtUtc, DateTime? ExhaustedUntilUtc);

    // glog 머리: I1130 23:00:00.821781 (월일·현지 시각, 연도 없음 → 파일 이름 cli-YYYYMMDD_HHMMSS.log의 연도)
    private static readonly Regex Head = new(@"^[IWE](\d{2})(\d{2}) (\d{2}):(\d{2}):(\d{2})", RegexOptions.Compiled);
    private static readonly Regex ResetAfter = new(@"reset after (?:(\d+)h)?(?:(\d+)m)?(?:(\d+)s)?", RegexOptions.Compiled);
    private static readonly Regex FileYear = new(@"cli-(\d{4})(\d{2})\d{2}_", RegexOptions.Compiled);

    public static IEnumerable<Event> ParseLog(string fileName, IEnumerable<string> lines, TimeZoneInfo zone)
    {
        if (FileYear.Match(fileName) is not { Success: true } f) yield break;
        int year = int.Parse(f.Groups[1].Value), fileMonth = int.Parse(f.Groups[2].Value);
        foreach (var line in lines)
        {
            var success = line.Contains("v1internal:generateContent ", StringComparison.Ordinal);
            var exhausted = !success && line.Contains("error generating image", StringComparison.Ordinal) && line.Contains("RESOURCE_EXHAUSTED", StringComparison.Ordinal);
            if (!success && !exhausted || Head.Match(line) is not { Success: true } h) continue;
            int month = int.Parse(h.Groups[1].Value), day = int.Parse(h.Groups[2].Value);
            DateTime local;
            try { local = new DateTime(month < fileMonth ? year + 1 : year, month, day, int.Parse(h.Groups[3].Value), int.Parse(h.Groups[4].Value), int.Parse(h.Groups[5].Value), DateTimeKind.Unspecified); }
            catch (ArgumentOutOfRangeException) { continue; }
            var at = TimeZoneInfo.ConvertTimeToUtc(local, zone);
            if (success) { yield return new(at, null); continue; }
            var r = ResetAfter.Match(line);
            if (!r.Success || r.Length <= "reset after ".Length) continue;
            static int N(Group g) => g.Success ? int.Parse(g.Value, CultureInfo.InvariantCulture) : 0;
            yield return new(at, at + new TimeSpan(N(r.Groups[1]), N(r.Groups[2]), N(r.Groups[3])));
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

    // 최근 7일 로그만 본다(한도를 배운 소진 기록이 그 안에 있어야 게이지가 나옴)
    public static AntigravityImageQuota? Scan(string logDirectory, DateTime nowUtc)
    {
        if (!Directory.Exists(logDirectory)) return null;
        var events = new List<Event>();
        foreach (var path in Directory.EnumerateFiles(logDirectory, "cli-*.log"))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(path) < nowUtc.AddDays(-7)) continue;
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                events.AddRange(ParseLog(Path.GetFileName(path), ReadLines(reader), TimeZoneInfo.Local));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return FromEvents(events, nowUtc);
    }

    private static IEnumerable<string> ReadLines(StreamReader reader) { while (reader.ReadLine() is { } line) yield return line; }
}
