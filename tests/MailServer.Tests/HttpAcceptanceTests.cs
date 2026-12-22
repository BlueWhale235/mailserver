using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using MailServer.Api;
using MailServer.Domain;
using MailServer.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MailServer.Tests;

// Real Kestrel subprocess, real SQLite migrations and HTTP authentication.
// No in-memory database or mocked endpoint handlers are used by these tests.
public sealed class HttpAcceptanceTests
{
    [Fact]
    public async Task DeliveryCenterScopesHistoryAndActionsForKeysAndLegacyAdmins()
    {
        await using var host = await AcceptanceHost.StartAsync();
        var a = new MailDomain { Name = "allowed.example" };
        var b = new MailDomain { Name = "private.example" };
        DeliveryJob Job(long? domain, string label) => new()
        {
            RouteDomainId = domain, Sender = "shared@allowed.example", Recipient = $"{label}@remote.example",
            Status = DeliveryStatus.Delivered, Attempts = 1,
            Message = new StoredMessage { ContentKey = new string('b', 64), EnvelopeFrom = "shared@allowed.example" }
        };
        var own = Job(a.Id, "own");
        var other = Job(b.Id, "hidden");
        var orphan = Job(null, "orphan");
        var pending = Job(a.Id, "pending");
        pending.Status = DeliveryStatus.Pending;
        var failed = Job(b.Id, "failed");
        failed.Status = DeliveryStatus.Failed;
        await using (var db = await host.Factory.CreateDbContextAsync())
        {
            db.AddRange(a, b, own, other, orphan, pending, failed);
            await db.SaveChangesAsync();
        }
        var grant = new { permissionCode = "queue.manage", resourceType = "domain", resourceKey = a.Id.ToString() };
        var key = await host.JsonAsync(HttpMethod.Post, "/api/v1/api-keys", new { name = "single-domain", grants = new[] { grant } });
        using var client = new HttpClient { BaseAddress = host.Anonymous.BaseAddress };
        client.DefaultRequestHeaders.Add("X-Api-Key", key.GetProperty("apiKey").GetString());
        const string path = "/api/v1/queues";
        var history = await client.GetFromJsonAsync<JsonElement>(path + "?scope=History");
        Assert.Equal(1, history.GetProperty("totalCount").GetInt32());
        Assert.Equal(own.Id, Assert.Single(history.GetProperty("items").EnumerateArray()).GetProperty("id").GetSnowflakeId());
        foreach (var query in new[] { "?scope=History&search=hidden", "?search=" + other.Id, "?scope=Failed", "?search=orphan" })
            Assert.Equal(0, (await client.GetFromJsonAsync<JsonElement>(path + query)).GetProperty("totalCount").GetInt32());
        var summary = await client.GetFromJsonAsync<JsonElement>(path + "/summary");
        Assert.Equal(1, summary.GetProperty("deliveredLast24Hours").GetInt32());
        Assert.Equal(1, summary.GetProperty("pending").GetInt32());
        Assert.Equal(0, summary.GetProperty("failed").GetInt32());
        Assert.True(!summary.TryGetProperty("averageAttemptMillisecondsLast24Hours", out var avg) || avg.ValueKind == JsonValueKind.Null);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"{path}/{own.Id}/attempts")).StatusCode);
        foreach (var suffix in new[] { "attempts", "raw", "raw?headersOnly=true" })
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{path}/{other.Id}/{suffix}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"{path}/{other.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync($"{path}/{failed.Id}/retry", new { expectedAttempts = 1 })).StatusCode);
        foreach (var action in new[] { "delete", "retry" })
            Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync($"{path}/batch/{action}",
                new { ids = new[] { pending.Id.ToString(), failed.Id.ToString() },
                    expectedAttempts = new Dictionary<long,int> { [pending.Id] = 1, [failed.Id] = 1 } })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/delivery/tls-reports")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/operations/deliveries")).StatusCode);
        var admin = await host.JsonAsync(HttpMethod.Post, "/api/v1/admins", new { userName = "legacy-queue",
            password = AcceptanceHost.Password, isEnabled = true, grants = new[] { grant with { permissionCode = "domain.read" } } }, 201);
        var adminId = admin.GetProperty("id").GetSnowflakeId();
        await using (var db = await host.Factory.CreateDbContextAsync())
        {
            db.PermissionGrants.Add(new PermissionGrant { SubjectType = PermissionSubjectType.AdminUser, SubjectId = adminId,
                PermissionCode = PermissionCodes.QueueRead, ResourceKey = "", ResourceType = "" });
            await db.SaveChangesAsync();
            Assert.Equal(5, await db.DeliveryJobs.CountAsync());
        }
        using var legacy = await host.LoginAsync("legacy-queue");
        Assert.Equal(1, (await legacy.GetFromJsonAsync<JsonElement>(path + "?scope=History")).GetProperty("totalCount").GetInt32());
        Assert.Equal(HttpStatusCode.Forbidden, (await legacy.DeleteAsync($"{path}/{own.Id}")).StatusCode);
        await using (var db = await host.Factory.CreateDbContextAsync())
            await db.PermissionGrants.Where(x => x.SubjectId == adminId && x.PermissionCode == PermissionCodes.DomainRead).ExecuteDeleteAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await legacy.GetAsync(path + "?scope=History")).StatusCode);
        Assert.Equal(3, (await host.JsonAsync(HttpMethod.Get, path + "?scope=History")).GetProperty("totalCount").GetInt32());
        await host.JsonAsync(HttpMethod.Put, $"/api/v1/api-keys/{key.GetProperty("id").GetSnowflakeId()}/grants",
            new { grants = new[] { grant with { resourceKey = b.Id.ToString(), permissionCode = "queue.read" } } });
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{path}/{own.Id}/attempts")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"{path}/{other.Id}/attempts")).StatusCode);
    }

    [Fact]
    public async Task SharedMailboxMembershipControlsDelegatedSenderAndRevocation()
    {
        await using var host = await AcceptanceHost.StartAsync();
        await using var db = await host.Factory.CreateDbContextAsync();
        var team = new MailDomain { Name = "team.example" };
        var other = new MailDomain { Name = "other.example" };
        var shared = new MailAccount { Domain = team, LocalPart = "support", PasswordHash = "unused" };
        var alice = new MailAccount { Domain = team, LocalPart = "alice", PasswordHash = "unused" };
        var bob = new MailAccount { Domain = team, LocalPart = "bob", PasswordHash = "unused" };
        var outsider = new MailAccount { Domain = other, LocalPart = "visitor", PasswordHash = "unused" };
        db.AddRange(shared, alice, bob, outsider);
        await db.SaveChangesAsync();
        var path = $"/api/v1/domains/{team.Id}/accounts/{shared.Id}/members";
        var auth = new SmtpSenderAuthorizer(host.Factory);
        Task<bool> CanSend(long id) => auth.IsAuthorizedSenderAsync(id, "support@team.example", CancellationToken.None);
        Assert.False(await CanSend(alice.Id));
        using (var anonymous = await host.Anonymous.PutAsync($"{path}/{alice.Id}", null))
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        await host.JsonAsync(HttpMethod.Put, $"{path}/{outsider.Id}", expected: 404);
        await host.JsonAsync(HttpMethod.Put, $"{path}/{shared.Id}", expected: 400);
        await host.JsonAsync(HttpMethod.Put, $"{path}/{alice.Id}", expected: 204);
        await host.JsonAsync(HttpMethod.Put, $"{path}/{alice.Id}", expected: 204);
        await host.JsonAsync(HttpMethod.Put, $"{path}/{bob.Id}", expected: 204);
        Assert.Equal(2, (await host.JsonAsync(HttpMethod.Get, path)).GetArrayLength());
        Assert.True(await CanSend(alice.Id));
        Assert.True(await CanSend(bob.Id));
        Assert.False(await CanSend(outsider.Id));
        await host.JsonAsync(HttpMethod.Delete, $"{path}/{alice.Id}", expected: 204);
        Assert.False(await CanSend(alice.Id));
        Assert.True(await CanSend(bob.Id));
    }

    [Fact]
    public async Task WeeklyTaskHistoryCleanupDeletesOnlyExpiredFinishedRowsAcrossBatches()
    {
        await using var host = await AcceptanceHost.StartAsync();
        var tasks = await host.JsonAsync(HttpMethod.Get, "/api/v1/tasks");
        var cleanup = tasks.EnumerateArray().Single(x => x.GetProperty("type").GetString() == TaskHistoryCleanupHandler.TaskType);
        Assert.Equal(10080, cleanup.GetProperty("intervalMinutes").GetInt32());
        var id = cleanup.GetProperty("id").GetSnowflakeId();
        await host.JsonAsync(HttpMethod.Put, $"/api/v1/tasks/{id}",
            new { enabled = true, intervalMinutes = 10080, timeoutSeconds = 600, batchSize = 1 }, 204);
        await using var db = await host.Factory.CreateDbContextAsync();
        var old = DateTimeOffset.UtcNow.AddDays(-8);
        var active = new TaskExecution { ScheduledTaskId = id, StartedAt = old };
        var recent = new TaskExecution { ScheduledTaskId = id, StartedAt = old, CompletedAt = DateTimeOffset.UtcNow, Status = TaskExecutionStatus.Succeeded };
        db.TaskExecutions.AddRange(active, recent);
        foreach (var status in new[] { TaskExecutionStatus.Succeeded, TaskExecutionStatus.Failed, TaskExecutionStatus.Cancelled })
            db.TaskExecutions.Add(new TaskExecution { ScheduledTaskId = id, StartedAt = old, CompletedAt = old, Status = status });
        await db.SaveChangesAsync();
        var run = await host.JsonAsync(HttpMethod.Post, $"/api/v1/tasks/{id}/run", expected: 202);
        var execution = await db.TaskExecutions.AsNoTracking().SingleAsync(x => x.Id == run.GetProperty("executionId").GetSnowflakeId());
        Assert.Equal(3, execution.ProcessedCount);
        Assert.True(await db.TaskExecutions.AnyAsync(x => x.Id == active.Id));
        Assert.True(await db.TaskExecutions.AnyAsync(x => x.Id == recent.Id));
        Assert.False(await db.TaskExecutions.AnyAsync(x => x.CompletedAt == old));
    }

    [Fact]
    public async Task LocalLogRetentionIsEditableAndRequiresSettingsManagePermission()
    {
        await using var host = await AcceptanceHost.StartAsync();
        var settings = await host.JsonAsync(HttpMethod.Get, "/api/v1/settings/local-logs");
        Assert.Equal(30, settings.GetProperty("retentionDays").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(settings.GetProperty("machine").GetString()));
        var saved = await host.JsonAsync(HttpMethod.Put, "/api/v1/settings/local-logs", new { retentionDays = 7 });
        Assert.Equal(7, saved.GetProperty("retentionDays").GetInt32());
        Assert.Equal(7, (await host.JsonAsync(HttpMethod.Get, "/api/v1/settings/local-logs")).GetProperty("retentionDays").GetInt32());
        await host.JsonAsync(HttpMethod.Put, "/api/v1/settings/local-logs", new { retentionDays = 0 }, 400);
        await host.JsonAsync(HttpMethod.Post, "/api/v1/admins", new { userName = "log-reader", password = AcceptanceHost.Password,
            isEnabled = true, grants = new[] { new { permissionCode = "settings.read", resourceType = "", resourceKey = "" } } }, 201);
        using var reader = await host.LoginAsync("log-reader");
        using var read = await reader.GetAsync("/api/v1/settings/local-logs");
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        using var denied = await reader.PutAsJsonAsync("/api/v1/settings/local-logs", new { retentionDays = 90 });
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [Fact]
    public async Task PerformanceRoutesEnforcePermissionsPaginateAndAuditConfiguration()
    {
        await using var host = await AcceptanceHost.StartAsync();
        const string path = "/api/v1/operations/performance";
        using (var anonymous = await host.Anonymous.GetAsync(path + "/settings"))
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        await host.JsonAsync(HttpMethod.Post, "/api/v1/admins", new { userName = "performance-reader", password = AcceptanceHost.Password,
            isEnabled = true, grants = new[] { new { permissionCode = "performance.read", resourceType = "", resourceKey = "" } } }, 201);
        using var reader = await host.LoginAsync("performance-reader");
        using (var response = await reader.GetAsync(path + "/settings")) Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using (var response = await reader.PutAsJsonAsync(path + "/settings", new PerformanceSettings())) Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using (var response = await reader.PostAsJsonAsync(path + "/diagnostic", new { enabled = true })) Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await host.JsonAsync(HttpMethod.Put, path + "/settings", new PerformanceSettings { SampleRate = -1 }, 400);
        await host.JsonAsync(HttpMethod.Put, path + "/settings", new PerformanceSettings { SampleRate = .1 });
        var diagnostic = await host.JsonAsync(HttpMethod.Post, path + "/diagnostic", new { enabled = true });
        Assert.InRange(diagnostic.GetProperty("diagnosticUntil").GetDateTimeOffset() - DateTimeOffset.UtcNow, TimeSpan.FromMinutes(14), TimeSpan.FromMinutes(16));
        await host.JsonAsync(HttpMethod.Get, "/api/v1/domains");
        var recorded = false;
        for (var attempt = 0; attempt < 30 && !recorded; attempt++)
        {
            await using var db = await host.Factory.CreateDbContextAsync();
            recorded = await db.PerformanceOperations.AnyAsync(x => x.Module == "api" && x.Name.Contains("/domains"));
            if (!recorded) await Task.Delay(100);
        }
        Assert.True(recorded, "An actual HTTP request should reach diagnostic storage in diagnostic mode.");
        await host.JsonAsync(HttpMethod.Post, path + "/diagnostic", new { enabled = false });
        var at = DateTimeOffset.UtcNow.AddMinutes(-5);
        await using (var db = await host.Factory.CreateDbContextAsync())
        {
            db.PerformanceOperations.AddRange(Enumerable.Range(0, 55).Select(_ => new PerformanceOperation
                { Module = "test", Name = "test-pagination", TraceId = new string('a', 32), ProcessId = "test", StartedAt = at, Slow = true }));
            await db.SaveChangesAsync();
        }
        var first = await host.JsonAsync(HttpMethod.Get, path + "/operations?module=test");
        Assert.Equal(50, first.GetProperty("items").GetArrayLength());
        var cursor = first.GetProperty("nextCursor").GetString()!;
        var second = await host.JsonAsync(HttpMethod.Get, path + "/operations?module=test&cursor=" + Uri.EscapeDataString(cursor));
        Assert.Equal(5, second.GetProperty("items").GetArrayLength());
        var ids = first.GetProperty("items").EnumerateArray().Concat(second.GetProperty("items").EnumerateArray()).Select(x => x.GetProperty("id").GetSnowflakeId()).ToArray();
        Assert.Equal(55, ids.Distinct().Count());
        var detail = await host.JsonAsync(HttpMethod.Get, path + "/operations/" + ids[0]);
        Assert.Empty(detail.GetProperty("stages").EnumerateArray());
        await host.JsonAsync(HttpMethod.Get, path + "/operations?cursor=bnVsbA==", expected: 400);
        await host.JsonAsync(HttpMethod.Get, path + "/summary?kind=invalid", expected: 400);
        var summary = await host.JsonAsync(HttpMethod.Get, path + "/summary");
        Assert.True(summary.GetProperty("approximatePercentiles").GetBoolean());
        await using var check = await host.Factory.CreateDbContextAsync();
        Assert.True(await check.AuditRecords.AnyAsync(x => x.Action == "performance.configure"));
        Assert.False(await check.PerformanceOperations.AnyAsync(x => x.Name.Contains("operations/performance")));
    }

    [Fact]
    public async Task OperationsMailSeparatesMetadataAndContentPermissionsAndAuditsContentAccess()
    {
        await using var host = await AcceptanceHost.StartAsync();
        var descriptor = await host.ContentStore.SaveAsync(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(
            "Message-ID: <case@example.test>\r\nFrom: Claim <claim@example.test>\r\nSubject: Case\r\n\r\nbody")), CancellationToken.None);
        var id = MailServer.Domain.SnowflakeIds.NewId();
        await using (var db = await host.Factory.CreateDbContextAsync())
        {
            db.Messages.Add(new StoredMessage { Id = id, ContentKey = descriptor.Key, Size = descriptor.Size,
                EnvelopeFrom = "real@example.test", InternetMessageId = "case@example.test",
                InternetMessageIdHash = MessageIdLookup.Hash("case@example.test") });
            await db.SaveChangesAsync();
        }
        var path = $"/api/v1/operations/messages/{id}";
        using (var anonymous = await host.Anonymous.GetAsync(path))
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        await host.JsonAsync(HttpMethod.Post, "/api/v1/admins", new { userName = "mail-reader", password = AcceptanceHost.Password,
            isEnabled = true, grants = new[] { new { permissionCode = "operations.mail.read", resourceType = "", resourceKey = "" } } }, 201);
        await host.JsonAsync(HttpMethod.Post, "/api/v1/admins", new { userName = "content-only", password = AcceptanceHost.Password,
            isEnabled = true, grants = new[] { new { permissionCode = "operations.mail.content.read", resourceType = "", resourceKey = "" } } }, 201);
        using var reader = await host.LoginAsync("mail-reader");
        using (var detail = await reader.GetAsync(path)) Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        using (var preview = await reader.GetAsync(path + "/content")) Assert.Equal(HttpStatusCode.Forbidden, preview.StatusCode);
        using var contentOnly = await host.LoginAsync("content-only");
        using (var preview = await contentOnly.GetAsync(path + "/content")) Assert.Equal(HttpStatusCode.Forbidden, preview.StatusCode);
        var rendered = await host.JsonAsync(HttpMethod.Get, path + "/content");
        Assert.Equal("Case", rendered.GetProperty("subject").GetString());
        using (var raw = await host.Admin.GetAsync(path + "/raw"))
        {
            Assert.Equal(HttpStatusCode.OK, raw.StatusCode);
            Assert.Contains("body", await raw.Content.ReadAsStringAsync());
        }
        await using var check = await host.Factory.CreateDbContextAsync();
        Assert.Equal(2, await check.AuditRecords.CountAsync(x => x.RelatedId == id.ToString()
            && (x.Action == "operations.mail.preview" || x.Action == "operations.mail.download")));
    }

    [Fact]
    public async Task AccountLoginCacheSettingsCanBeReadAndSaved()
    {
        await using var host = await AcceptanceHost.StartAsync(runAll: true);
        const string path = "/api/v1/settings/cache/account-login";
        var defaults = await host.JsonAsync(HttpMethod.Get, path);
        Assert.True(defaults.GetProperty("supported").GetBoolean());
        Assert.Equal(30, defaults.GetProperty("ttlSeconds").GetInt32());
        await host.JsonAsync(HttpMethod.Put, path, new { ttlSeconds = 90 });
        await host.JsonAsync(HttpMethod.Put, path, new { ttlSeconds = 0 }, 400);
        var saved = await host.JsonAsync(HttpMethod.Get, path);
        Assert.Equal(90, saved.GetProperty("ttlSeconds").GetInt32());
        using var denied = await host.Anonymous.GetAsync(path);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
    }

    [Fact]
    public async Task ConnectionProtectionCanBeSavedAndRequiresFirewallManagement()
    {
        await using var host = await AcceptanceHost.StartAsync();
        const string path = "/api/v1/security/connection-protection";
        var current = await host.JsonAsync(HttpMethod.Get, path);
        Assert.Equal(4096, current.GetProperty("maximumTrackedSources").GetInt32());
        var changed = ConnectionProtectionSettings.Default with
        {
            ImapLogin = new LoginProtection(10, 3, 0),
            MaximumTrackedSources = 512
        };
        await host.JsonAsync(HttpMethod.Put, path, changed);
        var saved = await host.JsonAsync(HttpMethod.Get, path);
        Assert.Equal(3, saved.GetProperty("imapLogin").GetProperty("maximumFailures").GetInt32());
        Assert.Equal(0, saved.GetProperty("imapLogin").GetProperty("blockMinutes").GetInt32());
        Assert.Equal(512, saved.GetProperty("maximumTrackedSources").GetInt32());
        Assert.Empty((await host.JsonAsync(HttpMethod.Get, path + "/status"))
            .GetProperty("processes").EnumerateArray());
        await host.JsonAsync(HttpMethod.Put, path, changed with { MaximumTrackedSources = 0 }, 400);
        using var anonymous = await host.Anonymous.GetAsync(path);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        await host.JsonAsync(HttpMethod.Post, "/api/v1/admins", new { userName = "firewall-reader", password = AcceptanceHost.Password,
            isEnabled = true, grants = new[] { new { permissionCode = "firewall.read", resourceType = "", resourceKey = "" } } }, 201);
        using var reader = await host.LoginAsync("firewall-reader");
        using var allowed = await reader.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        using var denied = await reader.PutAsJsonAsync(path, changed);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        await using var db = await host.Factory.CreateDbContextAsync();
        Assert.True(await db.SystemSettings.AnyAsync(x => x.Key == ConnectionProtectionSettingsService.Key));
        Assert.True(await db.AuditRecords.AnyAsync(x => x.Action == "security.connection-protection.update"));
    }

    [Fact]
    public async Task ConnectionProtectionSettingsReachTheMailHost()
    {
        await using var host = await AcceptanceHost.StartAsync(runAll: true);
        const string path = "/api/v1/security/connection-protection";
        await host.JsonAsync(HttpMethod.Put, path, ConnectionProtectionSettings.Default with
        {
            ImapLogin = new LoginProtection(15, 3, 30)
        });
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var status = await host.JsonAsync(HttpMethod.Get, path + "/status");
            if (status.GetProperty("processes").EnumerateArray().Any(x =>
                    x.GetProperty("state").GetString() == "applied")) return;
            await Task.Delay(100);
        }
        Assert.Fail("Mail host did not report applying the updated connection protection settings.");
    }

    [Fact]
    public async Task ResourceProfilesPropagateFromIndependentProcessToRunAll()
    {
        await using var host = await AcceptanceHost.StartAsync(runAll: true);
        foreach (var profileId in new[] { "4gb", "512mb" })
        {
            // This service writes from the test process; the mail host has its own cache and monitor.
            await host.SaveResourceProfileAsync(profileId);
            var applied = false;
            for (var attempt = 0; attempt < 100; attempt++)
            {
                var status = await host.JsonAsync(HttpMethod.Get, "/api/v1/settings/resources/status");
                applied = status.GetProperty("processes").EnumerateArray().Any(x =>
                    x.GetProperty("state").GetString() == "applied"
                    && x.GetProperty("usage").GetProperty("profileId").GetString() == profileId);
                if (applied)
                {
                    Assert.Equal(ResourceProfiles.Get(profileId).CacheBytes,
                        status.GetProperty("totalCacheBudgetBytes").GetInt64());
                    break;
                }
                await Task.Delay(100);
            }
            Assert.True(applied, $"Independent mail host did not apply {profileId}.");
        }
    }

    [Fact]
    public async Task ResourceSettingsAreValidatedPersistedAndPermissionProtected()
    {
        await using var host = await AcceptanceHost.StartAsync();
        const string path = "/api/v1/settings/resources";
        var original = await host.JsonAsync(HttpMethod.Get, path);
        Assert.Equal(7, original.GetProperty("profiles").GetArrayLength());
        await host.JsonAsync(HttpMethod.Put, path, new { profileId = "invalid" }, 400);
        await host.JsonAsync(HttpMethod.Put, path, new { profileId = "4gb" });
        Assert.Equal("4gb", (await host.JsonAsync(HttpMethod.Get, path)).GetProperty("profileId").GetString());
        var values = new ResourceValues(12 * 1024 * 1024, 1024 * 1024, 3, 20, 40, 4, 80, 3, 32);
        var custom = await host.JsonAsync(HttpMethod.Put, path, new ResourceSelection("4gb", values));
        Assert.Equal(3, custom.GetProperty("values").GetProperty("deliveryConcurrency").GetInt32());
        Assert.Equal(12 * 1024 * 1024, (await host.JsonAsync(HttpMethod.Get, path)).GetProperty("values").GetProperty("cacheBytes").GetInt64());
        await host.JsonAsync(HttpMethod.Put, path, new ResourceSelection("4gb", values with { EntryBytes = values.CacheBytes + 1 }), 400);
        var apiReported = false;
        var lastStatus = string.Empty;
        for (var attempt = 0; attempt < 50; attempt++)
        {
            var status = await host.JsonAsync(HttpMethod.Get, path + "/status");
            lastStatus = status.GetRawText();
            apiReported = status.GetProperty("processes").EnumerateArray().Any(process =>
                process.GetProperty("roles").EnumerateArray().Any(role => role.GetString() == "api")
                && process.GetProperty("state").GetString() == "applied");
            if (apiReported) break;
            await Task.Delay(100);
        }
        Assert.True(apiReported, $"The standalone API did not report its process status: {lastStatus}");
        using var anonymous = await host.Anonymous.GetAsync(path);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        await host.JsonAsync(HttpMethod.Post, "/api/v1/admins", new { userName = "resources-reader", password = AcceptanceHost.Password,
            isEnabled = true, grants = new[] { new { permissionCode = "settings.read", resourceType = "", resourceKey = "" } } }, 201);
        using var reader = await host.LoginAsync("resources-reader");
        using var read = await reader.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        using var forbidden = await reader.PutAsJsonAsync(path, new { profileId = "16gb" });
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        await using var db = await host.Factory.CreateDbContextAsync();
        var savedSetting = JsonDocument.Parse((await db.SystemSettings.SingleAsync(x => x.Key == ResourceSettingsService.Key)).Value);
        Assert.Equal("4gb", savedSetting.RootElement.GetProperty("profileId").GetString());
        Assert.Equal(12 * 1024 * 1024, savedSetting.RootElement.GetProperty("values").GetProperty("cacheBytes").GetInt64());
        Assert.True(await db.AuditRecords.AnyAsync(x => x.Action == "settings.resources.update"));
    }

    [Fact]
    public async Task QuotaTemplateEndpointsPreserveLegacyUpdatesAndPreviewQuotaReason()
    {
        await using var host = await AcceptanceHost.StartAsync();
        const string path = "/api/v1/settings/message-templates";
        var defaults = await host.JsonAsync(HttpMethod.Get, path + "/defaults");
        Assert.Contains("手动联系收件人", defaults.GetProperty("quotaExceededBody").GetString());
        var settings = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(defaults.GetRawText())!;
        settings["quotaExceededSubject"] = JsonSerializer.SerializeToElement("自定义超限退信");
        var saved = await host.JsonAsync(HttpMethod.Put, path, settings);
        Assert.Equal("自定义超限退信", saved.GetProperty("quotaExceededSubject").GetString());
        settings.Remove("quotaExceededSubject");
        settings.Remove("quotaExceededBody");
        settings["senderDisplayName"] = JsonSerializer.SerializeToElement("Legacy client");
        var legacy = await host.JsonAsync(HttpMethod.Put, path, settings);
        Assert.Equal("自定义超限退信", legacy.GetProperty("quotaExceededSubject").GetString());
        Assert.Equal(defaults.GetProperty("quotaExceededBody").GetString(), legacy.GetProperty("quotaExceededBody").GetString());
        var reloaded = await host.JsonAsync(HttpMethod.Get, path);
        Assert.Equal("自定义超限退信", reloaded.GetProperty("quotaExceededSubject").GetString());
        var preview = await host.JsonAsync(HttpMethod.Post, path + "/preview",
            new { subject = "超限：{recipient}", body = "<p>{reason}</p>", templateKind = "quota" });
        Assert.Contains("552 5.2.2", preview.GetProperty("renderedHtml").GetString());
        Assert.Contains("手动联系收件人", preview.GetProperty("renderedHtml").GetString());
        var oldPreview = await host.JsonAsync(HttpMethod.Post, path + "/preview", new { subject = "Failure", body = "<p>{reason}</p>" });
        Assert.Contains("550 5.1.1", oldPreview.GetProperty("renderedHtml").GetString());
    }

    [Fact]
    public async Task DomainDnsSettingsCanBeSavedFromGetResponse()
    {
        await using var host = await AcceptanceHost.StartAsync();
        var domain = await host.JsonAsync(HttpMethod.Post, "/api/v1/domains", new { name = "dns-save.invalid" }, 201);
        var domainId = domain.GetProperty("id").GetSnowflakeId();
        var path = $"/api/v1/domains/{domainId}/dns";
        var configuration = await host.JsonAsync(HttpMethod.Get, path);
        var settings = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            configuration.GetProperty("settings").GetRawText())!;
        settings["spfIpv4"] = JsonSerializer.SerializeToElement("203.0.113.25");

        var saved = await host.JsonAsync(HttpMethod.Put, path, settings);
        Assert.Equal("203.0.113.25", saved.GetProperty("settings").GetProperty("spfIpv4").GetString());
        Assert.Contains("ip4:203.0.113.25", saved.GetProperty("records")[0].GetProperty("value").GetString());

        await using var db = await host.Factory.CreateDbContextAsync();
        Assert.Equal("203.0.113.25", (await db.DomainDnsSettings.SingleAsync(x => x.DomainId == domainId)).SpfIpv4);
        Assert.True(await db.AuditRecords.AnyAsync(x => x.Action == "domain.dns.update" && x.Actor == "acceptance-admin"));

        settings["spfIpv4"] = JsonSerializer.SerializeToElement<string?>(null);
        using var invalid = await host.Admin.PutAsJsonAsync(path, settings);
        var problem = await AcceptanceHost.AssertProblemAsync(invalid, 400);
        Assert.True(problem.GetProperty("errors").TryGetProperty("spfIpv4", out _));
        Assert.False(problem.GetProperty("errors").TryGetProperty("domain", out _));
    }

    [Fact]
    public async Task DomainDnsOptionalFieldsAndConditionalRequirementsWorkOverHttp()
    {
        await using var host = await AcceptanceHost.StartAsync();
        var domain = await host.JsonAsync(HttpMethod.Post, "/api/v1/domains", new { name = "dns-optional.invalid" }, 201);
        var domainId = domain.GetProperty("id").GetSnowflakeId();
        var path = $"/api/v1/domains/{domainId}/dns";
        var configuration = await host.JsonAsync(HttpMethod.Get, path);
        var settings = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            configuration.GetProperty("settings").GetRawText())!;
        foreach (var field in new[]
        {
            "spfIpv4", "spfIpv6", "spfIncludes", "spfCustomMechanisms",
            "dmarcAggregateReportUris", "dmarcForensicReportUris", "dmarcFailureOptions",
            "mtaStsPolicyId", "mtaStsMxPatterns", "tlsReportUris", "daneTlsaRecords"
        }) settings[field] = JsonSerializer.SerializeToElement("");
        settings["dmarcPolicy"] = JsonSerializer.SerializeToElement("quarantine");
        settings["mtaStsMode"] = JsonSerializer.SerializeToElement("none");
        settings["mtaStsMaxAgeSeconds"] = JsonSerializer.SerializeToElement(-1);

        var saved = await host.JsonAsync(HttpMethod.Put, path, settings);
        Assert.Equal("0", saved.GetProperty("settings").GetProperty("dmarcFailureOptions").GetString());
        Assert.Equal("1", saved.GetProperty("settings").GetProperty("mtaStsPolicyId").GetString());
        Assert.Equal(604_800, saved.GetProperty("settings").GetProperty("mtaStsMaxAgeSeconds").GetInt32());
        Assert.Contains("fo=0", saved.GetProperty("records")[1].GetProperty("value").GetString());

        settings["tlsReportUris"] = JsonSerializer.SerializeToElement("mailto:reports@dns-optional.invalid");
        saved = await host.JsonAsync(HttpMethod.Put, path, settings);
        Assert.Contains(saved.GetProperty("records").EnumerateArray(), item =>
            item.GetProperty("name").GetString() == "_smtp._tls.dns-optional.invalid");

        settings["mtaStsMode"] = JsonSerializer.SerializeToElement("testing");
        settings["mtaStsMaxAgeSeconds"] = JsonSerializer.SerializeToElement(604_800);
        using (var missingMx = await host.Admin.PutAsJsonAsync(path, settings))
            Assert.Equal(HttpStatusCode.BadRequest, missingMx.StatusCode);
        settings["mtaStsPolicyId"] = JsonSerializer.SerializeToElement("20260925");
        settings["mtaStsMxPatterns"] = JsonSerializer.SerializeToElement("mail.dns-optional.invalid");
        saved = await host.JsonAsync(HttpMethod.Put, path, settings);
        Assert.Equal("testing", saved.GetProperty("settings").GetProperty("mtaStsMode").GetString());

        settings["daneEnabled"] = JsonSerializer.SerializeToElement(true);
        using (var missingTlsa = await host.Admin.PutAsJsonAsync(path, settings))
            Assert.Equal(HttpStatusCode.BadRequest, missingTlsa.StatusCode);
        settings["daneEnabled"] = JsonSerializer.SerializeToElement(false);
        await host.JsonAsync(HttpMethod.Put, path, settings);

        await using var db = await host.Factory.CreateDbContextAsync();
        Assert.True(await db.AuditRecords.CountAsync(x => x.Action == "domain.dns.update" && x.Actor == "acceptance-admin") >= 4);
    }

    [Fact]
    public async Task EveryOpenApiProtectedOperationRejectsAnonymousRequests()
    {
        await using var host = await AcceptanceHost.StartAsync();
        var specification = await host.JsonAsync(HttpMethod.Get, "/swagger/v1/swagger.json");
        var checkedOperations = 0;
        foreach (var path in specification.GetProperty("paths").EnumerateObject())
        {
            if (path.Name is "/api/v1/auth/token" or "/api/v1/session/csrf" or "/api/v1/session/login"
                || path.Name.StartsWith("/api/v1/health", StringComparison.Ordinal)) continue;
            foreach (var operation in path.Value.EnumerateObject())
            {
                if (operation.Name is not ("get" or "post" or "put" or "patch" or "delete")) continue;
                var url = Regex.Replace(path.Name, "\\{[^}]+\\}", _ => MailServer.Domain.SnowflakeIds.NewId().ToString());
                using var request = new HttpRequestMessage(new HttpMethod(operation.Name), url);
                if (operation.Name is "post" or "put" or "patch") request.Content = JsonContent.Create(new { });
                using var response = await host.Anonymous.SendAsync(request);
                Assert.True(response.StatusCode == HttpStatusCode.Unauthorized,
                    $"{operation.Name} {path.Name}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
                await AcceptanceHost.AssertProblemAsync(response, 401);
                checkedOperations++;
            }
        }
        Assert.True(checkedOperations >= 133, $"Only discovered {checkedOperations} protected operations.");
    }

    [Fact]
    public async Task AuthorizedReadRoutesAvoidServerErrors()
    {
        await using var host = await AcceptanceHost.StartAsync();
        var specification = await host.JsonAsync(HttpMethod.Get, "/swagger/v1/swagger.json");
        var failures = new List<string>();
        var checkedRoutes = 0;
        foreach (var path in specification.GetProperty("paths").EnumerateObject())
        {
            if (!path.Value.TryGetProperty("get", out _) || path.Name.StartsWith("/api/v1/session", StringComparison.Ordinal))
                continue;
            var url = Regex.Replace(path.Name, "\\{[^}]+\\}", _ => MailServer.Domain.SnowflakeIds.NewId().ToString());
            using var response = await host.Admin.GetAsync(url);
            if ((int)response.StatusCode >= 500)
                failures.Add($"GET {path.Name}: {(int)response.StatusCode}");
            checkedRoutes++;
        }
        Assert.True(checkedRoutes >= 55, $"Only checked {checkedRoutes} GET routes.");
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    [Fact]
    public async Task EmptyJsonBodiesNeverCauseInternalServerErrors()
    {
        await using var host = await AcceptanceHost.StartAsync();
        using (var emptyLogin = await host.Anonymous.PostAsJsonAsync("/api/v1/auth/token", new { }))
        {
            var problem = await AcceptanceHost.AssertProblemAsync(emptyLogin, 400);
            Assert.True(problem.GetProperty("errors").TryGetProperty("userName", out _));
            Assert.True(problem.GetProperty("errors").TryGetProperty("password", out _));
        }
        using (var emptySettings = await host.Admin.PutAsJsonAsync("/api/v1/settings/mailboxes", new { }))
        {
            var problem = await AcceptanceHost.AssertProblemAsync(emptySettings, 400);
            Assert.True(problem.GetProperty("errors").TryGetProperty("defaultFolders", out _));
        }
        var specification = await host.JsonAsync(HttpMethod.Get, "/swagger/v1/swagger.json");
        var failures = new List<string>();
        foreach (var path in specification.GetProperty("paths").EnumerateObject())
        {
            if (path.Name.StartsWith("/api/v1/session", StringComparison.Ordinal)) continue;
            foreach (var operation in path.Value.EnumerateObject())
            {
                if (operation.Name is not ("post" or "put" or "patch")
                    || !operation.Value.TryGetProperty("requestBody", out var body)
                    || !body.GetProperty("content").TryGetProperty("application/json", out _)) continue;
                var url = Regex.Replace(path.Name, "\\{[^}]+\\}", _ => MailServer.Domain.SnowflakeIds.NewId().ToString());
                using var request = new HttpRequestMessage(new HttpMethod(operation.Name), url) { Content = JsonContent.Create(new { }) };
                using var response = await host.Admin.SendAsync(request);
                if ((int)response.StatusCode >= 500) failures.Add($"{operation.Name} {path.Name}: {(int)response.StatusCode}");
            }
        }
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("/mailops", true)]
    public async Task CookieLoginRequiresCsrfAndProtectsWritesAndLogout(string pathBase, bool remember)
    {
        await using var host = await AcceptanceHost.StartAsync(pathBase: pathBase);
        var jar = new CookieContainer();
        using var cookies = new HttpClient(new HttpClientHandler { CookieContainer = jar })
        { BaseAddress = host.Anonymous.BaseAddress };
        var login = new { userName = "acceptance-admin", password = AcceptanceHost.Password, remember };
        using var rejectedLogin = await cookies.PostAsJsonAsync($"{pathBase}/api/v1/session/login", login);
        Assert.Equal(HttpStatusCode.BadRequest, rejectedLogin.StatusCode);
        await AcceptanceHost.AssertProblemAsync(rejectedLogin, 400);
        var csrf = await cookies.GetFromJsonAsync<JsonElement>($"{pathBase}/api/v1/session/csrf");
        cookies.DefaultRequestHeaders.Add(csrf.GetProperty("headerName").GetString()!, csrf.GetProperty("token").GetString());
        using var acceptedLogin = await cookies.PostAsJsonAsync($"{pathBase}/api/v1/session/login", login);
        Assert.Equal(HttpStatusCode.OK, acceptedLogin.StatusCode);
        var me = await cookies.GetFromJsonAsync<JsonElement>($"{pathBase}/api/v1/session/me");
        Assert.True(me.GetProperty("authenticated").GetBoolean());
        cookies.DefaultRequestHeaders.Remove(csrf.GetProperty("headerName").GetString()!);
        using var rejectedWrite = await cookies.PutAsJsonAsync($"{pathBase}/api/v1/settings/smtp", new { commandTimeoutSeconds = 301 });
        Assert.Equal(HttpStatusCode.BadRequest, rejectedWrite.StatusCode);
        await AcceptanceHost.AssertProblemAsync(rejectedWrite, 400);
        csrf = await cookies.GetFromJsonAsync<JsonElement>($"{pathBase}/api/v1/session/csrf");
        cookies.DefaultRequestHeaders.Add(csrf.GetProperty("headerName").GetString()!, csrf.GetProperty("token").GetString());
        using var acceptedWrite = await cookies.PutAsJsonAsync($"{pathBase}/api/v1/settings/smtp", new { commandTimeoutSeconds = 301 });
        Assert.Equal(HttpStatusCode.OK, acceptedWrite.StatusCode);
        var sessionUri = new Uri(cookies.BaseAddress!, $"{pathBase}/api/v1/session/me");
        var originalCookies = jar.GetCookieHeader(sessionUri);
        Assert.Contains("MailServer.Admin=", originalCookies);
        Assert.Contains("MailServer.Csrf=", originalCookies);
        using var replayClient = new HttpClient(new HttpClientHandler { UseCookies = false });
        replayClient.DefaultRequestHeaders.Add("Cookie", originalCookies);
        using var beforeLogout = await replayClient.GetAsync(sessionUri);
        Assert.Equal(HttpStatusCode.OK, beforeLogout.StatusCode);
        using var logout = await cookies.PostAsync($"{pathBase}/api/v1/session/logout", null);
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        Assert.DoesNotContain("MailServer.Admin=", jar.GetCookieHeader(sessionUri));
        Assert.DoesNotContain("MailServer.Csrf=", jar.GetCookieHeader(sessionUri));
        using var replayed = await replayClient.GetAsync(sessionUri);
        Assert.Equal(HttpStatusCode.Unauthorized, replayed.StatusCode);
        using var loggedOut = await cookies.GetAsync($"{pathBase}/api/v1/session/me");
        Assert.Equal(HttpStatusCode.Unauthorized, loggedOut.StatusCode);
    }

    [Fact]
    public async Task DomainAccountAndAliasHttpWritesPersistAndAreAudited()
    {
        await using var host = await AcceptanceHost.StartAsync();
        var domain = await host.JsonAsync(HttpMethod.Post, "/api/v1/domains", new { name = "acceptance.invalid" }, 201);
        var domainId = domain.GetProperty("id").GetSnowflakeId();
        var path = $"/api/v1/domains/{domainId}";
        await host.JsonAsync(HttpMethod.Put, path + "/details", new
        {
            mailHostName = "mail.acceptance.invalid", smtpHostName = "mail.acceptance.invalid",
            isActive = true, outboundIpAddresses = "", directDeliverSameDomain = true
        });
        await host.JsonAsync(HttpMethod.Put, path + "/quota", new { quotaBytes = 2_000_000_000L });
        var account = await host.JsonAsync(HttpMethod.Post, path + "/accounts", new
        { localPart = "receiver", password = AcceptanceHost.Password, quotaBytes = 100_000_000L }, 201);
        var accountId = account.GetProperty("id").GetSnowflakeId();
        await host.JsonAsync(HttpMethod.Patch, $"/api/v1/accounts/{accountId}", new { isEnabled = false, quotaBytes = 110_000_000L }, 204);
        await host.JsonAsync(HttpMethod.Post, path + "/accounts/batch-enable", new { ids = new[] { accountId } }, 204);
        await host.JsonAsync(HttpMethod.Post, $"/api/v1/accounts/{accountId}/password", new { password = "ChangedAcceptance_2026" }, 204);
        var alias = await host.JsonAsync(HttpMethod.Post, path + "/aliases", new
        { sourceLocalPart = "support", targetAccountId = accountId, mode = "SendReceive" }, 201);
        var aliasId = alias.GetProperty("id").GetSnowflakeId();
        await host.JsonAsync(HttpMethod.Put, path + $"/aliases/{aliasId}", new
        { sourceLocalPart = "help", targetAccountId = accountId, mode = "ReceiveOnly" });
        var found = await host.JsonAsync(HttpMethod.Get, path + "/accounts/search?search=receiver&page=1&pageSize=20");
        Assert.Equal(1, found.GetProperty("totalCount").GetInt32());
        await using (var db = await host.Factory.CreateDbContextAsync())
        {
            var storedAccount = await db.Accounts.SingleAsync(x => x.Id == accountId);
            Assert.True(storedAccount.IsEnabled);
            Assert.Equal(110_000_000L, storedAccount.QuotaBytes);
            Assert.Equal("help", (await db.Aliases.SingleAsync(x => x.Id == aliasId)).SourceLocalPart);
            Assert.True(await db.AuditRecords.CountAsync(x => x.Actor == "acceptance-admin") >= 7);
        }
        await host.JsonAsync(HttpMethod.Delete, $"/api/v1/aliases/{aliasId}", expected: 204);
        await host.JsonAsync(HttpMethod.Delete, $"/api/v1/accounts/{accountId}", expected: 409);
        await host.JsonAsync(HttpMethod.Post, path + "/accounts/batch-disable", new { ids = new[] { accountId } }, 204);
        await host.JsonAsync(HttpMethod.Delete, $"/api/v1/accounts/{accountId}", expected: 204);
        await using var deletedDb = await host.Factory.CreateDbContextAsync();
        Assert.NotNull((await deletedDb.Accounts.IgnoreQueryFilters().SingleAsync(x => x.Id == accountId)).DeletedAt);
    }

    [Fact]
    public async Task AdminAndApiKeyLifecycleEnforcesPermissionsAndRevocation()
    {
        await using var host = await AcceptanceHost.StartAsync();
        var grants = new[] { new { permissionCode = "dashboard.read" } };
        var reader = await host.JsonAsync(HttpMethod.Post, "/api/v1/admins", new
        { userName = "reader", password = AcceptanceHost.Password, isEnabled = true, grants }, 201);
        var readerId = reader.GetProperty("id").GetSnowflakeId();
        await host.JsonAsync(HttpMethod.Get, $"/api/v1/admins/{readerId}/grants");
        await host.JsonAsync(HttpMethod.Put, $"/api/v1/admins/{readerId}/grants", new { grants });
        using var cookieClient = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer() })
        { BaseAddress = host.Anonymous.BaseAddress };
        var csrf = await cookieClient.GetFromJsonAsync<JsonElement>("/api/v1/session/csrf");
        cookieClient.DefaultRequestHeaders.Add(csrf.GetProperty("headerName").GetString()!, csrf.GetProperty("token").GetString());
        using var cookieLogin = await cookieClient.PostAsJsonAsync("/api/v1/session/login", new
        { userName = "reader", password = AcceptanceHost.Password });
        Assert.Equal(HttpStatusCode.OK, cookieLogin.StatusCode);
        using var limited = await host.LoginAsync("reader");
        using var allowed = await limited.GetAsync("/api/v1/overview");
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        using var forbidden = await limited.GetAsync("/api/v1/settings/delivery");
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        await AcceptanceHost.AssertProblemAsync(forbidden, 403);
        using var escalation = await limited.PostAsJsonAsync("/api/v1/admins", new
        { userName = "escalated", password = AcceptanceHost.Password, isEnabled = true, grants = new[] { new { permissionCode = "*" } } });
        Assert.Equal(HttpStatusCode.Forbidden, escalation.StatusCode);
        var key = await host.JsonAsync(HttpMethod.Post, "/api/v1/api-keys", new { name = "reader-key", grants });
        var keyId = key.GetProperty("id").GetSnowflakeId();
        var expirationPath = $"/api/v1/api-keys/{keyId}/expiry";
        await host.JsonAsync(HttpMethod.Put, expirationPath, new { expiresAt = DateTimeOffset.UtcNow.AddDays(2) }, 204);
        await host.JsonAsync(HttpMethod.Put, expirationPath, new { expiresAt = (DateTimeOffset?)null }, 204);
        using var keyClient = new HttpClient { BaseAddress = host.Anonymous.BaseAddress };
        keyClient.DefaultRequestHeaders.Add("X-Api-Key", key.GetProperty("apiKey").GetString());
        using var keyAllowed = await keyClient.GetAsync("/api/v1/overview");
        Assert.Equal(HttpStatusCode.OK, keyAllowed.StatusCode);
        using var keyForbidden = await keyClient.GetAsync("/api/v1/domains");
        Assert.Equal(HttpStatusCode.Forbidden, keyForbidden.StatusCode);
        await host.JsonAsync(HttpMethod.Get, $"/api/v1/api-keys/{keyId}/grants");
        await host.JsonAsync(HttpMethod.Put, $"/api/v1/api-keys/{keyId}/grants", new { grants });
        var rotated = await host.JsonAsync(HttpMethod.Post, $"/api/v1/api-keys/{keyId}/refresh");
        using var oldKey = await keyClient.GetAsync("/api/v1/overview");
        Assert.Equal(HttpStatusCode.Unauthorized, oldKey.StatusCode);
        keyClient.DefaultRequestHeaders.Remove("X-Api-Key");
        keyClient.DefaultRequestHeaders.Add("X-Api-Key", rotated.GetProperty("apiKey").GetString());
        using var rotatedKey = await keyClient.GetAsync("/api/v1/overview");
        Assert.Equal(HttpStatusCode.OK, rotatedKey.StatusCode);
        await host.JsonAsync(HttpMethod.Delete, $"/api/v1/api-keys/{keyId}", expected: 204);
        using var removedKey = await keyClient.GetAsync("/api/v1/overview");
        Assert.Equal(HttpStatusCode.Unauthorized, removedKey.StatusCode);
        await host.JsonAsync(HttpMethod.Patch, $"/api/v1/admins/{readerId}", new { userName = "reader", isEnabled = false, password = (string?)null });
        using var disabled = await limited.GetAsync("/api/v1/overview");
        Assert.True(disabled.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden,
            $"Disabled administrator's JWT returned {(int)disabled.StatusCode}");
        using var disabledCookie = await cookieClient.GetAsync("/api/v1/session/me");
        Assert.Equal(HttpStatusCode.Unauthorized, disabledCookie.StatusCode);
        await host.JsonAsync(HttpMethod.Delete, $"/api/v1/admins/{readerId}", expected: 204);
        await using var db = await host.Factory.CreateDbContextAsync();
        Assert.False(await db.ApiKeys.AnyAsync(x => x.Id == keyId));
        Assert.False(await db.AdminUsers.AnyAsync(x => x.Id == readerId));
        Assert.True(await db.AuditRecords.AnyAsync(x => x.Action == "api-key.refresh"));
        Assert.True(await db.AuditRecords.AnyAsync(x => x.Action == "api-key.expiry.update"));
    }

    [Fact]
    public async Task RecycleBinBatchPurgeReturnsPerItemResultsAndAuditsOverHttp()
    {
        await using var host = await AcceptanceHost.StartAsync();
        var domain = new MailDomain { Name = "recycle-batch.invalid", UsedBytes = 42 };
        var account = new MailAccount { Domain = domain, LocalPart = "recipient", PasswordHash = "unused", UsedBytes = 42 };
        var mailbox = new Mailbox { Account = account, Name = "Trash" };
        var message = new MailboxMessage
        {
            Mailbox = mailbox, Uid = 1,
            Message = new StoredMessage { ContentKey = new string('f', 64), EnvelopeFrom = "sender@example.net", Size = 42 }
        };
        var pending = new CleanupQueueItem
        {
            ResourceType = CleanupResourceType.MailboxMessage, ResourceId = message.Id,
            AccountId = account.Id, DomainId = domain.Id, PurgeAfter = DateTimeOffset.UtcNow.AddDays(30)
        };
        var processing = new CleanupQueueItem
        {
            ResourceType = CleanupResourceType.ContentFile, ContentKey = "processing-content",
            Status = CleanupQueueStatus.Processing, PurgeAfter = DateTimeOffset.UtcNow.AddDays(30)
        };
        await using (var db = await host.Factory.CreateDbContextAsync())
        {
            db.MailboxMessages.Add(message);
            db.CleanupQueue.AddRange(pending, processing);
            await db.SaveChangesAsync();
        }
        var list = await host.JsonAsync(HttpMethod.Get, "/api/v1/recycle-bin/search?resourceType=MailboxMessage");
        Assert.Equal("sender@example.net", list.GetProperty("items")[0].GetProperty("sender").GetString());
        Assert.Equal("（主题不可读取）", list.GetProperty("items")[0].GetProperty("subject").GetString());
        using (var anonymous = await host.Anonymous.PostAsJsonAsync("/api/v1/recycle-bin/batch/purge", new { ids = new[] { pending.Id } }))
            await AcceptanceHost.AssertProblemAsync(anonymous, 401);
        await host.JsonAsync(HttpMethod.Post, "/api/v1/admins", new
        {
            userName = "recycle-reader", password = AcceptanceHost.Password, isEnabled = true,
            grants = new[] { new { permissionCode = "task.read" } }
        }, 201);
        using (var reader = await host.LoginAsync("recycle-reader"))
        using (var forbidden = await reader.PostAsJsonAsync("/api/v1/recycle-bin/batch/purge", new { ids = new[] { pending.Id } }))
            await AcceptanceHost.AssertProblemAsync(forbidden, 403);
        using (var invalid = await host.Admin.PostAsJsonAsync("/api/v1/recycle-bin/batch/purge", new { ids = new[] { pending.Id, pending.Id } }))
            await AcceptanceHost.AssertProblemAsync(invalid, 400);
        var result = await host.JsonAsync(HttpMethod.Post, "/api/v1/recycle-bin/batch/purge",
            new { ids = new[] { pending.Id, processing.Id, MailServer.Domain.SnowflakeIds.NewId() } });
        Assert.Equal("deleted", result.GetProperty("results")[0].GetProperty("status").GetString());
        Assert.Equal("conflict", result.GetProperty("results")[1].GetProperty("status").GetString());
        Assert.Equal("notFound", result.GetProperty("results")[2].GetProperty("status").GetString());
        await using var verified = await host.Factory.CreateDbContextAsync();
        Assert.Equal(CleanupQueueStatus.Completed, (await verified.CleanupQueue.SingleAsync(x => x.Id == pending.Id)).Status);
        Assert.Equal(CleanupQueueStatus.Processing, (await verified.CleanupQueue.SingleAsync(x => x.Id == processing.Id)).Status);
        Assert.True(await verified.AuditRecords.AnyAsync(x => x.Action == "recycle.purge" && x.Actor == "acceptance-admin"));
    }

    [Fact]
    public async Task QueueHttpRejectsActiveLeaseAndReturnsPerItemBatchResults()
    {
        await using var host = await AcceptanceHost.StartAsync();
        var message = new StoredMessage
        {
            ContentKey = "acceptance-message", EnvelopeFrom = "sender@acceptance.invalid", Size = 42
        };
        var failed = new DeliveryJob
        {
            Message = message, Sender = "sender@acceptance.invalid",
            Recipient = "remote@example.invalid", Status = DeliveryStatus.Failed, Attempts = 2
        };
        var leased = new DeliveryJob
        {
            Message = message, Sender = "sender@acceptance.invalid",
            Recipient = "other@example.invalid", Status = DeliveryStatus.Processing,
            Attempts = 1, LeaseOwner = "acceptance-worker", LeaseUntil = DateTimeOffset.UtcNow.AddMinutes(5)
        };
        var concurrent = new DeliveryJob
        {
            Message = message, Sender = "sender@acceptance.invalid",
            Recipient = "parallel@example.invalid", Status = DeliveryStatus.Failed, Attempts = 3
        };
        await using (var db = await host.Factory.CreateDbContextAsync())
        {
            db.Messages.Add(message);
            db.DeliveryJobs.AddRange(failed, leased, concurrent);
            await db.SaveChangesAsync();
        }
        await host.JsonAsync(HttpMethod.Get, "/api/v1/queues?page=1&pageSize=20");
        await host.JsonAsync(HttpMethod.Get, "/api/v1/queues/summary");
        await host.JsonAsync(HttpMethod.Post, $"/api/v1/queues/{failed.Id}/retry", new { }, 400);
        await host.JsonAsync(HttpMethod.Delete, $"/api/v1/queues/{leased.Id}", expected: 409);
        var simultaneous = await Task.WhenAll(
            host.Admin.PostAsJsonAsync($"/api/v1/queues/{concurrent.Id}/retry", new { expectedAttempts = 3 }),
            host.Admin.PostAsJsonAsync($"/api/v1/queues/{concurrent.Id}/retry", new { expectedAttempts = 3 }));
        try
        {
            Assert.Equal(new[] { 202, 409 }, simultaneous.Select(response => (int)response.StatusCode).Order().ToArray());
        }
        finally
        {
            foreach (var response in simultaneous) response.Dispose();
        }
        var version = new Dictionary<long, int> { [failed.Id] = 2, [leased.Id] = 1 };
        var retry = await host.JsonAsync(HttpMethod.Post, "/api/v1/queues/batch/retry",
            new { ids = new[] { failed.Id, leased.Id }, expectedAttempts = version });
        Assert.Equal(1, retry.GetProperty("succeeded").GetInt32());
        Assert.Equal("Conflict", retry.GetProperty("items")[1].GetProperty("status").GetString());
        var repeated = await host.JsonAsync(HttpMethod.Post, "/api/v1/queues/batch/retry",
            new { ids = new[] { failed.Id }, expectedAttempts = new Dictionary<long, int> { [failed.Id] = 2 } });
        Assert.Equal("Conflict", repeated.GetProperty("items")[0].GetProperty("status").GetString());
        var deletion = await host.JsonAsync(HttpMethod.Post, "/api/v1/queues/batch/delete",
            new { ids = new[] { failed.Id, leased.Id } });
        Assert.Equal("Succeeded", deletion.GetProperty("items")[0].GetProperty("status").GetString());
        Assert.Equal("Conflict", deletion.GetProperty("items")[1].GetProperty("status").GetString());
        await using var verified = await host.Factory.CreateDbContextAsync();
        Assert.False(await verified.DeliveryJobs.AnyAsync(x => x.Id == failed.Id));
        Assert.True(await verified.DeliveryJobs.AnyAsync(x => x.Id == leased.Id));
        Assert.True(await verified.AuditRecords.AnyAsync(x => x.Action == "queue.batch-retry"));
        Assert.True(await verified.AuditRecords.AnyAsync(x => x.Action == "queue.batch-delete"));
    }

    [Fact]
    public async Task SettingsFirewallAndAuditHttpWorkflowsPersist()
    {
        await using var host = await AcceptanceHost.StartAsync();
        foreach (var section in new[] { "delivery", "smtp", "mailboxes", "message-templates", "certificates" })
            await host.JsonAsync(HttpMethod.Get, "/api/v1/settings/" + section);
        await host.JsonAsync(HttpMethod.Put, "/api/v1/settings/delivery", new
        { batchSize = 11, leaseSeconds = 120, maximumAttempts = 8, pollIntervalSeconds = 7 });
        await host.JsonAsync(HttpMethod.Put, "/api/v1/settings/smtp", new { commandTimeoutSeconds = 222 });
        await host.JsonAsync(HttpMethod.Put, "/api/v1/settings/mailboxes", new { defaultFolders = new[] { "INBOX", "Sent", "QA" } });
        await host.JsonAsync(HttpMethod.Put, "/api/v1/settings/certificates", new { defaultMailHostName = (string?)null, allowSingleCertificateFallback = false });
        var defaults = await host.JsonAsync(HttpMethod.Get, "/api/v1/settings/message-templates/defaults");
        await host.JsonAsync(HttpMethod.Put, "/api/v1/settings/message-templates", defaults);
        await host.JsonAsync(HttpMethod.Post, "/api/v1/settings/message-templates/preview", new { subject = "QA", body = "<p>Safe preview</p>" });
        await host.JsonAsync(HttpMethod.Post, "/api/v1/settings/message-templates/preview", new { subject = "QA", body = "<script>alert(1)</script>" }, 400);
        var saved = await host.JsonAsync(HttpMethod.Get, "/api/v1/settings/smtp");
        Assert.Equal(222, saved.GetProperty("commandTimeoutSeconds").GetInt32());
        var firewall = await host.JsonAsync(HttpMethod.Post, "/api/v1/firewall/rules", new { cidr = "192.0.2.19/32", note = "acceptance" }, 201);
        var firewallId = firewall.GetProperty("id").GetSnowflakeId();
        await host.JsonAsync(HttpMethod.Post, "/api/v1/firewall/rules", new { cidr = "192.0.2.19/32", note = "duplicate" }, 409);
        await host.JsonAsync(HttpMethod.Put, $"/api/v1/firewall/rules/{firewallId}", new { isEnabled = false, note = "updated" });
        await host.JsonAsync(HttpMethod.Get, "/api/v1/firewall/rules/search?search=updated&page=1&pageSize=20");
        await host.JsonAsync(HttpMethod.Delete, $"/api/v1/firewall/rules/{firewallId}", expected: 204);
        var audit = await host.JsonAsync(HttpMethod.Get, "/api/v1/audit?page=1&pageSize=100");
        Assert.True(audit.GetProperty("totalCount").GetInt32() >= 5);
        var auditId = audit.GetProperty("items")[0].GetProperty("id").GetSnowflakeId();
        await host.JsonAsync(HttpMethod.Get, $"/api/v1/audit/{auditId}");
        using var export = await host.Admin.PostAsJsonAsync("/api/v1/audit/export", new { ids = new[] { auditId } });
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);
        Assert.NotNull(export.Content.Headers.ContentDisposition);
        Assert.DoesNotContain(AcceptanceHost.Password, await export.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task AccountDirectorySearchPermissionsRebindingAndPersistence()
    {
        await using var host = await AcceptanceHost.StartAsync();
        var domain = await host.JsonAsync(HttpMethod.Post, "/api/v1/domains", new { name = "directory.invalid" }, 201);
        var id = domain.GetProperty("id").GetSnowflakeId();
        var root = $"/api/v1/domains/{id}";
        var account = await host.JsonAsync(HttpMethod.Post, root + "/accounts", new { localPart = "owner", password = AcceptanceHost.Password, quotaBytes = 1073741824L }, 201);
        var accountId = account.GetProperty("id").GetSnowflakeId();
        long secondId;
        await using (var db = await host.Factory.CreateDbContextAsync())
        {
            var second = new MailAccount { DomainId = id, LocalPart = "second", PasswordHash = "unused" };
            secondId = second.Id;
            db.Accounts.Add(second);
            for (var i = 0; i < 24; i++) db.Accounts.Add(new MailAccount { DomainId = id, LocalPart = $"paging{i:00}", PasswordHash = "unused" });
            db.Aliases.Add(new MailAlias { DomainId = id, SourceLocalPart = "orphan", TargetAccountId = null });
            await db.SaveChangesAsync();
        }
        var first = await host.JsonAsync(HttpMethod.Post, root + "/aliases", new { sourceLocalPart = "sales-one", targetAccountId = accountId, mode = "SendReceive" }, 201);
        await host.JsonAsync(HttpMethod.Post, root + "/aliases", new { sourceLocalPart = "sales-two", targetAccountId = accountId, mode = "ReceiveOnly" }, 201);
        var result = await host.JsonAsync(HttpMethod.Get, root + "/account-directory/search?query=sales&page=1&pageSize=5");
        Assert.Equal(1, result.GetProperty("totalCount").GetInt32());
        Assert.Equal(2, result.GetProperty("items")[0].GetProperty("matchedAliasCount").GetInt32());
        Assert.Equal(accountId, result.GetProperty("items")[0].GetProperty("id").GetSnowflakeId());
        var next = await host.JsonAsync(HttpMethod.Get, root + "/account-directory/search?page=2&pageSize=20");
        Assert.Equal(26, next.GetProperty("totalCount").GetInt32());
        Assert.Equal(6, next.GetProperty("items").GetArrayLength());
        var late = await host.JsonAsync(HttpMethod.Get, root + "/account-directory/search?query=paging23");
        Assert.Equal(1, late.GetProperty("totalCount").GetInt32());
        var pending = await host.JsonAsync(HttpMethod.Get, root + "/account-directory/aliases?pending=true");
        Assert.Equal(1, pending.GetProperty("totalCount").GetInt32());
        var orphanId = pending.GetProperty("items")[0].GetProperty("id").GetSnowflakeId();
        await host.JsonAsync(HttpMethod.Put, root + $"/aliases/{orphanId}", new { targetAccountId = secondId, mode = "ReceiveOnly" });
        pending = await host.JsonAsync(HttpMethod.Get, root + "/account-directory/aliases?pending=true");
        Assert.Equal(0, pending.GetProperty("totalCount").GetInt32());
        await host.JsonAsync(HttpMethod.Put, root + $"/aliases/{first.GetProperty("id").GetSnowflakeId()}", new { targetAccountId = secondId });
        var related = await host.JsonAsync(HttpMethod.Get, root + $"/account-directory/aliases?accountId={accountId}");
        Assert.Equal(1, related.GetProperty("totalCount").GetInt32());
        await host.JsonAsync(HttpMethod.Get, root + $"/account-directory/accounts/{MailServer.Domain.SnowflakeIds.NewId()}", expected: 404);
        var other = await host.JsonAsync(HttpMethod.Post, "/api/v1/domains", new { name = "boundary.invalid" }, 201);
        var otherId = other.GetProperty("id").GetSnowflakeId();
        await host.JsonAsync(HttpMethod.Get, $"/api/v1/domains/{otherId}/account-directory/accounts/{accountId}", expected: 404);
        await host.JsonAsync(HttpMethod.Post, $"/api/v1/domains/{otherId}/aliases", new { sourceLocalPart = "cross", targetAccountId = accountId, mode = "SendReceive" }, 409);
        foreach (var kind in new[] { "account", "alias" })
        {
            await host.JsonAsync(HttpMethod.Post, "/api/v1/admins", new { userName = kind + "-reader", password = AcceptanceHost.Password, isEnabled = true,
                grants = new[] { new { permissionCode = $"domain.{kind}.read", resourceType = "domain", resourceKey = id.ToString() } } }, 201);
            using var reader = await host.LoginAsync(kind + "-reader");
            var visibleDomains = await reader.GetFromJsonAsync<JsonElement>("/api/v1/account-directories");
            Assert.Equal(1, visibleDomains.GetProperty("totalCount").GetInt32());
            Assert.Equal(id, visibleDomains.GetProperty("items")[0].GetProperty("id").GetSnowflakeId());
            var search = await reader.GetFromJsonAsync<JsonElement>(root + "/account-directory/search?query=sales");
            Assert.Equal(kind == "account" ? 0 : 2, search.GetProperty("totalCount").GetInt32());
            var detail = await reader.GetFromJsonAsync<JsonElement>(root + $"/account-directory/accounts/{accountId}");
            if (kind == "alias") Assert.Equal(JsonValueKind.Null, detail.GetProperty("quotaBytes").ValueKind);
            else Assert.Equal(JsonValueKind.Null, detail.GetProperty("aliasCount").ValueKind);
            using var forbidden = await reader.PatchAsJsonAsync($"/api/v1/accounts/{accountId}", new { isEnabled = false });
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
            using var boundary = await reader.GetAsync($"/api/v1/domains/{otherId}/account-directory/search");
            Assert.Equal(HttpStatusCode.Forbidden, boundary.StatusCode);
            using var aliases = await reader.GetAsync(root + "/account-directory/aliases");
            Assert.Equal(kind == "alias" ? HttpStatusCode.OK : HttpStatusCode.Forbidden, aliases.StatusCode);
        }
        await using (var db = await host.Factory.CreateDbContextAsync())
        {
            Assert.Equal(secondId, (await db.Aliases.SingleAsync(x => x.Id == orphanId)).TargetAccountId);
            Assert.True(await db.AuditRecords.AnyAsync(x => x.Action == "alias.update" && x.Resource == "alias:" + orphanId));
        }
        var audit = await host.JsonAsync(HttpMethod.Get, "/api/v1/audit?page=1&pageSize=100");
        Assert.True(audit.GetProperty("totalCount").GetInt32() > 0);
    }

    private sealed class AcceptanceHost : IAsyncDisposable
    {
        public const string Password = "AcceptanceOnly_2026";
        private readonly ServiceProvider services;
        private readonly Process process;
        private readonly List<string> logs = [];
        public HttpClient Anonymous { get; }
        public HttpClient Admin { get; }
        public IDbContextFactory<MailDbContext> Factory => services.GetRequiredService<IDbContextFactory<MailDbContext>>();
        public IMessageContentStore ContentStore => services.GetRequiredService<IMessageContentStore>();

        private AcceptanceHost(ServiceProvider services, Process process, Uri address)
        {
            this.services = services;
            this.process = process;
            Anonymous = new HttpClient { BaseAddress = address, Timeout = TimeSpan.FromSeconds(30) };
            Admin = new HttpClient { BaseAddress = address, Timeout = TimeSpan.FromSeconds(30) };
            process.OutputDataReceived += (_, args) => { if (args.Data is { } line) lock (logs) logs.Add(line); };
            process.ErrorDataReceived += (_, args) => { if (args.Data is { } line) lock (logs) logs.Add(line); };
        }

        public Task<ResourceSettingsView> SaveResourceProfileAsync(string id) =>
            services.GetRequiredService<ResourceSettingsService>().SaveAsync(id, "independent-process", CancellationToken.None);

        public static async Task<AcceptanceHost> StartAsync(bool runAll = false, string pathBase = "")
        {
            var root = Path.Combine(Path.GetTempPath(), "mailserver-http-acceptance-" + MailServer.Domain.SnowflakeIds.NewId().ToString());
            Directory.CreateDirectory(root);
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            var values = new Dictionary<string, string?>
            {
                ["Database:Provider"] = "Sqlite",
                ["ConnectionStrings:MailDatabase"] = $"Data Source={Path.Combine(root, "acceptance.db")}",
                ["Storage:RootPath"] = Path.Combine(root, "messages"),
                ["SecurityAssets:RootPath"] = Path.Combine(root, "security"),
                ["AdminServer:PathBase"] = pathBase,
                ["AdminServer:BindAddress"] = "127.0.0.1", ["AdminServer:Http:Enabled"] = "true",
                ["AdminServer:Http:Port"] = port.ToString(), ["AdminServer:Https:Enabled"] = "false",
                ["Jwt:SigningKey"] = "acceptance-only-signing-key-" + MailServer.Domain.SnowflakeIds.NewId().ToString(),
                ["RunAll:Enabled"] = runAll.ToString(), ["MailServerLogging:File:Enabled"] = "false",
                ["Smtp:Endpoints:0:Address"] = "127.0.0.1", ["Smtp:Endpoints:0:Port"] = "0",
                ["Smtp:Endpoints:0:Security"] = "Plain",
                ["Imap:Endpoints:0:Address"] = "127.0.0.1", ["Imap:Endpoints:0:Port"] = "0",
                ["Imap:Endpoints:0:Security"] = "Plain",
                ["Logging:LogLevel:Default"] = "Warning"
            };
            var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
            var collection = new ServiceCollection().AddSingleton<IConfiguration>(config).AddLogging().AddMailServerInfrastructure(config);
            var services = collection.BuildServiceProvider();
            await using (var db = await services.GetRequiredService<IDbContextFactory<MailDbContext>>().CreateDbContextAsync())
                await db.Database.MigrateAsync();
            await services.GetRequiredService<AdminApplicationService>().CreateAdminAsync("acceptance-admin", Password, CancellationToken.None);
            var configPath = Path.Combine(root, "mailserver.json");
            await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(values));
            var start = new ProcessStartInfo("dotnet")
            { WorkingDirectory = root, RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add(typeof(AdminApiProblems).Assembly.Location);
            start.Environment[PortableConfiguration.EnvironmentVariable] = configPath;
            var process = new Process { StartInfo = start };
            var host = new AcceptanceHost(services, process, new Uri($"http://127.0.0.1:{port}"));
            try
            {
                process.Start();
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                for (var i = 0; i < 100; i++)
                {
                    if (process.HasExited) throw new InvalidOperationException(string.Join(Environment.NewLine, host.logs));
                    try
                    {
                        using var ready = await host.Anonymous.GetAsync($"{pathBase}/api/v1/health/ready");
                        if (ready.IsSuccessStatusCode) break;
                    }
                    catch (HttpRequestException) { }
                    await Task.Delay(100);
                }
                using var login = await host.Anonymous.PostAsJsonAsync($"{pathBase}/api/v1/auth/token", new { userName = "acceptance-admin", password = Password });
                login.EnsureSuccessStatusCode();
                var token = await login.Content.ReadFromJsonAsync<JsonElement>();
                host.Admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.GetProperty("accessToken").GetString());
                return host;
            }
            catch { await host.DisposeAsync(); throw; }
        }

        public async Task<JsonElement> JsonAsync(HttpMethod method, string url, object? body = null, int expected = 200)
        {
            using var request = new HttpRequestMessage(method, url);
            if (body is not null) request.Content = JsonContent.Create(body);
            using var response = await Admin.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True((int)response.StatusCode == expected, $"{method} {url}: expected {expected}, got {(int)response.StatusCode}: {text}");
            return string.IsNullOrEmpty(text) ? default : JsonDocument.Parse(text).RootElement.Clone();
        }

        public async Task<HttpClient> LoginAsync(string userName)
        {
            using var login = await Anonymous.PostAsJsonAsync("/api/v1/auth/token", new { userName, password = Password });
            login.EnsureSuccessStatusCode();
            var token = await login.Content.ReadFromJsonAsync<JsonElement>();
            var client = new HttpClient { BaseAddress = Anonymous.BaseAddress };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.GetProperty("accessToken").GetString());
            return client;
        }

        public static async Task<JsonElement> AssertProblemAsync(HttpResponseMessage response, int status)
        {
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(status, problem.GetProperty("status").GetInt32());
            Assert.False(string.IsNullOrEmpty(problem.GetProperty("traceId").GetString()));
            return problem;
        }

        public async ValueTask DisposeAsync()
        {
            if (process.Id != 0 && !process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
            process.Dispose();
            Anonymous.Dispose();
            Admin.Dispose();
            await services.DisposeAsync();
        }
    }
}
