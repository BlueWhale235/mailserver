using System.Security.Cryptography;
using Grpc.Core;
using Microsoft.Extensions.Caching.Memory;

namespace Webmail.Gateway;

public sealed record BrowserSession(string Credential, DateTimeOffset ExpiresAt)
{
    public CallOptions Call(CancellationToken token, int timeoutSeconds = 35) =>
        new(new Metadata { { "authorization", "Bearer " + Credential } },
            DateTime.UtcNow.AddSeconds(timeoutSeconds), token);
}

public sealed class BrowserSessions : IDisposable
{
    internal const string CookieName = "__Host-Webmail";
    private readonly MemoryCache _sessions = new(new MemoryCacheOptions { SizeLimit = 10_000 });

    public BrowserSession? Read(HttpContext http) =>
        TryGetId(http, out var id) ? _sessions.Get<BrowserSession>(id) : null;

    public bool Start(HttpContext http, BrowserSession session)
    {
        var id = RandomNumberGenerator.GetHexString(64);
        _sessions.Set(id, session, new MemoryCacheEntryOptions
        {
            AbsoluteExpiration = session.ExpiresAt,
            Size = 1
        });
        if (!_sessions.TryGetValue(id, out _)) return false;
        if (TryGetId(http, out var previous)) _sessions.Remove(previous);
        http.Response.Cookies.Append(CookieName, id, CookieOptions());
        return true;
    }

    public void End(HttpContext http)
    {
        if (!TryGetId(http, out var id)) return;
        _sessions.Remove(id);
        http.Response.Cookies.Delete(CookieName, CookieOptions());
    }

    public void Dispose() => _sessions.Dispose();

    private static bool TryGetId(HttpContext http, out string id)
    {
        id = http.Request.Cookies[CookieName] ?? "";
        return id.Length == 64 && id.All(Uri.IsHexDigit);
    }

    private static CookieOptions CookieOptions() => new()
    {
        HttpOnly = true,
        Secure = true,
        SameSite = SameSiteMode.Strict,
        Path = "/"
    };
}
