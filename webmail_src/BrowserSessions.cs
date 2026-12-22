using System.Security.Cryptography;
using Grpc.Core;
using MailServer.Webmail.V1;
using Microsoft.Extensions.Caching.Memory;
using MailboxRpc = MailServer.Webmail.V1.Webmail.WebmailClient;

namespace Webmail.Gateway;

public sealed record BrowserSession(string Credential, DateTimeOffset ExpiresAt, long AccountId, string Address, DateTimeOffset Touched)
{
    public CallOptions Call(CancellationToken token, int timeoutSeconds = 35) =>
        new(new Metadata { { "authorization", "Bearer " + Credential } },
            DateTime.UtcNow.AddSeconds(timeoutSeconds), token);
}

public sealed class BrowserSessions : IDisposable
{
    internal const string CookieName = "__Host-Webmail";
    private readonly MemoryCache _sessions = new(new MemoryCacheOptions { SizeLimit = 10_000 });
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1)).ToArray();
    private static string Key(string id) => Convert.ToHexString(SHA256.HashData(Convert.FromHexString(id)));

    public BrowserSession? Read(HttpContext http) => http.Items[typeof(BrowserSession)] as BrowserSession;

    private void Cache(HttpContext http, string key, LoginResponse result, DateTimeOffset touched)
    {
        var value = new BrowserSession(result.Credential, result.Session.ExpiresAt.ToDateTimeOffset(),
            result.AccountId, result.Session.Address, touched);
        http.Items[typeof(BrowserSession)] = value;
        _sessions.Set(key, value, new MemoryCacheEntryOptions { AbsoluteExpiration = value.ExpiresAt, Size = 1 });
    }

    public void Start(HttpContext http, LoginResponse result, bool remember)
    {
        if (TryGetId(http, out var previous)) _sessions.Remove(Key(previous));
        Cache(http, Key(result.Refresh), result, DateTimeOffset.UtcNow);
        var cookie = CookieOptions();
        if (remember) cookie.Expires = result.AbsoluteExpiry.ToDateTimeOffset();
        http.Response.Cookies.Append(CookieName, result.Refresh, cookie);
    }

    public Task PrepareAsync(HttpContext http, MailboxRpc client, CancellationToken token) =>
        LoadAsync(http, client, false, token);
    public Task<bool> TouchAsync(HttpContext http, MailboxRpc client, CancellationToken token) =>
        LoadAsync(http, client, true, token);

    private async Task<bool> LoadAsync(HttpContext http, MailboxRpc client, bool active, CancellationToken token)
    {
        if (!TryGetId(http, out var id)) return false;
        var key = Key(id);
        var gate = _locks[(uint)key.GetHashCode() % _locks.Length];
        await gate.WaitAsync(token);
        try
        {
            var current = _sessions.Get<BrowserSession>(key);
            var now = DateTimeOffset.UtcNow;
            if (current != null && !(HttpMethods.IsGet(http.Request.Method) && http.Request.Path == "/api/webmail/session") &&
                current.ExpiresAt > now.AddMinutes(3) &&
                (!active || current.Touched > now.AddMinutes(-1)))
            {
                http.Items[typeof(BrowserSession)] = current;
                return true;
            }
            var renewed = await client.RenewSessionAsync(new RenewRequest { Refresh = id, Active = active },
                deadline: DateTime.UtcNow.AddSeconds(10), cancellationToken: token);
            Cache(http, key, renewed, active ? now : current?.Touched ?? DateTimeOffset.MinValue);
            return true;
        }
        catch (RpcException e) when (e.StatusCode == Grpc.Core.StatusCode.Unauthenticated)
        {
            _sessions.Remove(key);
            http.Items.Remove(typeof(BrowserSession));
            return false;
        }
        finally { gate.Release(); }
    }

    public void End(HttpContext http)
    {
        if (!TryGetId(http, out var id)) return;
        _sessions.Remove(Key(id));
        http.Items.Remove(typeof(BrowserSession));
        // A late 401 from an earlier request must never delete a newer sign-in cookie.
        if (HttpMethods.IsDelete(http.Request.Method) && http.Request.Path == "/api/webmail/session")
            http.Response.Cookies.Delete(CookieName, CookieOptions());
    }

    public void Dispose() => _sessions.Dispose();

    private static bool TryGetId(HttpContext http, out string id)
    {
        id = http.Request.Cookies[CookieName] ?? "";
        return id.Length == 64 && id.All(Uri.IsHexDigit) && id == id.ToUpperInvariant();
    }

    internal static string DeviceId(HttpContext http)
    {
        const string name = "__Host-WebmailDevice";
        if (http.Request.Cookies[name] is { Length: 32 } id && id.All(Uri.IsHexDigit)) return id;
        var created = RandomNumberGenerator.GetHexString(32);
        var cookie = CookieOptions();
        cookie.MaxAge = TimeSpan.FromDays(180);
        http.Response.Cookies.Append(name, created, cookie);
        return created;
    }

    internal static string DeviceName(HttpRequest request)
    {
        var agent = request.Headers.UserAgent.ToString();
        var browser = agent.Contains("Edg/") ? "Edge" : agent.Contains("Firefox/") ? "Firefox" :
            agent.Contains("Chrome/") ? "Chrome" : agent.Contains("Safari/") ? "Safari" : "Browser";
        var os = new[] { "Windows", "Android", "iPhone", "iPad", "Macintosh", "Linux" }.FirstOrDefault(agent.Contains);
        return os == null ? browser : browser + " / " + os;
    }

    private static CookieOptions CookieOptions() => new()
    {
        HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/"
    };
}