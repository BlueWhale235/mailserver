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
if (!string.IsNullOrEmpty(mtlsSecret) && upstream.Scheme != Uri.UriSchemeHttps)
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
        // Authenticate the fixed gRPC service identity under the private deployment CA.
        handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, _) =>
            certificate is X509Certificate2 peer && mutualTls.VerifyPeer(peer);
    }

    return GrpcChannel.ForAddress(upstream, new GrpcChannelOptions
    {
        HttpHandler = handler,
        DisposeHttpClient = true,
        MaxReceiveMessageSize = 16 * 1024 * 1024,
        MaxSendMessageSize = 16 * 1024 * 1024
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
    context.Response.Headers["Content-Security-Policy"] = context.Request.Path == "/mail-body.html"
        ? "default-src 'none'; style-src 'unsafe-inline'; img-src https: http: data:; base-uri 'none'; form-action 'none'; frame-ancestors 'self'"
        : "default-src 'none'; script-src 'self'; style-src 'self'; style-src-attr 'unsafe-inline'; img-src 'self' data:; connect-src 'self'; frame-src 'self'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";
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
app.Use(async (http, next) =>
{
    if (http.Request.Path.StartsWithSegments("/api/webmail") &&
        !(http.Request.Method == "POST" && http.Request.Path == "/api/webmail/session"))
    {
        try
        {
            await http.RequestServices.GetRequiredService<BrowserSessions>().PrepareAsync(http,
                http.RequestServices.GetRequiredService<MailboxRpc>(), http.RequestAborted);
        }
        catch (Grpc.Core.RpcException)
        {
            http.Response.StatusCode = 503;
            return;
        }
    }
    await next();
});
app.MapControllers();
app.MapGet("/", ServeApp);
app.MapGet("/login", ServeApp);
app.MapGet("/meetings/new", ServeApp);
app.MapGet("/settings", ServeApp);
app.MapGet("/settings/devices", ServeApp);
app.MapGet("/settings/folders", ServeApp);
app.MapGet("/settings/rules", ServeApp);
app.MapGet("/mail", ServeApp).WithName(WebmailController.InboxPageRoute);
app.MapGet("/mail/{id:long}", ServeApp).WithName(WebmailController.ReadPageRoute);
app.Run();

IResult ServeApp()
{
    var frontend = Path.Combine(app.Environment.WebRootPath, "app", "index.html");
    var index = File.Exists(frontend) ? frontend : Path.Combine(app.Environment.WebRootPath, "index.html");
    return Results.File(index, "text/html; charset=utf-8");
}
