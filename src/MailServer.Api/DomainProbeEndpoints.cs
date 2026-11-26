using MailServer.Infrastructure;

namespace MailServer.Api;

public static class DomainProbeEndpoints
{
    public sealed record StartProbeRequest(string Sender, string Recipient);

    public static void MapDomainProbeEndpoints(this RouteGroupBuilder api)
    {
        const string path = "/domains/{id:long}/dns/mail-test";
        api.MapGet(path, async (long id, DomainProbeService probes, CancellationToken token) =>
        {
            try { return Results.Ok(new { probe = await probes.GetLatestAsync(id, token) }); }
            catch (KeyNotFoundException) { return Results.NotFound(); }
        }).RequireDomainPermission(PermissionCodes.DomainDnsDetail);

        api.MapPost(path, async (long id, StartProbeRequest request, HttpContext http, DomainProbeService probes,
            CancellationToken token) =>
        {
            try
            {
                var probe = await probes.StartAsync(id, request.Sender, request.Recipient,
                    http.User.Identity?.Name ?? "unknown", token);
                return Results.Accepted(value: probe);
            }
            catch (KeyNotFoundException) { return Results.NotFound(new { error = "域名不存在或未启用。" }); }
            catch (FormatException error) { return Results.BadRequest(new { error = error.Message }); }
            catch (DomainProbeCooldownException error)
            { return Results.Json(new { error = error.Message }, statusCode: StatusCodes.Status429TooManyRequests); }
        }).RequireDomainPermission(PermissionCodes.DomainManage);
    }
}
