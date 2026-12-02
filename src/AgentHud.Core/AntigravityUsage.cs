using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using AgentHud.Models;

namespace AgentHud;

// `agy -p /usage --output-format json` 결과(Antigravity CLI, 2026-11-30 Windows 빌드에서 확인).
// command.data.groups[].buckets[] = { window: "5h"|"weekly", remaining_fraction: 0..1, reset_time: ISO }.
// 한 번도 쓰지 않은 그룹은 reset_time이 1970-01-01이라 리셋 시각 없음(MaxValue)으로 둔다.
public sealed record AntigravityUsage(IReadOnlyList<AntigravityUsage.Group> Groups, DateTime FetchedAt)
{
    public sealed record Group(string Name, LimitWindow? FiveHour, LimitWindow? Week)
    {
        // 리셋 시각이 있으면 이 창을 소비 중인 그룹
        public bool InUse => FiveHour?.ResetsAt < DateTime.MaxValue || Week?.ResetsAt < DateTime.MaxValue;
    }

    // agy 자동 업데이터(--bg-updater)는 15분마다 콘솔 없는 분리 프로세스로 떠서 `agy --version`을 실행할 때
    // 새 콘솔 창(conhost/WindowsTerminal)을 띄운다(agy 1.5.22 Windows에서 확인, "true"만 인식).
    public static ProcessStartInfo CreateStartInfo(string executable, string workDir, string logPath)
    {
        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workDir, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            Environment = { ["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true" }
        };
        foreach (var arg in new[] { "-p", "/usage", "--output-format", "json", "--print-timeout", "30s", "--log-file", logPath }) info.ArgumentList.Add(arg);
        return info;
    }

    public static AntigravityUsage Parse(string json, DateTime fetchedAt)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("command", out var command) || !command.TryGetProperty("data", out var data)
            || !data.TryGetProperty("groups", out var groups) || groups.ValueKind != JsonValueKind.Array)
            throw new FormatException("No Antigravity usage groups");
        var result = new List<Group>();
        foreach (var group in groups.EnumerateArray())
        {
            if (!group.TryGetProperty("buckets", out var buckets) || buckets.ValueKind != JsonValueKind.Array) continue;
            LimitWindow? fiveHour = null, week = null;
            foreach (var bucket in buckets.EnumerateArray())
            {
                if (Window(bucket) is not { } window) continue;
                switch (bucket.TryGetProperty("window", out var w) ? w.GetString() : null)
                {
                    case "5h": fiveHour = window; break;
                    case "weekly": week = window; break;
                }
            }
            if (fiveHour is null && week is null) continue;
            var name = group.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : "";
            result.Add(new(name, fiveHour, week));
        }
        if (result.Count == 0) throw new FormatException("No Antigravity usage buckets");
        return new(result, fetchedAt);
    }

    private static LimitWindow? Window(JsonElement bucket)
    {
        if (!bucket.TryGetProperty("remaining_fraction", out var f) || f.ValueKind != JsonValueKind.Number || !f.TryGetDouble(out var remaining)) return null;
        var used = Math.Clamp((1 - remaining) * 100, 0, 100);
        var reset = DateTime.MaxValue;
        if (bucket.TryGetProperty("reset_time", out var r) && r.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(r.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto)
            && dto.Year > 1970)
            reset = dto.UtcDateTime;
        return new(used, reset);
    }
}
