using MailServer.Domain;
using MailServer.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;
using Xunit;

namespace MailServer.Tests;

public sealed class DomainProbeTests
{
    [Fact]
    public async Task ProbeQueuesOneMessagePersistsDiagnosticsAndConfirmsCorrelatedSmtpReply()
    {
        var root = Directory.CreateTempSubdirectory("mailserver-domain-probe-").FullName;
        try
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:Provider"] = "Sqlite",
                ["ConnectionStrings:MailDatabase"] = $"Data Source={Path.Combine(root, "mail.db")}",
                ["Storage:RootPath"] = Path.Combine(root, "content"),
                ["SecurityAssets:RootPath"] = Path.Combine(root, "security")
            }).Build();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(configuration);
            services.AddMailServerInfrastructure(configuration);
            services.AddSingleton<DomainProbeService>();
            await using var provider = services.BuildServiceProvider();
            var factory = provider.GetRequiredService<IDbContextFactory<MailDbContext>>();
            var probes = provider.GetRequiredService<DomainProbeService>();
            var queue = provider.GetRequiredService<IDeliveryQueue>();
            var inbound = provider.GetRequiredService<IInboundMessageService>();
            var token = CancellationToken.None;

            const string sender = "qa@probe.test";
            const string recipient = "inbox@external.test";
            var domain = new MailDomain { Name = "probe.test" };
            await using (var db = await factory.CreateDbContextAsync(token))
            {
                await db.Database.MigrateAsync(token);
                db.Accounts.Add(new MailAccount { LocalPart = "qa", Domain = domain, PasswordHash = "unused" });
                db.Accounts.Add(new MailAccount { LocalPart = "other", Domain = domain, PasswordHash = "unused" });
                await db.SaveChangesAsync(token);
            }

            Assert.Null(await probes.GetLatestAsync(domain.Id, token));
            await Assert.ThrowsAsync<FormatException>(() => probes.StartAsync(domain.Id, sender, "other@probe.test", "operator", token));
            await Assert.ThrowsAsync<FormatException>(() => probes.StartAsync(domain.Id, "missing@probe.test", recipient, "operator", token));
            var probe = await probes.StartAsync(domain.Id, sender, recipient, "operator", token);
            Assert.Equal(DeliveryStatus.Pending, probe.Status);
            await Assert.ThrowsAsync<DomainProbeCooldownException>(() => probes.StartAsync(domain.Id, sender, recipient, "operator", token));

            var lease = Assert.Single(await queue.LeaseAsync("probe-worker", 5, TimeSpan.FromMinutes(1), token));
            Assert.Equal(probe.DeliveryJobId, lease.Id);
            Assert.Equal(domain.Id, lease.Job.RouteDomainId);
            var rejected = DeliveryResult.Temporary("450 Mailbox unavailable", "mx.external.test:25",
                new DeliveryDiagnostic("SMTP", SmtpStatusCode: "450", TlsProtocol: "Tls13") { Route = "Relay" });
            Assert.True((await queue.CompleteAsync(lease, rejected, token)).Applied);
            var deferred = (await probes.GetLatestAsync(domain.Id, token))!;
            Assert.Equal(DeliveryStatus.Deferred, deferred.Status);
            Assert.NotNull(deferred.NextAttemptAt);
            Assert.Equal("450", deferred.SmtpStatusCode);
            Assert.Equal("Relay", deferred.Route);
            Assert.Equal("Tls13", deferred.TlsProtocol);
            Assert.Equal("mx.external.test:25", deferred.RemoteHost);

            await queue.RetryNowAsync(lease.Id, token);
            lease = Assert.Single(await queue.LeaseAsync("probe-worker", 5, TimeSpan.FromMinutes(1), token));
            Assert.True((await queue.CompleteAsync(lease, DeliveryResult.Success("250 accepted", "mx.external.test:25",
                new DeliveryDiagnostic("SMTP", SmtpStatusCode: "250", TlsProtocol: "Tls13") { Route = "DirectMx" }), token)).Applied);
            var reference = Assert.IsType<string>(lease.Job.Message.InternetMessageId);
            await ReceiveAsync("spoof@external.test", sender, reference);
            await ReceiveAsync(recipient, "other@probe.test", reference);
            await ReceiveAsync(recipient, sender, "mailserver-probe-incorrect@probe.test");
            await ReceiveAsync(recipient, sender, reference, autoSubmitted: true);
            Assert.Null((await probes.GetLatestAsync(domain.Id, token))!.ReplyMessageId);

            var accepted = await ReceiveAsync(recipient, sender, reference);
            await ReceiveAsync(recipient, sender, reference);
            var verified = (await probes.GetLatestAsync(domain.Id, token))!;
            Assert.Equal(DeliveryStatus.Delivered, verified.Status);
            Assert.Equal("250 accepted", verified.SmtpResponse);
            Assert.Equal("DirectMx", verified.Route);
            Assert.Equal(accepted.MessageId, verified.ReplyMessageId);
            Assert.NotNull(verified.RepliedAt);

            async Task<InboundAcceptance> ReceiveAsync(string from, string to, string inReplyTo, bool autoSubmitted = false)
            {
                using var response = new MimeMessage
                {
                    From = { MailboxAddress.Parse(from) },
                    To = { MailboxAddress.Parse(to) },
                    Subject = "Re: test",
                    InReplyTo = inReplyTo,
                    Body = new TextPart("plain") { Text = "Received." }
                };
                if (autoSubmitted) response.Headers.Add("Auto-Submitted", "auto-replied");
                await using var content = new MemoryStream();
                await response.WriteToAsync(content, token);
                content.Position = 0;
                return await inbound.AcceptAsync(new InboundEnvelope(from, [to], null, "192.0.2.10", "external.test"), content, token);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, recursive: true);
        }
    }
}
