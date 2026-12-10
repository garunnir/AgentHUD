using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace AgentHud.Usage;

// Claude / Cursor / OpenCode 공용 WebView2 로그인 대화상자
internal sealed class WebLoginWindow : Window
{
    private readonly WebView2 _web;
    private readonly TextBlock _status;
    private readonly Button _save;
    private readonly string _startUrl;
    private readonly string _failureMessageKey;
    private readonly Func<CoreWebView2, Task> _onSave;
    private bool _closed;

    public WebLoginWindow(
        string titleKey,
        string hintKey,
        string failureMessageKey,
        string startUrl,
        string userDataFolder,
        Func<CoreWebView2, Task> onSave)
    {
        _startUrl = startUrl;
        _failureMessageKey = failureMessageKey;
        _onSave = onSave;

        Title = Loc.T(titleKey);
        Width = 800;
        Height = 650;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _web = new WebView2
        {
            CreationProperties = new CoreWebView2CreationProperties
            {
                UserDataFolder = userDataFolder,
                IsInPrivateModeEnabled = true
            }
        };
        _status = new TextBlock { Text = Loc.T(hintKey), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8), MaxWidth = 570 };
        _save = new Button { Content = Loc.T("Settings.Save"), Margin = new Thickness(8), Padding = new Thickness(12, 4, 12, 4), IsEnabled = false };
        _save.Click += Save_OnClick;

        var footer = new DockPanel();
        DockPanel.SetDock(_save, Dock.Right);
        footer.Children.Add(_save);
        footer.Children.Add(_status);

        var panel = new DockPanel();
        DockPanel.SetDock(footer, Dock.Bottom);
        panel.Children.Add(footer);
        panel.Children.Add(_web);
        Content = panel;

