using System.Net.Security;
using System.Net.Sockets;

namespace MailServer.Infrastructure;

public sealed class MailClientDisconnectException(string phase, Exception inner) : IOException(phase, inner)
{
    public static bool IsPeerDisconnect(Exception error) => error switch
    {
        SocketException socket => socket.SocketErrorCode is SocketError.ConnectionReset or SocketError.Shutdown
            || (!OperatingSystem.IsWindows() && socket.NativeErrorCode == 32), // EPIPE
        IOException { InnerException: { } inner } => IsPeerDisconnect(inner),
        _ => false
    };

    public static async Task<Stream?> AcceptTlsAsync(Stream stream, DomainCertificateProvider certificates,
        bool throwOnDisconnect, CancellationToken cancellationToken)
    {
        var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
        var selectingCertificate = false;
        try
        {
            await ssl.AuthenticateAsServerAsync(async (_, hello, _, token) =>
            {
                selectingCertificate = true;
                var options = await certificates.SelectOptionsAsync(hello, token);
                selectingCertificate = false;
                return options;
            }, null, cancellationToken);
            return ssl;
        }
        catch (Exception error) when (!selectingCertificate && !cancellationToken.IsCancellationRequested
            && (error is IOException || IsPeerDisconnect(error)))
        {
            ssl.Dispose();
            if (throwOnDisconnect) throw new MailClientDisconnectException("TLS handshake", error);
            return null;
        }
        catch
        {
            ssl.Dispose();
            throw;
        }
    }
}
