using System.Net;
using System.Net.Sockets;
using MailKit.Net.Smtp;
using MailKit.Security;
using MailServer.Smtp;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MimeKit;
using Xunit;

namespace MailServer.Tests;

public sealed class DevelopmentInboxTests
{
    [Fact]
    public async Task SmtpCaptureWakesOnlyTheAddressedInboxAndReturnsBodyAndAttachmentNames()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var store = new DevelopmentInboxStore(TimeProvider.System);
        var first = Assert.IsType<DevelopmentInboxRun>(store.Create(TimeSpan.FromMinutes(1)));
        var second = Assert.IsType<DevelopmentInboxRun>(store.Create(TimeSpan.FromMinutes(1)));
        using var reserve = new TcpListener(IPAddress.Loopback, 0);
        reserve.Start();
        var port = ((IPEndPoint)reserve.LocalEndpoint).Port;
        reserve.Stop();
        using var server = new DevelopmentInboxSmtpService(store,
            Options.Create(new DevelopmentInboxOptions { SmtpPort = port }), NullLogger<DevelopmentInboxSmtpService>.Instance);
        await server.StartAsync(timeout.Token);
        try
        {
            using var client = new SmtpClient();
            while (!client.IsConnected)
            {
                try { await client.ConnectAsync("127.0.0.1", port, SecureSocketOptions.None, timeout.Token); }
                catch (SocketException) { await Task.Delay(20, timeout.Token); }
            }
            using var message = new MimeMessage { Subject = "Verification" };
            message.From.Add(MailboxAddress.Parse("app@example.test"));
            var body = new BodyBuilder { TextBody = "Code 123456", HtmlBody = "<p>Code 123456</p>" };
            body.Attachments.Add("sample.txt", [1, 2, 3]);
            message.Body = body.ToMessageBody();
            var sender = message.From.Mailboxes.Single();

            var rejection = await Assert.ThrowsAsync<SmtpCommandException>(() => client.SendAsync(message, sender,
                [MailboxAddress.Parse("unassigned@inbox.test")], timeout.Token));
            Assert.Equal(SmtpStatusCode.MailboxUnavailable, rejection.StatusCode);

            var pending = store.ReadAsync(first.Id, first.Key, 0, TimeSpan.FromSeconds(5), timeout.Token);
            Assert.False(pending.IsCompleted);
            await client.SendAsync(message, sender, [MailboxAddress.Parse(first.Address)], timeout.Token);
            var delivery = await pending;
            Assert.Equal(DevelopmentInboxReadStatus.Found, delivery.Status);
            var captured = Assert.IsType<DevelopmentInboxMessage>(delivery.Message);
            Assert.Equal(1, captured.Sequence);
            Assert.Equal("Verification", captured.Subject);
            Assert.Contains("123456", captured.Text);
            Assert.Contains("123456", captured.Html);
            Assert.Equal(["sample.txt"], captured.AttachmentNames);
            Assert.Equal(DevelopmentInboxReadStatus.Missing,
                (await store.ReadAsync(first.Id, second.Key, 0, TimeSpan.Zero, timeout.Token)).Status);
            Assert.Equal(DevelopmentInboxReadStatus.Empty,
                (await store.ReadAsync(second.Id, second.Key, 0, TimeSpan.Zero, timeout.Token)).Status);
            Assert.Equal(DevelopmentInboxReadStatus.Empty,
                (await store.ReadAsync(first.Id, first.Key, 1, TimeSpan.Zero, timeout.Token)).Status);
            await client.DisconnectAsync(true, timeout.Token);
        }
        finally { await server.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task ExpirationRemovesTheAddressAndCapturedMail()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var clock = new ManualClock();
        var store = new DevelopmentInboxStore(clock);
        var run = Assert.IsType<DevelopmentInboxRun>(store.Create(TimeSpan.FromMinutes(1)));
        Assert.Equal(run.Id, store.ResolveRecipient(run.Address));
        Assert.True(store.TryAppend(run.Id, new(0, "", "sample", "text", null, [], false, default)));

        clock.Now = run.ExpiresAt;
        store.SweepExpired();
        Assert.Null(store.ResolveRecipient(run.Address));
        Assert.False(store.TryAppend(run.Id, new(0, "", "sample", "text", null, [], false, default)));
        Assert.Equal(DevelopmentInboxReadStatus.Missing,
            (await store.ReadAsync(run.Id, run.Key, 0, TimeSpan.Zero, timeout.Token)).Status);
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