        Loaded += Initialize;
        Closed += (_, _) => { _closed = true; _web.Dispose(); };
    }

    private async void Initialize(object sender, RoutedEventArgs e)
    {
        try
        {
            await _web.EnsureCoreWebView2Async();
            if (_closed) return;
            _web.CoreWebView2.Navigate(_startUrl);
            _save.IsEnabled = true;
        }
        catch (Exception e2) when (e2 is InvalidOperationException or System.Runtime.InteropServices.COMException or WebView2RuntimeNotFoundException)
        {
            if (!_closed) _status.Text = Loc.T("Api.ConnectFailed");
        }
    }

    private async void Save_OnClick(object sender, RoutedEventArgs e)
    {
        _save.IsEnabled = false;
        try
        {
            await _onSave(_web.CoreWebView2);
            if (!_closed) Close();
        }
        catch (Exception e2) when (e2 is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException
            or InvalidOperationException or System.Runtime.InteropServices.COMException or JsonException or TimeoutException or TaskCanceledException)
        {
            if (!_closed)
            {
                _status.Text = Loc.T(_failureMessageKey);
                _save.IsEnabled = true;
            }
        }
    }

    public static WebLoginWindow ForCookieClient<TUsage>(
        CookieUsageClient<TUsage> client,
        string dataDirectory,
        string profileName,
        string titleKey,
        string hintKey,
        string failureKey,
        string startUrl,
        string cookieUrl) where TUsage : class =>
        new(titleKey, hintKey, failureKey, startUrl, Path.Combine(dataDirectory, profileName), async core =>
        {
            var cookies = await core.CookieManager.GetCookiesAsync(cookieUrl);
            client.SaveCookies(cookies.Select(c => new StoredCookie(
                c.Name, c.Value, c.Domain, c.Path, c.IsSecure, c.IsSession ? null : c.Expires.ToUniversalTime())));
        });

    public static WebLoginWindow ForClaude(ClaudeUsageApi api, string dataDirectory) =>
        new("Claude.LoginTitle", "Claude.LoginHint", "Claude.LoginRequired", "https://claude.ai/",
            Path.Combine(dataDirectory, "claude-login-webview2"), async core =>
            {
                var cookies = await core.CookieManager.GetCookiesAsync("https://claude.ai/");
                var sessionKey = cookies.FirstOrDefault(c => c.Name.Equals("sessionKey", StringComparison.OrdinalIgnoreCase))?.Value;
                if (string.IsNullOrWhiteSpace(sessionKey)) throw new InvalidOperationException("No sessionKey");
                var orgId = cookies.FirstOrDefault(c => c.Name.Equals("lastActiveOrg", StringComparison.OrdinalIgnoreCase))?.Value;
                (string? OrgId, string? Email, string? Name) info = default;
                try { info = await FetchClaudeAccountAsync(core, orgId); }
                catch (Exception e) when (e is JsonException or InvalidOperationException or System.Runtime.InteropServices.COMException or KeyNotFoundException) { }
                orgId = info.OrgId ?? orgId;
                if (!Guid.TryParse(orgId, out _)) throw new InvalidOperationException("No organization");
                api.SaveLogin(sessionKey, orgId, info.Email, info.Name);
            });

    private static async Task<(string? OrgId, string? Email, string? Name)> FetchClaudeAccountAsync(CoreWebView2 core, string? preferredOrg)
    {
        const string script = "(async()=>{try{const [o,a]=await Promise.all([fetch('/api/organizations',{credentials:'include'}),fetch('/api/account',{credentials:'include'}).catch(()=>null)]);const orgs=o.ok?await o.text():'';const acc=a&&a.ok?await a.text():'';return JSON.stringify({orgs,acc})}catch{return ''}})()";
        var raw = await core.CallDevToolsProtocolMethodAsync("Runtime.evaluate",
            JsonSerializer.Serialize(new { expression = script, awaitPromise = true, returnByValue = true }));
        using var result = JsonDocument.Parse(raw);
        var wrapped = result.RootElement.TryGetProperty("result", out var r) && r.TryGetProperty("value", out var v)
            && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        if (string.IsNullOrWhiteSpace(wrapped)) return (null, null, null);
        using var outer = JsonDocument.Parse(wrapped);
        string? orgId = null, email = null, name = null;
        if (outer.RootElement.TryGetProperty("orgs", out var orgsText) && orgsText.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(orgsText.GetString()))
        {
            using var orgs = JsonDocument.Parse(orgsText.GetString()!);
            if (orgs.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var org in orgs.RootElement.EnumerateArray())
                {
                    if (!org.TryGetProperty("uuid", out var uuid) || uuid.ValueKind != JsonValueKind.String
                        || !Guid.TryParse(uuid.GetString(), out _)) continue;
                    var id = uuid.GetString();
                    if (orgId is null || (preferredOrg is not null && string.Equals(id, preferredOrg, StringComparison.OrdinalIgnoreCase)))
                    {
                        orgId = id;
                        if (org.TryGetProperty("name", out var orgName) && orgName.ValueKind == JsonValueKind.String)
                            name = orgName.GetString();
                        if (preferredOrg is not null && string.Equals(id, preferredOrg, StringComparison.OrdinalIgnoreCase))
                            break;
                    }
                }
            }
        }
        if (outer.RootElement.TryGetProperty("acc", out var accText) && accText.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(accText.GetString()))
        {
            try
            {
                using var acc = JsonDocument.Parse(accText.GetString()!);
                var root = acc.RootElement;
                if (root.TryGetProperty("email", out var em) && em.ValueKind == JsonValueKind.String) email = em.GetString();
                else if (root.TryGetProperty("email_address", out em) && em.ValueKind == JsonValueKind.String) email = em.GetString();
                if (root.TryGetProperty("display_name", out var dn) && dn.ValueKind == JsonValueKind.String) name ??= dn.GetString();
                else if (root.TryGetProperty("name", out dn) && dn.ValueKind == JsonValueKind.String) name ??= dn.GetString();
            }
            catch (JsonException) { }
        }
        return (orgId ?? (Guid.TryParse(preferredOrg, out _) ? preferredOrg : null), email, name);
    }
}
