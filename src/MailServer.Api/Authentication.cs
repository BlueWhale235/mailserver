using System.Security.Claims;
using System.Text.Encodings.Web;
using MailServer.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace MailServer.Api;

public static class AdminPrincipalValidation
{
    public static async Task<bool> IsActiveAsync(
        ClaimsPrincipal? principal,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        if (!long.TryParse(principal?.FindFirstValue(ClaimTypes.NameIdentifier), out var adminId))
            return false;
        var factory = services.GetRequiredService<IDbContextFactory<MailDbContext>>();
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await db.AdminUsers.AsNoTracking()
            .AnyAsync(user => user.Id == adminId && user.IsEnabled, cancellationToken);
    }
}

public sealed class ApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IDbContextFactory<MailDbContext> dbFactory,
    MailServer.Domain.ICredentialService credentials)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "ApiKey";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue("X-Api-Key", out var header))
        {
            return AuthenticateResult.NoResult();
        }

        var value = header.ToString().Trim();
        var parts = value.Split('_', 3);
        if (parts.Length != 3 || parts[0] != "msk")
        {
            return AuthenticateResult.Fail("Invalid API key format.");
        }

        await using var db = await dbFactory.CreateDbContextAsync(Context.RequestAborted);
        var record = await db.ApiKeys.SingleOrDefaultAsync(x => x.Prefix == parts[1], Context.RequestAborted);
        if (record is null
            || record.RevokedAt is not null
            || record.ExpiresAt <= DateTimeOffset.UtcNow
            || !credentials.VerifyApiSecret(record.SecretHash, parts[2]))
        {
            return AuthenticateResult.Fail("Invalid API key.");
        }

        record.LastUsedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(Context.RequestAborted);

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, record.Id.ToString()),
            new(ClaimTypes.Name, record.Name),
            new("auth_type", "api_key")
        };
        return AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName)), SchemeName));
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        if (!Request.Path.StartsWithSegments("/api/v1"))
        {
            await base.HandleChallengeAsync(properties);
            return;
        }

        await AdminApiProblems.InvalidApiKey(Context).ExecuteAsync(Context);
    }
}
