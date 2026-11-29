using System.Security.Claims;
using Microsoft.Extensions.Caching.Memory;

namespace MailServer.Api;

internal sealed class AdminSessionStore(IMemoryCache cache)
{
    private const string SessionClaim = "admin_session_id";
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(8);

    public Claim Create()
    {
        var id = Guid.NewGuid().ToString("N");
        cache.Set((SessionClaim, id), true, new MemoryCacheEntryOptions { SlidingExpiration = Lifetime });
        return new Claim(SessionClaim, id);
    }

    public bool IsActive(ClaimsPrincipal? principal) =>
        principal?.FindFirstValue(SessionClaim) is { } id && cache.TryGetValue((SessionClaim, id), out _);

    public void Revoke(ClaimsPrincipal principal)
    {
        if (principal.FindFirstValue(SessionClaim) is { } id)
            cache.Remove((SessionClaim, id));
    }
}
