using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace AgentHud.Usage;

// 기존 cursor-session.bin / opencode-console.bin의 DPAPI 암호화 쿠키 JSON과 동일한 필드명 유지
public sealed record StoredCookie(string Name, string Value, string Domain, string Path, bool Secure, DateTime? Expires);

public sealed class DpapiCookieStore(string path)
{
    public bool Exists => File.Exists(path);

    public void Save(IReadOnlyList<StoredCookie> cookies)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var payload = JsonSerializer.SerializeToUtf8Bytes(cookies);
        File.WriteAllBytes(path, ProtectedData.Protect(payload, null, DataProtectionScope.CurrentUser));
    }

    public StoredCookie[] Load()
    {
        if (!File.Exists(path)) return [];
        var raw = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
        return JsonSerializer.Deserialize<StoredCookie[]>(raw) ?? [];
    }

    public void Delete()
    {
        if (File.Exists(path)) File.Delete(path);
    }

    public static CookieContainer BuildJar(IEnumerable<StoredCookie> cookies, DateTime nowUtc)
    {
        var jar = new CookieContainer();
        foreach (var cookie in cookies)
        {
            if (cookie.Expires is { } expiry && expiry <= nowUtc) continue;
            jar.Add(new Cookie(cookie.Name, cookie.Value, cookie.Path, cookie.Domain)
            {
                Secure = cookie.Secure,
                Expires = cookie.Expires ?? DateTime.MinValue
            });
        }
        return jar;
    }

    public static bool MatchesDomain(string domain, string rootDomain)
    {
        var trimmed = domain.TrimStart('.');
        return trimmed.Equals(rootDomain, StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith("." + rootDomain, StringComparison.OrdinalIgnoreCase);
    }
}
