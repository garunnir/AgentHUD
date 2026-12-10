using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace AgentHud.Usage;

// 쿠키 기반 비공식 사용량 API(Cursor / OpenCode Go)의 공통 폴링·DPAPI 저장·오류 상태 매핑
public abstract class CookieUsageClient<TUsage> : IDisposable where TUsage : class
{
    private readonly DpapiCookieStore _store;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _revision;
    private (string Key, object?[] Args) _status;

    protected abstract Uri Endpoint { get; }
    protected abstract string Domain { get; }
    protected abstract string NotConfiguredKey { get; }
    protected abstract string LoginRequiredKey { get; }
    protected abstract string HttpErrorKey { get; }
    protected abstract string BadResponseKey { get; }

    public TUsage? Latest { get; private set; }
    public bool HasCookies => _store.Exists;
    public string Status => Loc.F(_status.Key, _status.Args);
    public event Action? Updated;

    protected CookieUsageClient(string cookiePath)
    {
        _store = new DpapiCookieStore(cookiePath);
        _status = (NotConfiguredKey, []);
    }

    protected virtual bool ValidateSelectedCookies(IReadOnlyList<StoredCookie> cookies) => cookies.Count > 0;
    protected virtual bool HasRequiredCookie(CookieContainer jar) => jar.GetCookies(Endpoint).Count > 0;
    protected virtual string? ValidateBeforeRequest() => null;
    protected abstract HttpRequestMessage CreateRequest();
    protected abstract TUsage ParseResponse(string body, DateTime fetchedAtUtc);

    protected void InvalidateAndRefresh()
    {
        Interlocked.Increment(ref _revision);
        Latest = null;
        _ = RefreshAsync();
        Updated?.Invoke();
    }

    public void SaveCookies(IEnumerable<StoredCookie> cookies)
    {
        var selected = cookies.Where(c => DpapiCookieStore.MatchesDomain(c.Domain, Domain)).ToArray();
        if (!ValidateSelectedCookies(selected))
            throw new InvalidOperationException($"No {Domain} session cookie");
        _store.Save(selected);
        InvalidateAndRefresh();
    }

    public void ClearCookies()
    {
        _store.Delete();
        Interlocked.Increment(ref _revision);
        Latest = null;
        _status = (NotConfiguredKey, []);
        Updated?.Invoke();
    }

    public void Start() => _ = Task.Run(async () =>
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        try { do { await RefreshAsync(); } while (await timer.WaitForNextTickAsync(_stop.Token)); }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    });

    public async Task RefreshAsync()
    {
        if (_stop.IsCancellationRequested) return;
        await _gate.WaitAsync();
        var revision = Volatile.Read(ref _revision);
        var status = (Key: NotConfiguredKey, Args: Array.Empty<object?>());
        TUsage? latest = null;
        try
        {
            if (ValidateBeforeRequest() is { } validationErrorKey) { status.Key = validationErrorKey; return; }
            if (!_store.Exists) return;

            var jar = DpapiCookieStore.BuildJar(_store.Load(), DateTime.UtcNow);
            if (!HasRequiredCookie(jar)) { status.Key = LoginRequiredKey; return; }

            using var handler = new HttpClientHandler { CookieContainer = jar, AllowAutoRedirect = false };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
            using var request = CreateRequest();
            using var response = await client.SendAsync(request, _stop.Token);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden || (int)response.StatusCode is >= 300 and < 400)
            { status.Key = LoginRequiredKey; return; }
            if (!response.IsSuccessStatusCode) { status = (HttpErrorKey, [(int)response.StatusCode]); return; }

            latest = ParseResponse(await response.Content.ReadAsStringAsync(_stop.Token), DateTime.UtcNow);
            status = ("Api.Connected", [DateTime.Now]);
        }
        catch (Exception e) when (e is JsonException or FormatException or KeyNotFoundException or InvalidOperationException)
        { status.Key = BadResponseKey; }
        catch (Exception e) when (e is CryptographicException or IOException or UnauthorizedAccessException or CookieException)
        { status.Key = LoginRequiredKey; }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        { status.Key = "Api.ConnectFailed"; }
        finally
        {
            if (revision == Volatile.Read(ref _revision) && !_stop.IsCancellationRequested)
            {
                Latest = latest;
                _status = status;
                Updated?.Invoke();
            }
            _gate.Release();
        }
    }

    public void Dispose() => _stop.Cancel();
}
