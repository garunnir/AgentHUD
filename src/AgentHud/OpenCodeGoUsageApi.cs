using System.Net.Http;
using AgentHud.Usage;

namespace AgentHud;

// Windows-only credentials and polling. The macOS Keychain implementation stays independent.
public sealed class OpenCodeGoUsageApi(string directory)
    : CookieUsageClient<OpenCodeGoUsage>(Path.Combine(directory, "opencode-console.bin"))
{
    private static readonly Uri UsageEndpoint = new("https://opencode.ai/console/api/go/status");
    private string _workspaceId = "";

    protected override Uri Endpoint => UsageEndpoint;
    protected override string Domain => "opencode.ai";
    protected override string NotConfiguredKey => "Go.NotConfigured";
    protected override string LoginRequiredKey => "Go.LoginRequired";
    protected override string HttpErrorKey => "Go.HttpError";
    protected override string BadResponseKey => "Go.BadResponse";

    public string WorkspaceId
    {
        get => _workspaceId;
        set
        {
            value = value.Trim();
            if (_workspaceId == value) return;
            _workspaceId = value;
            InvalidateAndRefresh();
        }
    }

    protected override string? ValidateBeforeRequest()
    {
        var workspace = _workspaceId;
        if (string.IsNullOrWhiteSpace(workspace)) return "Go.WorkspaceRequired";
        if (workspace.Length > 200 || workspace.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')))
            return "Go.WorkspaceInvalid";
        return null;
    }

    protected override HttpRequestMessage CreateRequest()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, UsageEndpoint);
        request.Headers.Add("x-org-id", _workspaceId);
        request.Headers.Accept.ParseAdd("application/json");
        return request;
    }

    protected override OpenCodeGoUsage ParseResponse(string body, DateTime fetchedAtUtc) =>
        OpenCodeGoUsage.Parse(body, fetchedAtUtc);
}
