using System.Net;
using System.Security.Claims;
using System.Threading.RateLimiting;
using MailServer.Infrastructure;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace MailServer.Api;

public static class AdminWebHosting
{
    public const string CookieScheme = "AdminCookie";
    public const string AntiforgeryHeader = "X-CSRF-TOKEN";

    public static LoadedPemCertificate? ConfigureAdminListeners(WebApplicationBuilder builder)
    {
        var options = builder.Configuration.GetSection(AdminServerOptions.SectionName).Get<AdminServerOptions>()
            ?? new AdminServerOptions();
        if (!options.Http.Enabled && !options.Https.Enabled)
            throw new InvalidOperationException("At least one AdminServer HTTP or HTTPS endpoint must be enabled.");
        if (!IPAddress.TryParse(options.BindAddress, out var address))
            throw new InvalidOperationException($"Invalid AdminServer bind address: {options.BindAddress}");

        var certificates = builder.Configuration.GetSection(CertificatesOptions.SectionName).Get<CertificatesOptions>()
            ?? new CertificatesOptions();
        var adminCertificate = options.Https.Enabled
            ? PemCertificateLoader.Load(certificates.Admin, "Admin")
            : null;
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            if (options.Http.Enabled) kestrel.Listen(address, options.Http.Port);
            if (options.Https.Enabled)
            {
                kestrel.Listen(address, options.Https.Port, listen =>
                    listen.UseHttps(https =>
                    {
                        https.ServerCertificate = adminCertificate!.Certificate;
                        https.ServerCertificateChain = adminCertificate.Intermediates;
                    }));
            }
        });
        return adminCertificate;
    }

    public static IServiceCollection AddMailServerAdminWeb(this IServiceCollection services, IConfiguration configuration)
    {
        var options = configuration.GetSection(AdminServerOptions.SectionName).Get<AdminServerOptions>()
            ?? new AdminServerOptions();
        services.AddMemoryCache();
        services.AddSingleton<AdminSessionStore>();
        services.AddAntiforgery(value =>
        {
            value.HeaderName = AntiforgeryHeader;
            value.Cookie.Name = "MailServer.Csrf";
            value.Cookie.HttpOnly = true;
            value.Cookie.SameSite = SameSiteMode.Strict;
            value.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        });
        services.AddRateLimiter(value => value.AddFixedWindowLimiter("admin-login", limiter =>
        {
            limiter.PermitLimit = 5;
            limiter.Window = TimeSpan.FromMinutes(1);
            limiter.QueueLimit = 0;
            limiter.AutoReplenishment = true;
        }));
        services.AddHttpsRedirection(redirect =>
        {
            redirect.HttpsPort = options.Https.Port;
            redirect.RedirectStatusCode = StatusCodes.Status308PermanentRedirect;
        });
        return services;
    }

    public static WebApplication MapMailServerAdminWeb(this WebApplication app, LoadedPemCertificate? adminCertificate)
    {
        var server = app.Configuration.GetSection(AdminServerOptions.SectionName).Get<AdminServerOptions>()
            ?? new AdminServerOptions();
        if (server.Http.Enabled && server.Https.Enabled && server.Https.RedirectHttp) app.UseHttpsRedirection();

        app.MapGet("/api/v1/session/csrf", (IAntiforgery antiforgery, HttpContext context) =>
        {
            var tokens = antiforgery.GetAndStoreTokens(context);
            return Results.Ok(new { token = tokens.RequestToken, headerName = AntiforgeryHeader });
        }).AllowAnonymous();

        app.MapPost("/api/v1/session/login", async (
            SessionLoginRequest request,
            HttpContext context,
            AdminApplicationService administration,
            AdminSessionStore sessions,
            IAntiforgery antiforgery) =>
        {
            await antiforgery.ValidateRequestAsync(context);
            var admin = await administration.AuthenticateAsync(request.UserName, request.Password, context.RequestAborted);
            if (admin is null)
            {
                app.Logger.LogWarning("Admin login failed from {Remote}.", context.Connection.RemoteIpAddress);
                return AdminApiProblems.InvalidCredentials(context);
            }

            sessions.Revoke(context.User);
            var startedAt = DateTimeOffset.UtcNow;
            var expiresAt = startedAt.Add(AdminSessionStore.Lifetime);
            var claims = new[]
            {
                new Claim(ClaimTypes.NameIdentifier, admin.Id.ToString()),
                new Claim(ClaimTypes.Name, admin.UserName),
                new Claim("auth_type", "admin"),
                new Claim("session_started", startedAt.ToUnixTimeSeconds().ToString()),
                sessions.Create()
            };
            await context.SignInAsync(
                CookieScheme,
                new ClaimsPrincipal(new ClaimsIdentity(claims, CookieScheme)),
                new AuthenticationProperties
                {
                    IsPersistent = request.Remember,
                    AllowRefresh = true,
                    IssuedUtc = startedAt,
                    ExpiresUtc = expiresAt
                });
            return Results.Ok(new { id = admin.Id, userName = admin.UserName, expiresAt });
        }).AllowAnonymous().RequireRateLimiting("admin-login")
            .AddEndpointFilterFactory(RequiredInputValidation.Create);

        app.MapGet("/api/v1/session/me", (HttpContext context) => Results.Ok(new
        {
            id = context.User.FindFirstValue(ClaimTypes.NameIdentifier),
            userName = context.User.Identity?.Name,
            authenticated = context.User.Identity?.IsAuthenticated == true
        })).RequireAuthorization("admin");

        app.MapGet("/api/v1/session/permissions", async (
            HttpContext context,
            PermissionService permissions,
            CancellationToken cancellationToken) =>
        {
            var snapshot = await permissions.GetSnapshotAsync(context.User, cancellationToken);
            return Results.Ok(new
            {
                fullAccess = snapshot.FullAccess,
                systemPermissions = snapshot.SystemPermissions.OrderBy(code => code, StringComparer.OrdinalIgnoreCase),
                allDomainPermissions = snapshot.AllDomainPermissions.OrderBy(code => code, StringComparer.OrdinalIgnoreCase),
                domainPermissions = snapshot.DomainPermissions.ToDictionary(
                    pair => pair.Key,
                    pair => pair.Value.OrderBy(id => id).Select(id => id.ToString()))
            });
        }).RequireAuthorization("admin");

        app.MapPost("/api/v1/session/logout", async (HttpContext context, IAntiforgery antiforgery, IOptions<AntiforgeryOptions> antiforgeryOptions, AdminSessionStore sessions) =>
        {
            await antiforgery.ValidateRequestAsync(context);
            sessions.Revoke(context.User);
            await context.SignOutAsync(CookieScheme);
            var csrfCookie = antiforgeryOptions.Value.Cookie;
            var deletion = csrfCookie.Build(context);
            deletion.Path = csrfCookie.Path ?? (context.Request.PathBase.HasValue ? context.Request.PathBase.Value : "/");
            context.Response.Cookies.Delete(csrfCookie.Name!, deletion);
            return Results.NoContent();
        }).RequireAuthorization("admin");

        MapAdminSpaFallback(app);
        app.MapGet("/", (HttpContext http) => Results.Redirect($"{http.Request.PathBase}/admin"));
        app.Lifetime.ApplicationStopped.Register(() => adminCertificate?.Dispose());
        return app;
    }

    internal static void UseAdminPathBase(this WebApplication app)
    {
        var value = app.Configuration["AdminServer:PathBase"] ?? "";
        if (!AdminServerOptions.IsValidPathBase(value))
            throw new InvalidOperationException("Invalid AdminServer:PathBase.");
        if (value.Length == 0) return;
        var prefix = new PathString(value);
        app.Use(async (context, next) =>
        {
            var request = context.Request;
            if (request.Path == "/.well-known/mta-sts.txt")
            {
                await next(context);
                return;
            }
            if (!request.Path.StartsWithSegments(prefix, StringComparison.Ordinal, out var remaining))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            var originalPath = request.Path;
            var originalBase = request.PathBase;
            request.PathBase = originalBase.Add(prefix);
            request.Path = remaining.HasValue ? remaining : "/";
            try { await next(context); }
            finally
            {
                request.Path = originalPath;
                request.PathBase = originalBase;
            }
        });
    }

    internal static void UseAdminStaticFiles(this WebApplication app)
    {
        // Direct index.html requests also need the configured PathBase in <base>.
        app.UseWhen(ctx => !ctx.Request.Path.Equals("/admin/index.html", StringComparison.OrdinalIgnoreCase)
            && !ctx.Request.Path.Equals("/v2/index.html", StringComparison.OrdinalIgnoreCase),
            branch => branch.UseStaticFiles());
    }

    internal static void MapAdminSpaFallback(WebApplication app)
    {
        MapAdminSpa(app, "admin");
        MapAdminSpa(app, "v2");
    }

    private static void MapAdminSpa(WebApplication app, string directory)
    {
        // Existing files are served by StaticFileMiddleware. A missing Vite asset
        // must remain 404 instead of falling through to the SPA document.
        app.MapGet($"/{directory}/assets/{{**path}}", () => Results.NotFound()).AllowAnonymous();

        // Do not use the :nonfile constraint here: domain routes can legitimately
        // end with values such as example.com and still belong to the Vue router.
        app.MapGet($"/{directory}/{{**path}}", async (HttpContext http, IWebHostEnvironment environment) =>
        {
            var indexPath = Path.Combine(environment.WebRootPath, directory, "index.html");
            var pathBase = System.Text.Encodings.Web.HtmlEncoder.Default.Encode(http.Request.PathBase.ToUriComponent());
            return File.Exists(indexPath)
                ? Results.Content((await File.ReadAllTextAsync(indexPath, http.RequestAborted))
                    .Replace($"<base href=\"/{directory}/\"", $"<base href=\"{pathBase}/{directory}/\"", StringComparison.Ordinal),
                    "text/html; charset=utf-8")
                : Results.Problem("The Vue administration bundle is not available.", statusCode: 503);
        }).AllowAnonymous();
    }

    public static AuthenticationBuilder AddAdminCookie(this AuthenticationBuilder authentication) =>
        authentication.AddCookie(CookieScheme, options =>
        {
            options.LoginPath = "/admin/login";
            options.AccessDeniedPath = "/admin/login";
            options.Cookie.Name = "MailServer.Admin";
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
            options.ExpireTimeSpan = TimeSpan.FromMinutes(30);
            options.SlidingExpiration = true;
            options.Events.OnValidatePrincipal = async context =>
            {
                var sessions = context.HttpContext.RequestServices.GetRequiredService<AdminSessionStore>();
                if (!sessions.IsActive(context.Principal) || !await AdminPrincipalValidation.IsActiveAsync(
                        context.Principal,
                        context.HttpContext.RequestServices,
                        context.HttpContext.RequestAborted))
                    context.RejectPrincipal();
            };
            options.Events.OnRedirectToLogin = context => HandleCookieRedirect(context, StatusCodes.Status401Unauthorized);
            options.Events.OnRedirectToAccessDenied = context => HandleCookieRedirect(context, StatusCodes.Status403Forbidden);
        });

    private static Task HandleCookieRedirect(RedirectContext<CookieAuthenticationOptions> context, int statusCode)
    {
        if (context.Request.Path.StartsWithSegments("/api")) context.Response.StatusCode = statusCode;
        else context.Response.Redirect(context.RedirectUri);
        return Task.CompletedTask;
    }
}

public sealed record SessionLoginRequest(string UserName, string Password, bool Remember = false);
