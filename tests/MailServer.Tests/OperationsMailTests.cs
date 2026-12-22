using System.Text;
using MailServer.Domain;
using MailServer.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MailServer.Tests;

public sealed class OperationsMailTests
{
    [Fact]
    public async Task SqliteMigrationAndSearchReuseExistingMessagesCopiesAndRawContent()
    {
        var root = Path.Combine(Path.GetTempPath(), $"mailserver-operations-{MailServer.Domain.SnowflakeIds.NewId()}");
        Directory.CreateDirectory(root);
        try
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:Provider"] = "Sqlite",
                ["ConnectionStrings:MailDatabase"] = $"Data Source={Path.Combine(root, "mail.db")}",
                ["LocalLogs:Path"] = Path.Combine(root, "logs.db"),
                ["Storage:RootPath"] = Path.Combine(root, "content"),
                ["SecurityAssets:RootPath"] = Path.Combine(root, "security")
            }).Build();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(configuration);
            services.AddMailServerInfrastructure(configuration);
            await using var provider = services.BuildServiceProvider();
            var factory = provider.GetRequiredService<IDbContextFactory<MailDbContext>>();
            var contentStore = provider.GetRequiredService<IMessageContentStore>();
            var mail = provider.GetRequiredService<OperationsMailService>();
            var rules = provider.GetRequiredService<MailRuleService>();
            await using (var db = await factory.CreateDbContextAsync())
                await db.Database.MigrateAsync();
            var ids = new List<long>();
            long domainId = 0;
            for (var index = 0; index < 2; index++)
            {
                await using var raw = new MemoryStream(Encoding.UTF8.GetBytes(
                    $"Message-ID: <complaint@example.test>\r\nFrom: Header <claimed@example.test>\r\nSubject: report {index}\r\n\r\nbody {index}"));
                var descriptor = await contentStore.SaveAsync(raw, CancellationToken.None);
                await using var db = await factory.CreateDbContextAsync();
                var domain = index == 0 ? new MailDomain { Name = "example.test" } : null;
                var account = index == 0 ? new MailAccount { Domain = domain!, LocalPart = "alice", PasswordHash = "unused" } : null;
                var mailbox = index == 0 ? new Mailbox { Account = account!, Name = "INBOX" } : null;
                var message = new StoredMessage
                {
                    ContentKey = descriptor.Key, EnvelopeFrom = "actual@example.test",
                    InternetMessageId = index == 0 ? "complaint@example.test" : "<complaint@example.test>",
                    InternetMessageIdHash = index == 0 ? MessageIdLookup.Hash("complaint@example.test") : null,
                    SourceType = index == 0 ? "smtp" : null, Size = descriptor.Size
                };
                db.Messages.Add(message);
                if (mailbox is not null)
                {
                    db.MailboxMessages.Add(new MailboxMessage { Mailbox = mailbox, Message = message, Uid = 1, DeletedAt = DateTimeOffset.UtcNow });
                    db.MailboxMessages.Add(new MailboxMessage { Mailbox = new Mailbox { Account = account!, Name = "Archive" }, Message = message, Uid = 1 });
                    db.MessageRecipients.Add(new StoredMessageRecipient { Message = message, Address = "alice@example.test" });
                    for (var recipientIndex = 0; recipientIndex < 60; recipientIndex++)
                        db.MessageRecipients.Add(new StoredMessageRecipient { Message = message,
                            Address = $"recipient-{recipientIndex:000}@example.test" });
                    var job = new DeliveryJob { Message = message, Sender = "actual@example.test",
                        Recipient = "forward@remote.test", Status = DeliveryStatus.Delivered };
                    db.DeliveryJobs.Add(job);
                    for (var attempt = 1; attempt <= 60; attempt++)
                        db.DeliveryAttempts.Add(new DeliveryAttempt { DeliveryJob = job, AttemptNumber = attempt });
                    db.QuarantineRecords.Add(new QuarantineRecord { Domain = domain!, Message = message,
                        Sender = "actual@example.test", RecipientsJson = "[\"alice@example.test\"]" });
                }
                await db.SaveChangesAsync();
                ids.Add(message.Id);
                if (account is not null)
                {
                    domainId = domain!.Id;
                    account.DeletedAt = DateTimeOffset.UtcNow;
                    await db.SaveChangesAsync();
                }
            }
            var result = await mail.SearchAsync(new("Message-ID: <complaint@example.test>", null, null,
                null, null, null, null, null), CancellationToken.None);
            Assert.Equal(2, result.TotalCount);
            Assert.Contains(result.Items, x => x.RecycledCopies == 1);
            Assert.Single((await mail.SearchAsync(new(null, null, "alice@example.test", null,
                null, null, null, true), CancellationToken.None)).Items);
            Assert.Single((await mail.SearchAsync(new(null, null, "forward@remote.test", null,
                null, null, DeliveryStatus.Delivered, false), CancellationToken.None)).Items);
            var filters = new OperationsMailQuery("Message-ID: <complaint@example.test>", null, null,
                null, null, null, null, null);
            var deliverySearch = await mail.SearchDeliveriesAsync(filters, null, null, null, CancellationToken.None);
            Assert.Equal(2, deliverySearch.TotalCount);
            var sent = Assert.Single(deliverySearch.Items, row => row.JobId.HasValue);
            Assert.Equal(ids[0], sent.MessageId);
            Assert.Equal("forward@remote.test", sent.Recipient);
            Assert.Equal(ids[1], Assert.Single(deliverySearch.Items, row => !row.JobId.HasValue).MessageId);
            var filteredDelivery = await mail.SearchDeliveriesAsync(
                filters with { MessageId = null, Recipient = "forward@remote.test", DeliveryStatus = DeliveryStatus.Delivered },
                ids[0], sent.JobId, null, CancellationToken.None);
            Assert.Equal(sent, Assert.Single(filteredDelivery.Items));
            var detail = await mail.GetAsync(ids[0], CancellationToken.None);
            Assert.Contains("alice@example.test", detail!.OriginalRecipients);
            Assert.Equal(61, detail.OriginalRecipientCount);
            Assert.Equal(50, detail.OriginalRecipients.Count);
            Assert.Equal(11, (await mail.GetRecipientsAsync(ids[0], "original", 2, 50, CancellationToken.None))!.Items.Count);
            Assert.Equal(2, detail.MailboxCopies.Count);
            Assert.All(detail.MailboxCopies, copy => Assert.Equal("alice@example.test", copy.AccountAddress));
            Assert.Contains("alice@example.test", detail.QuarantineRecipients);
            var deliveryPage = await mail.GetDeliveriesAsync(ids[0], 1, 50, CancellationToken.None);
            Assert.Single(deliveryPage!.Items);
            var attemptPage = await mail.GetAttemptsAsync(ids[0], deliveryPage.Items[0].Id, 2, 50, CancellationToken.None);
            Assert.Equal(60, attemptPage!.TotalCount);
            Assert.Equal(10, attemptPage.Items.Count);
            var preview = await mail.GetContentAsync(ids[0], "operator", "operations.mail.preview", CancellationToken.None);
            Assert.Equal("report 0", preview!.Subject);
            Assert.Contains("body 0", preview.Text);
            await using (var db = await factory.CreateDbContextAsync())
                Assert.Single(await db.AuditRecords.Where(x => x.Action == "operations.mail.preview").ToListAsync());
            await using var downloaded = await mail.OpenAuditedAsync(ids[0], "operator", "operations.mail.download", CancellationToken.None);
            Assert.NotNull(downloaded);
            await using var check = await factory.CreateDbContextAsync();
            Assert.Equal(2, await check.AuditRecords.CountAsync());

            var savedInput = new MailRuleInput("Saved", MailRuleDirection.Incoming, MailRuleMatchMode.All, "Archive", true,
                [new(MailRuleField.Subject, MailRuleOperator.EqualsAny, ["report *"])]);
            var rule = await rules.CreateAsync(domainId, savedInput, "operator", CancellationToken.None);
            var draft = savedInput with
            {
                IsEnabled = false,
                Conditions =
                [
                    new(MailRuleField.Subject, MailRuleOperator.EqualsAny, ["report 0"]),
                    new(MailRuleField.Recipient, MailRuleOperator.EqualsAny, ["recipient-059@example.test"])
                ]
            };
            var trial = Assert.IsType<MailRulePreview>(await mail.PreviewRuleAsync(ids[0], domainId, rule.Id,
                draft, "operator", rules, CancellationToken.None));
            Assert.Equal("Archive", Assert.Single(trial.Current!.Actions).Values[0]);
            Assert.True(trial.Draft.Matched);
            Assert.All(trial.Draft.Conditions, condition => Assert.True(condition.Matched));
            Assert.Empty(trial.Draft.Actions);
            Assert.True((await rules.GetRulesAsync(domainId, MailRuleDirection.Incoming, CancellationToken.None)).Single().IsEnabled);
            Assert.Equal(2, await check.MailboxMessages.IgnoreQueryFilters().CountAsync());
            Assert.Equal(1, await check.DeliveryJobs.CountAsync());
            Assert.Single(await check.AuditRecords.Where(x => x.Action == "operations.mail.rule-preview").ToListAsync());

            var retryAt = new DateTimeOffset(2026, 11, 26, 12, 30, 0, TimeSpan.Zero);
            var retry = new DeliveryJob
            {
                MessageId = ids[0], Sender = "actual@example.test", Recipient = "RETRY@remote.test",
                Status = DeliveryStatus.Deferred, Attempts = 1, NextAttemptAt = retryAt, OriginRuleId = rule.Id
            };
            var failed = new DeliveryJob
            {
                MessageId = ids[0], Sender = "actual@example.test", Recipient = "failed@remote.test",
                Status = DeliveryStatus.Failed, Attempts = 2
            };
            check.DeliveryJobs.AddRange(retry, failed);
            check.MessageRecipients.Add(new StoredMessageRecipient { MessageId = ids[1], Address = "other@example.test" });
            check.BounceNotifications.Add(new BounceNotification
            {
                JobId = failed.Id, DeliveryAttempt = 2, Sender = failed.Sender, Recipient = failed.Recipient,
                Reason = "Mail rejected", Kind = DeliveryNotificationKind.PermanentFailure
            });
            check.DeliveryAttempts.Add(new DeliveryAttempt
            {
                DeliveryJobId = retry.Id, AttemptNumber = 1, SmtpStatusCode = "451",
                Response = "Try again later. token=hidden-value"
            });
            await check.SaveChangesAsync();

            var differentRecipientStatus = await mail.SearchDeliveriesAsync(
                filters with { Recipient = "forward@remote.test", DeliveryStatus = DeliveryStatus.Failed },
                null, null, null, CancellationToken.None);
            Assert.Empty(differentRecipientStatus.Items);
            var originalOnly = filters with { Recipient = "recipient-059@example.test" };
            var originalRow = Assert.Single((await mail.SearchDeliveriesAsync(originalOnly, null, null, null, default)).Items);
            Assert.Null(originalRow.JobId);
            Assert.Equal(originalOnly.Recipient, originalRow.Recipient);
            Assert.Empty((await mail.SearchDeliveriesAsync(originalOnly with { DeliveryStatus = DeliveryStatus.Delivered },
                null, null, null, default)).Items);
            var matchedLocal = await mail.SearchDeliveriesAsync(
                filters with { Recipient = "other@example.test" }, null, null, null, CancellationToken.None);
            Assert.Equal("other@example.test", Assert.Single(matchedLocal.Items).Recipient);
            var headers = await mail.GetHeadersAsync(ids[0], "operator", CancellationToken.None);
            Assert.Contains("Subject: report 0", headers);
            Assert.DoesNotContain("body 0", headers);
            Assert.Single(await check.AuditRecords.Where(x => x.Action == "operations.mail.headers").ToListAsync());

            var recipients = await mail.GetRecipientTrackingAsync(ids[0], 1, 3, CancellationToken.None);
            Assert.Equal(64, recipients!.TotalCount);
            Assert.Equal(new[] { "alice@example.test", "failed@remote.test", "forward@remote.test" },
                recipients.Items.Select(x => x.Address));
            var alice = recipients.Items[0];
            Assert.True(alice.OriginalRecipient);
            Assert.Equal(QuarantineStatus.PendingReview, Assert.Single(alice.Quarantine));
            Assert.Equal(2, alice.MailboxCopies.Count);
            Assert.Contains(alice.MailboxCopies, copy => copy.DeletedAt is not null);
            var failure = Assert.Single(recipients.Items[1].Deliveries);
            Assert.Equal(DeliveryStatus.Failed, failure.Status);
            Assert.True(failure.BouncePending);
            Assert.Null(failure.NextAttemptAt);
            var accepted = Assert.Single(recipients.Items[2].Deliveries);
            Assert.Equal(DeliveryStatus.Delivered, accepted.Status);
            Assert.Equal(60, accepted.LatestAttempt!.AttemptNumber);

            var lastPage = await mail.GetRecipientTrackingAsync(ids[0], 22, 3, CancellationToken.None);
            var deferred = Assert.Single(Assert.Single(lastPage!.Items).Deliveries);
            Assert.Equal(DeliveryStatus.Deferred, deferred.Status);
            Assert.Equal(rule.Id, deferred.OriginRuleId);
            Assert.Equal(retryAt, deferred.NextAttemptAt);
            Assert.Equal("451", deferred.LatestAttempt!.SmtpStatusCode);
            Assert.DoesNotContain("hidden-value", deferred.LatestAttempt.Response);
            var withoutQuarantine = await mail.GetRecipientTrackingAsync(ids[1], 1, 1, CancellationToken.None);
            Assert.Equal(1, withoutQuarantine!.TotalCount);
            Assert.Equal("other@example.test", Assert.Single(withoutQuarantine.Items).Address);
            Assert.Null(await mail.GetRecipientTrackingAsync(0, 1, 25, CancellationToken.None));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
