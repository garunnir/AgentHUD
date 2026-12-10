using System.Net;
using System.Net.Http;
using System.Text;
using AgentHud.Usage;

namespace AgentHud;

// Windows-only credentials and polling. Unofficial dashboard API; needs Origin/Referer + WorkosCursorSessionToken.
public sealed class CursorUsageApi(string directory)
    : CookieUsageClient<CursorUsage>(Path.Combine(directory, "cursor-session.bin"))
{
    private static readonly Uri UsageEndpoint = new("https://cursor.com/api/dashboard/get-current-period-usage");

    protected override Uri Endpoint => UsageEndpoint;
    protected override string Domain => "cursor.com";
    protected override string NotConfiguredKey => "Cursor.NotConfigured";
    protected override string LoginRequiredKey => "Cursor.LoginRequired";
    protected override string HttpErrorKey => "Cursor.HttpError";
    protected override string BadResponseKey => "Cursor.BadResponse";

    protected override bool ValidateSelectedCookies(IReadOnlyList<StoredCookie> cookies) =>
        cookies.Any(c => c.Name.Equals("WorkosCursorSessionToken", StringComparison.OrdinalIgnoreCase));

    protected override bool HasRequiredCookie(CookieContainer jar) =>
        jar.GetCookies(UsageEndpoint).Cast<Cookie>().Any(c => c.Name == "WorkosCursorSessionToken");

    protected override HttpRequestMessage CreateRequest()
    {
        var request = new HttpRequestMessage(HttpMethod.Post, UsageEndpoint)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation("Origin", "https://cursor.com");
        request.Headers.TryAddWithoutValidation("Referer", "https://cursor.com/dashboard/spending");
        request.Headers.Accept.ParseAdd("application/json");
        return request;
    }

    protected override CursorUsage ParseResponse(string body, DateTime fetchedAtUtc) =>
        CursorUsage.Parse(body, fetchedAtUtc);
}
