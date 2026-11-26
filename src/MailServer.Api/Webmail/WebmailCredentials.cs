using System.Globalization;
using System.Security.Cryptography;
using Grpc.Core;
using Microsoft.AspNetCore.DataProtection;

namespace MailServer.Api;

internal sealed class WebmailCredentials(IDataProtectionProvider dataProtection, WebmailHosting options)
{
    private readonly ITimeLimitedDataProtector _credentials = dataProtection
        .CreateProtector("MailServer.Webmail.v1.Credential").ToTimeLimitedDataProtector();

    public (string Token, DateTimeOffset ExpiresAt) Issue(long accountId)
    {
        var expires = DateTimeOffset.UtcNow.AddMinutes(options.CredentialMinutes);
        return (_credentials.Protect(accountId.ToString(CultureInfo.InvariantCulture), expires), expires);
    }

    public (long AccountId, DateTimeOffset ExpiresAt) Validate(Metadata headers)
    {
        var authorization = headers.GetAll("authorization").ToArray();
        if (authorization.Length != 1 ||
            !authorization[0].Value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            throw Unauthorized();

        try
        {
            var value = _credentials.Unprotect(authorization[0].Value[7..], out var expires);
            if (long.TryParse(value, CultureInfo.InvariantCulture, out var accountId) && accountId > 0)
                return (accountId, expires);
        }
        catch (Exception error) when (error is CryptographicException or FormatException)
        {
            // An invalid token and an expired token both require a fresh login.
        }
        throw Unauthorized();
    }

    public static RpcException Unauthorized() => new(new Status(StatusCode.Unauthenticated, "Mailbox login required."));
}
