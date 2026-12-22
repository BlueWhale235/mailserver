using System.Net;
using System.Threading.RateLimiting;
using MailServer.Infrastructure;
using MailServer.Webmail.Transport;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;

namespace MailServer.Api;

internal sealed class WebmailHosting
{
    public bool Enabled { get; init; }
    public string BindAddress { get; init; } = "127.0.0.1";
    public int Port { get; init; } = 7443;
    public bool AllowInsecureLoopback { get; init; }
    public int CredentialMinutes { get; init; } = 15;
    public int IdleMinutes { get; init; } = 480;
    public int SessionDays { get; init; } = 7;
    public int RememberDays { get; init; } = 30;
    public int MaxSessions { get; init; } = 10;
    public string? MtlsSecret { get; init; }
    public PemCertificateOptions Certificate { get; init; } = new();

    private LoadedPemCertificate? _certificate;
    private WebmailMutualTls? _mutualTls;

    public static WebmailHosting? Configure(WebApplicationBuilder builder)
    {
        var options = builder.Configuration.GetSection("WebmailGrpc").Get<WebmailHosting>();
        if (options?.Enabled != true) return null;
        if (!IPAddress.TryParse(options.BindAddress, out var address) ||
            options.Port is < 1 or > 65535 || options.CredentialMinutes is < 1 or > 60 ||
            options.IdleMinutes is < 5 or > 43200 || options.SessionDays is < 1 or > 365 ||
            options.RememberDays is < 1 or > 365 || options.MaxSessions is < 1 or > 100)
            throw new InvalidOperationException("Invalid WebmailGrpc bind address, port, or credential lifetime.");

        // The dedicated port is also the routing boundary, even when listeners bind different IPs.
        var admin = builder.Configuration.GetSection(AdminServerOptions.SectionName).Get<AdminServerOptions>()
            ?? new AdminServerOptions();
        if ((admin.Http.Enabled && admin.Http.Port == options.Port) ||
            (admin.Https.Enabled && admin.Https.Port == options.Port))
            throw new InvalidOperationException("WebmailGrpc requires a port distinct from the admin listeners.");

        if (!string.IsNullOrEmpty(options.MtlsSecret))
        {
            options._mutualTls = WebmailMutualTls.Create(options.MtlsSecret, server: true);
        }
        else
        {
            options._certificate = PemCertificateLoader.LoadOptional(options.Certificate, "Webmail gRPC");
            if (options._certificate is null && !(options.AllowInsecureLoopback && IPAddress.IsLoopback(address)))
                throw new InvalidOperationException("WebmailGrpc requires TLS unless insecure loopback is explicitly enabled.");
        }

        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(address, options.Port, listener =>
        {
            listener.Protocols = HttpProtocols.Http2;
            if (options._mutualTls is { } mutualTls)
            {
                listener.UseHttps(https =>
                {
                    https.ServerCertificate = mutualTls.Certificate;
                    https.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
                    https.ClientCertificateValidation = (certificate, _, _) => mutualTls.VerifyPeer(certificate);
                });
            }
            else if (options._certificate is { } certificate)
            {
                listener.UseHttps(https =>
                {
                    https.ServerCertificate = certificate.Certificate;
                    https.ServerCertificateChain = certificate.Intermediates;
                });
            }
        }));
        builder.Services.AddHostedService<WebmailOutbox>();
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<WebmailCredentials>();
        builder.Services.AddSingleton<WebmailSessions>();
        builder.Services.AddHostedService<WebmailSessionCleanup>();
        builder.Services.AddSingleton<WebmailMailbox>();
        builder.Services.AddSingleton(_ => PartitionedRateLimiter.Create<IPAddress?, IPAddress>(ip =>
            RateLimitPartition.GetFixedWindowLimiter(ip ?? IPAddress.None, _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 120,
                Window = TimeSpan.FromMinutes(1)
            })));
        builder.Services.AddGrpc(grpc => grpc.MaxReceiveMessageSize = 16 * 1024 * 1024);
        return options;
    }

    public void Map(WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            var webmailPath = context.Request.Path.StartsWithSegments("/mailserver.webmail.v1.Webmail");
            if (webmailPath != (context.Connection.LocalPort == Port))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            await next(context);
        });
        app.MapWhen(context => context.Connection.LocalPort == Port, branch =>
        {
            branch.UseRouting();
            branch.UseEndpoints(endpoints => endpoints.MapGrpcService<WebmailGrpcService>());
        });
        app.Lifetime.ApplicationStopped.Register(() =>
        {
            _certificate?.Dispose();
            _mutualTls?.Dispose();
        });
    }
}
