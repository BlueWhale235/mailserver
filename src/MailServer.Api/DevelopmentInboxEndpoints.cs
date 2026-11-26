using MailServer.Infrastructure;
using MailServer.Smtp;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace MailServer.Api;

public static class DevelopmentInboxEndpoints
{
    private const string KeyHeader = "X-Test-Inbox-Key";

    public static IServiceCollection AddDevelopmentInbox(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(DevelopmentInboxOptions.SectionName);
        if (!section.GetValue<bool>(nameof(DevelopmentInboxOptions.Enabled))) return services;

        services.AddOptions<DevelopmentInboxOptions>().Bind(section)
            .Validate(options => options.SmtpPort is >= 1 and <= 65535, "Development inbox SMTP port must be between 1 and 65535.")
            .ValidateOnStart();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<DevelopmentInboxStore>();
        services.AddHostedService<DevelopmentInboxSmtpService>();
        return services;
    }

    public static void MapDevelopmentInbox(this RouteGroupBuilder api, IConfiguration configuration)
    {
        if (!configuration.GetValue<bool>($"{DevelopmentInboxOptions.SectionName}:{nameof(DevelopmentInboxOptions.Enabled)}")) return;

        var inbox = api.MapGroup("/development/inboxes");
        inbox.AddEndpointFilter(async (context, next) =>
        {
            context.HttpContext.Response.Headers.CacheControl = "no-store";
            return await next(context);
        });

        inbox.MapPost("", (int? ttlSeconds, DevelopmentInboxStore store, IOptions<DevelopmentInboxOptions> options) =>
        {
            var ttl = ttlSeconds ?? 600;
            if (ttl is < 10 or > 3600) return Results.BadRequest(new { error = "ttlSeconds must be between 10 and 3600." });
            var run = store.Create(TimeSpan.FromSeconds(ttl));
            if (run is null) return Results.Problem(statusCode: 429, detail: "Development inbox capacity has been reached.");
            return Results.Created($"/api/v1/development/inboxes/{run.Id}/messages",
                new { run.Id, run.Address, run.Key, run.ExpiresAt, SmtpHost = "127.0.0.1", options.Value.SmtpPort });
        }).RequirePermission(PermissionCodes.DevelopmentInboxManage);

        inbox.MapGet("/{id:guid}/messages", async (Guid id, int? after, int? waitSeconds, HttpContext http,
            DevelopmentInboxStore store, CancellationToken token) =>
        {
            var cursor = after ?? 0;
            var wait = waitSeconds ?? 0;
            if (cursor < 0 || wait is < 0 or > 30)
                return Results.BadRequest(new { error = "after must be non-negative and waitSeconds must be between 0 and 30." });
            var read = await store.ReadAsync(id, http.Request.Headers[KeyHeader].ToString(), cursor, TimeSpan.FromSeconds(wait), token);
            return read.Status switch
            {
                DevelopmentInboxReadStatus.Found => Results.Ok(read.Message),
                DevelopmentInboxReadStatus.Empty => Results.NoContent(),
                DevelopmentInboxReadStatus.Busy => Results.Problem(statusCode: 429, detail: "Too many pending reads for this inbox."),
                _ => Results.NotFound()
            };
        }).RequirePermission(PermissionCodes.DevelopmentInboxManage);

        inbox.MapDelete("/{id:guid}", (Guid id, HttpContext http, DevelopmentInboxStore store) =>
            store.Delete(id, http.Request.Headers[KeyHeader].ToString()) ? Results.NoContent() : Results.NotFound())
            .RequirePermission(PermissionCodes.DevelopmentInboxManage);
    }
}
