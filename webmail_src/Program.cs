using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Threading.RateLimiting;
using Grpc.Net.Client;
using MailServer.Webmail.Transport;
using Webmail.Gateway;
using MailboxRpc = MailServer.Webmail.V1.Webmail.WebmailClient;

var builder = WebApplication.CreateBuilder(args);
var mtlsSecret = builder.Configuration["Webmail:MtlsSecret"];
if (!Uri.TryCreate(builder.Configuration["Webmail:MailServerAddress"], UriKind.Absolute, out var upstream) ||
    upstream.AbsolutePath != "/" || upstream.UserInfo.Length > 0 || upstream.Query.Length > 0 ||
    upstream.Fragment.Length > 0 ||
    (upstream.Scheme != "https" && !(upstream.Scheme == "http" &&
        builder.Configuration.GetValue("Webmail:AllowInsecureLoopback", false) &&
        IPAddress.TryParse(upstream.IdnHost.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address))))
    throw new InvalidOperationException("Configure Webmail:MailServerAddress as an HTTPS origin or explicitly allow loopback HTTP.");
if (!string.IsNullOrEmpty(mtlsSecret) && upstream.Scheme != "https")
    throw new InvalidOperationException("Webmail:MtlsSecret requires an HTTPS MailServerAddress.");
using var mutualTls = string.IsNullOrEmpty(mtlsSecret) ? null : WebmailMutualTls.Create(mtlsSecret, server: false);

builder.Services.AddSingleton(_ =>
{
    var handler = new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        EnableMultipleHttp2Connections = true,
        UseCookies = false,
        UseProxy = false
    };
    if (mutualTls is not null)
    {
        handler.SslOptions.ClientCertificates = new X509CertificateCollection { mutualTls.Certificate };
        // The deployment root and the fixed gRPC service identity authenticate the peer at any configured address.
        handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, _) =>
            certificate is X509Certificate2 peer && mutualTls.VerifyPeer(peer);
    }
    return GrpcChannel.ForAddress(upstream, new GrpcChannelOptions
    {
        HttpHandler = handler,
        DisposeHttpClient = true,
        MaxReceiveMessageSize = 16 * 1024 * 1024
    });
});
builder.Services.AddSingleton(services => new MailboxRpc(services.GetRequiredService<GrpcChannel>()));
builder.Services.AddSingleton<BrowserSessions>();
builder.Services.AddControllers();
builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "X-Webmail-CSRF";
    options.Cookie.Name = "__Host-WebmailCsrf";
    options.Cookie.Path = "/";
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
});
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("login", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress ?? IPAddress.None,
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 12, Window = TimeSpan.FromMinutes(1) }));
    options.OnRejected = async (context, token) =>
    {
        context.HttpContext.Response.ContentType = "text/plain; charset=utf-8";
        await context.HttpContext.Response.WriteAsync("登录尝试过于频繁，请稍后重试。", token);
    };
});
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 16 * 1024);

var app = builder.Build();
app.UseExceptionHandler("/error");
app.Use(async (context, next) =>
{
    if (!context.Request.IsHttps)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }
    context.Response.Headers["Content-Security-Policy"] =
        "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self'; connect-src 'self'; frame-src 'self'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    context.Response.OnStarting(() =>
    {
        if (!context.Response.Headers.ContainsKey("Cache-Control"))
            context.Response.Headers.CacheControl = "no-store";
        return Task.CompletedTask;
    });
    await next();
});
if (!app.Environment.IsDevelopment()) app.UseHsts();
app.UseStaticFiles();
app.UseRouting();
app.UseRateLimiter();
app.MapControllers();
app.MapGet("/", ServeApp);
app.MapGet("/login", ServeApp);
app.MapGet("/mail", ServeApp).WithName(WebmailController.InboxPageRoute);
app.MapGet("/mail/{id:guid}", ServeApp).WithName(WebmailController.ReadPageRoute);
app.Run();

IResult ServeApp() => Results.File(Path.Combine(app.Environment.WebRootPath, "index.html"), "text/html; charset=utf-8");
