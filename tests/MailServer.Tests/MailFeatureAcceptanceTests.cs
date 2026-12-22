using MailServer.Imap;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Org.BouncyCastle.Bcpg;
using Org.BouncyCastle.Bcpg.OpenPgp;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using DnsClient;
using MailServer.Domain;
using MailServer.Infrastructure;
using MailServer.Smtp;
using MailServer.Webmail.V1;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;
using DkimSigner = MimeKit.Cryptography.DkimSigner;
using Xunit;

namespace MailServer.Tests;

public sealed partial class QuotaFailureTests
{
    [Fact]
    public async Task P01_P04_DrainBeforeNextCommandAndPreserveOctets()
    {
        var wire = "Subject: long\r\n\r\nQUIT\r\nMAIL FROM:<fake@example.org>\r\n.\r\nNOOP\r\n";
        await using var c = new SmtpConnection(new MemoryStream(Encoding.ASCII.GetBytes(wire)), TimeSpan.FromSeconds(1), 8);
        await Assert.ThrowsAsync<InvalidDataException>(() => c.ReadDataAsync(default));
        Assert.True(await c.DiscardDataAsync(default));
        Assert.Equal("NOOP", await c.ReadLineAsync(default));

        var trace = SmtpServerService.TraceHeaders(new() { Sender = "", HeloName = "mx.example", Extended = true, HasLocalRecipient = true },
            "192.0.2.3:25", "local.example", true);
        var input = "Return-Path: <untrusted@example>\r\n folded\r\nReceived: old\r\nAuthentication-Results: fake\r\n\r\n.abc\r\né\r\n.\r\n";
        await using var raw = new SmtpConnection(new MemoryStream(Encoding.UTF8.GetBytes(input)), TimeSpan.FromSeconds(1), 512);
        await using var data = await raw.ReadDataAsync(default, trace);
        Assert.Equal(trace + "Received: old\r\n\r\nabc\r\né\r\n", await new StreamReader(data).ReadToEndAsync());
        Assert.StartsWith("Return-Path: <>\r\nReceived: from mx.example ([192.0.2.3])", trace);
    }

    [Fact]
    public async Task P02_P03_R01_AddressCaseAndSubmissionParameters()
    {
        await using var env = await Environment.CreateAsync();
        await using var session = await SmtpSession.ConnectAsync(env, true);
        Assert.StartsWith("214", await session.CommandAsync("HELP"));
        Assert.StartsWith("250", await session.CommandAsync("HELO client.test"));
        Assert.StartsWith("555", await session.CommandAsync("MAIL FROM:<sender@origin.test> SIZE=10"));
        Assert.StartsWith("250", await session.CommandAsync("EHLO client.test"));
        Assert.StartsWith("501", await session.CommandAsync("MAIL FROM:<sender@origin.test> AUTH=bad+"));
        Assert.StartsWith("250", await session.CommandAsync("MAIL FROM:<sender@origin.test> AUTH=<> RET=HDRS ENVID=mail42"));
        Assert.StartsWith("501", await session.CommandAsync("RCPT TO:<User@remote.test> NOTIFY=NEVER,SUCCESS"));
        Assert.StartsWith("250", await session.CommandAsync("RCPT TO:<User@remote.test> NOTIFY=NEVER"));
        Assert.StartsWith("250", await session.CommandAsync("RCPT TO:<user@REMOTE.test> NOTIFY=FAILURE"));
        Assert.StartsWith("250", await session.CommandAsync("RCPT TO:<alice@example.test> NOTIFY=SUCCESS ORCPT=rfc822;old@example.test"));
        Assert.StartsWith("354", await session.CommandAsync("DATA"));
        Assert.StartsWith("250", await session.CompleteDataAsync());
        await using var db = await env.Factory.CreateDbContextAsync();
        var jobs = await db.DeliveryJobs.ToListAsync();
        Assert.Equal(2, jobs.Count);
        Assert.False(DsnRequest.Read(jobs.Single(j => j.Recipient == "User@remote.test").DsnOptions).Wants("FAILURE"));
        Assert.True(DsnRequest.Read(jobs.Single(j => j.Recipient == "user@remote.test").DsnOptions).Wants("FAILURE"));
        var success = await db.BounceNotifications.SingleAsync();
        Assert.Equal(DeliveryNotificationKind.Delivered, success.Kind);
        var options = DsnRequest.Read(success.DsnOptions);
        Assert.Equal("mail42", options.EnvelopeId);
        Assert.Equal("rfc822;old@example.test", options.Original);
        using var report = options.Report(new TextPart("plain") { Text = "ok" }, "local.test", success.Recipient, success.Kind);
        Assert.Equal("delivered", Assert.IsType<MessageDeliveryStatus>(report[1]).StatusGroups[1]["Action"]);
    }

    [Fact]
    public void P05_P06_DnsAndRetryBoundaries()
    {
        Assert.Null(DirectMxTransport.ClassifyMxResponse(DnsResponseCode.NoError));
        Assert.True(DirectMxTransport.ClassifyMxResponse(DnsResponseCode.NotExistentDomain)!.PermanentFailure);
        Assert.False(DirectMxTransport.ClassifyMxResponse(DnsResponseCode.ServerFailure)!.PermanentFailure);
        var job = new DeliveryJob { Sender = "", Recipient = "a@example.test", Attempts = 45 };
        var options = new DeliveryOptions { RetryLifetimeHours = 120 };
        Assert.False(DeliveryQueue.IsExhausted(job, options, job.CreatedAt.AddDays(5).AddSeconds(-1)));
        Assert.True(DeliveryQueue.IsExhausted(job, options, job.CreatedAt.AddDays(5)));
    }

    [Fact]
    public async Task P07_R04_VerifiedSignerAndSenderAlignment()
    {
        using var rsa = RSA.Create(2048);
        using var key = new MemoryStream(Encoding.ASCII.GetBytes(rsa.ExportRSAPrivateKeyPem()));
        var signer = new DkimSigner(key, "example.test", "mail");
        using var mail = new MimeMessage
        {
            From = { MailboxAddress.Parse("user@example.test") }, To = { MailboxAddress.Parse("bob@test.invalid") },
            Subject = "notice", Body = new TextPart("plain") { Text = "original" }
        };
        mail.Headers.Add("List-Unsubscribe", "<https://list.example.test/leave?id=1>");
        mail.Headers.Add("List-Unsubscribe-Post", "List-Unsubscribe=One-Click");
        mail.Headers.Add("Authentication-Results", "local; spf=pass");
        mail.Prepare(EncodingConstraint.SevenBit);
        signer.Sign(mail, new[] { "From", "Subject", "List-Unsubscribe", "List-Unsubscribe-Post" });
        var service = new InboundAuthentication((name, _, _) => Task.FromResult<string[]>(name switch
        {
            "example.test" => ["v=spf1 ip4:192.0.2.0/24 -all"],
            "mail._domainkey.example.test" => ["v=DKIM1; k=rsa; p=" + Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo())],
            "_dmarc.example.test" => ["v=DMARC1; p=reject"],
            _ => []
        }));
        var origin = IPAddress.Parse("192.0.2.8");
        Assert.Equal(new AuthResult("pass", "pass", "pass"), await service.EvaluateAsync(mail, origin, "from@example.test", "", default));
        Assert.True((await service.VerifyAsync(mail, default)).SignedList);
        Assert.Equal("list.example.test", MessageActions.UnsubscribeUri(mail)!.Host);
        await using var env = await Environment.CreateAsync();
        await using var db = await env.Factory.CreateDbContextAsync();
        var id = await db.Accounts.Where(a => a.LocalPart == "bob").Select(a => a.Id).SingleAsync();
        var actions = new MessageActions(env.Factory, env.Inbound, service);
        using var http = new UnsubscribeStub();
        Assert.False(await actions.UnsubscribeAsync(id, mail, false, default, http));
        Assert.True(await actions.UnsubscribeAsync(id, mail, true, default, http));
        Assert.False(await actions.UnsubscribeAsync(id, mail, true, default, http));
        Assert.Equal(1, http.Count);
        mail.Body = new TextPart("plain") { Text = "altered" };
        Assert.Equal(new AuthResult("fail", "fail", "fail"), await service.EvaluateAsync(mail, IPAddress.Loopback, "from@example.test", "", default));
        Assert.False((await service.VerifyAsync(mail, default)).SignedList);
        Assert.False(await actions.UnsubscribeAsync(id + 1, mail, true, default, http));
        Assert.Equal(1, http.Count);
        var unavailable = new InboundAuthentication((_, _, _) => throw new IOException());
        Assert.Equal("temperror", await unavailable.CheckSpfAsync(origin, "example.test", default));
    }

    private sealed class UnsubscribeStub : HttpMessageHandler
    {
        public int Count { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("application/x-www-form-urlencoded", request.Content!.Headers.ContentType!.MediaType);
            Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("Cookie"));
            Assert.Equal("https://list.example.test/leave?id=1", request.RequestUri!.ToString());
            Assert.Equal("List-Unsubscribe=One-Click", await request.Content!.ReadAsStringAsync(token));
            Count++;
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task P02_ReservedRecipientAndRelayBoundary()
    {
        await using var env = await Environment.CreateAsync();
        await using var session = await SmtpSession.ConnectAsync(env, false, postmaster: "alice@example.test");
        Assert.StartsWith("250", await session.CommandAsync("MAIL FROM:<>"));
        Assert.StartsWith("550", await session.CommandAsync("RCPT TO:<postmaster@outside.test>"));
        Assert.StartsWith("250", await session.CommandAsync("RCPT TO:<PoStMaStEr>"));
        Assert.StartsWith("354", await session.CommandAsync("DATA"));
        Assert.StartsWith("250", await session.CompleteDataAsync());
        await using var db = await env.Factory.CreateDbContextAsync();
        Assert.Equal("alice", await db.MailboxMessages.Select(m => m.Mailbox.Account.LocalPart).SingleAsync());
    }

    [Fact]
    public void C01_V01_WebmailContractAndCalendarAttachments()
    {
        var svc = WebmailReflection.Descriptor.Services.Single();
        foreach (var name in new[] { "GetMeeting", "SaveMeeting", "CancelMeeting", "ReplyMeeting", "SendReadReceipt",
            "Unsubscribe", "GetMailPreferences", "SaveMailPreferences" })
            Assert.Contains(svc.Methods, m => m.Name == name);
        var text = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nMETHOD:REQUEST\r\nBEGIN:VEVENT\r\nUID:meet@example.test\r\n" +
            "DTSTAMP:20261001T000000Z\r\nDTSTART;TZID=America/New_York:20260701T100000\r\nDTEND;TZID=America/New_York:20260701T110000\r\n" +
            "SUMMARY:中文\r\n 会议\r\nORGANIZER:mailto:alice@example.test\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";
        using var message = new MimeMessage { Body = new Multipart("mixed")
        {
            new TextPart("calendar") { Text = text },
            new TextPart("vcard") { Text = "BEGIN:VCARD\r\nVERSION:4.0\r\nFN:李\r\n 明\r\nTEL:123\r\nTEL:456\r\nEMAIL:a@example.test\r\nEND:VCARD\r\n" }
        }};
        var (invite, cards) = MeetingContent.Read(message);
        Assert.Equal("中文会议", invite!.Title);
        Assert.Equal("2026-07-01T14:00:00Z", invite.Start);
        Assert.Equal("REQUEST", invite.Method);
        Assert.Equal("alice@example.test", invite.Organizer);
        var day = MeetingContent.Parse(text.Replace("DTSTART;TZID=America/New_York:20260701T100000", "DTSTART;VALUE=DATE:20260701")
            .Replace("DTEND;TZID=America/New_York:20260701T110000", "DTEND;VALUE=DATE:20260702"));
        Assert.True(day!.AllDay);
        Assert.Equal("2026-07-02", day.End);
        Assert.Null(MeetingContent.Parse(text, "CANCEL"));
        Assert.Null(MeetingContent.Parse("broken"));
        var card = Assert.Single(cards);
        Assert.Equal("李明", card.Name);
        Assert.Equal(2, card.Phones.Length);
    }

    [Fact]
    public async Task C02_C03_C04_C05_C06_C07_MeetingLifecycle()
    {
        await using var env = await Environment.CreateAsync();
        await using var db = await env.Factory.CreateDbContextAsync();
        var domain = await db.Domains.SingleAsync(d => d.Name == "example.test");
        var third = new MailAccount { Domain = domain, LocalPart = "carol", QuotaBytes = 100000, PasswordHash = "unused" };
        db.Mailboxes.Add(new Mailbox { Account = third, Name = "INBOX" });
        await db.SaveChangesAsync();
        var ids = await db.Accounts.ToDictionaryAsync(a => a.LocalPart, a => a.Id);
        var service = env.Services.GetRequiredService<MeetingService>();
        var guests = new[] { "alice@example.test", "bob@example.test", "carol@example.test" };
        Task<MeetingState> Save(string requestId, string uid, int sequence, string start) =>
            service.SaveAsync(ids["sender"], requestId, uid, sequence, "计划会", "Room 1", "agenda",
                start, "2026-12-21T11:00:00Z", guests, "FREQ=WEEKLY;COUNT=3", default);
        var key = Guid.NewGuid().ToString();
        var initial = (await Save(key, "", 0, "2026-12-21T09:00:00Z")).Event;
        await Save(key, "", 0, initial.Start);
        Assert.Equal(3, await db.MailboxMessages.CountAsync());
        var store = env.Services.GetRequiredService<IMessageContentStore>();
        await using var stream = await store.OpenReadAsync((await db.Messages.SingleAsync()).ContentKey, default);
        using var raw = await MimeMessage.LoadAsync(stream);
        var request = MeetingContent.Read(raw).Meeting!;
        Assert.Equal(initial.Uid, request.Uid);
        Assert.Equal(3, request.Guests.Count);
        Assert.Equal(initial.Organizer, request.Organizer);
        Assert.Contains("计划会", raw.TextBody);
        var statuses = new[] { "ACCEPTED", "TENTATIVE", "DECLINED" };
        for (var n = 0; n < 3; n++)
        {
            var guest = ids[guests[n].Split('@')[0]];
            await service.ReplyAsync(guest, initial.Organizer, initial.Uid, 0, statuses[n], "", default);
            await service.ReplyAsync(guest, initial.Organizer, initial.Uid, 0, statuses[n], "", default);
        }
        Assert.Equal(4, await db.Messages.CountAsync());
        var state = await service.GetAsync(ids["sender"], initial.Organizer, initial.Uid, default);
        for (var n = 0; n < 3; n++) Assert.Equal(statuses[n], state.Event.Guests[guests[n]]);
        using var response = MeetingContent.Compose(initial with
        {
            Method = "REPLY", Guests = new() { ["alice@example.test"] = "DECLINED" }
        }, "alice@example.test", [initial.Organizer]);
        var part = (TextPart)((Multipart)response.Body!)[1];
        part.Text = System.Text.RegularExpressions.Regex.Replace(part.Text, @"DTSTAMP:\d+T\d+Z", "DTSTAMP:20301221T120000Z");
        using var responseStream = new MemoryStream();
        await response.WriteToAsync(responseStream);
        responseStream.Position = 0;
        var replyEnvelope = new InboundEnvelope("alice@example.test", [initial.Organizer], "alice@example.test",
            "local", "client.test", ids["alice"]);
        await env.Inbound.AcceptAsync(replyEnvelope with { AuthenticatedAccountId = ids["bob"] }, responseStream, default);
        Assert.Equal("ACCEPTED", (await service.GetAsync(ids["sender"], initial.Organizer, initial.Uid, default)).Event.Guests[guests[0]]);
        responseStream.Position = 0;
        await env.Inbound.AcceptAsync(replyEnvelope, responseStream, default);
        Assert.Equal("DECLINED", (await service.GetAsync(ids["sender"], initial.Organizer, initial.Uid, default)).Event.Guests[guests[0]]);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.CancelAsync(ids["alice"], initial.Uid, 0, "", default));
        var changed = await Save(Guid.NewGuid().ToString(), initial.Uid, 0, "2026-12-21T10:00:00Z");
        Assert.Equal(1, changed.Event.Sequence);
        foreach (var method in new[] { "REQUEST", "CANCEL" })
        {
            var sample = initial with { Method = method, Sequence = method == "CANCEL" ? 99 : 0 };
            using var replay = MeetingContent.Compose(sample, initial.Organizer, guests);
            await using var bytes = new MemoryStream();
            await replay.WriteToAsync(bytes);
            bytes.Position = 0;
            await env.Inbound.AcceptAsync(new InboundEnvelope(initial.Organizer, guests, "client.test", "local",
                "client.test", method == "CANCEL" ? ids["bob"] : ids["sender"]), bytes, default);
            var current = (await service.GetAsync(ids["sender"], initial.Organizer, initial.Uid, default)).Event;
            Assert.False(current.Cancelled);
            Assert.Equal(changed.Event.Start, current.Start);
            Assert.Equal(1, current.Sequence);
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => Save(Guid.NewGuid().ToString(), initial.Uid, 0, initial.Start));
        var single = await service.CancelAsync(ids["sender"], initial.Uid, 1, "2026-12-28T10:00:00Z", default);
        Assert.Single(single.Exclusions);
        Assert.False(single.Event.Cancelled);
        var cancelled = await service.CancelAsync(ids["sender"], initial.Uid, 2, "", default);
        Assert.True(cancelled.Event.Cancelled);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Save(Guid.NewGuid().ToString(), initial.Uid, 3, initial.Start));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ReplyAsync(ids["bob"], initial.Organizer,
            initial.Uid, 3, "ACCEPTED", "", default));
    }

    [Fact]
    public async Task R02_AutoReplySwitchKeepsTextAndRespectsDeliveryWindow()
    {
        await using var env = await Environment.CreateAsync();
        await using var db = await env.Factory.CreateDbContextAsync();
        var id = await db.Accounts.Where(a => a.LocalPart == "alice").Select(a => a.Id).SingleAsync();
        var pref = new MailPreferences([], "away", null, null, Disabled: true, Always: true);
        await pref.SaveAsync(db, id, default);
        using (var mail = Content()) await env.Inbound.AcceptAsync(Envelope(), mail, default);
        Assert.Equal("away", (await MailPreferences.ReadAsync(db, id, default)).AwayText);
        Assert.Empty(await db.BounceNotifications.Where(x => x.Kind == DeliveryNotificationKind.Vacation).ToListAsync());
        await (pref with { Disabled = false }).SaveAsync(db, id, default);
        using (var mail = Content()) await env.Inbound.AcceptAsync(Envelope(), mail, default);
        Assert.Single(await db.BounceNotifications.Where(x => x.Kind == DeliveryNotificationKind.Vacation).ToListAsync());
    }

    [Fact]
    public async Task R03_VacationBoundariesAndLoopSuppression()
    {
        await using var env = await Environment.CreateAsync();
        await using var db = await env.Factory.CreateDbContextAsync();
        var alice = await db.Accounts.Include(a => a.Domain).SingleAsync(a => a.LocalPart == "alice");
        var now = DateTimeOffset.UtcNow;
        var preferences = new MailPreferences([], "away", now, now.AddDays(10));
        using var mail = MimeMessage.Load(Content());
        Task Queue(DateTimeOffset time, string sender = "sender@origin.test") =>
            preferences.QueueVacationAsync(db, alice, Envelope() with { Sender = sender }, mail, time, default);
        await Queue(now.AddTicks(-1));
        await Queue(now.AddDays(10));
        await Queue(now, "");
        await Queue(now, "alice@example.test");
        foreach (var header in new[] { "List-Id", "Auto-Submitted", "Precedence" })
        {
            mail.Headers.Add(header, "auto-replied");
            await Queue(now);
            mail.Headers.Remove(header);
        }
        Assert.Empty(db.BounceNotifications.Local);
        await Queue(now);
        await Queue(now.AddDays(7).AddTicks(-1));
        Assert.Single(db.BounceNotifications.Local);
        await Queue(now.AddDays(7));
        Assert.Equal(2, db.BounceNotifications.Local.Count);
    }

    [Fact]
    public void R05_ImportFormRulesAndKeepCustomTextInert()
    {
        var script = """
            require "fileinto";
            # Webmail rules v1
            # name: 客户
            if header :contains "Subject" "first" { fileinto "Archive"; stop; }
            # or
            if header :contains "Subject" "second" { fileinto "Archive"; stop; }
            # name: disabled
            # if header :is "Subject" "third" { fileinto "Trash"; stop; }
            # End Webmail rules
            fileinto "Trash";
            """;
        var settings = MailPreferences.Decode(System.Text.Json.JsonSerializer.Serialize(new { Script = script, AwayText = "away" }));
        Assert.Equal(script, settings.LegacyBackup);
        Assert.Equal("away", settings.AwayText);
        Assert.Equal(2, settings.Rules.Length);
        Assert.Equal("客户", settings.Rules[0].Name);
        using var mail = new MimeMessage { Subject = "The SECOND value" };
        Assert.Equal("Archive", settings.Destination(mail));
        mail.Subject = "third";
        Assert.Null(settings.Destination(mail));
        var first = settings.Rules[1] with { Enabled = true };
        var active = settings with { Rules = [first, first with { Folder = "Archive" }] };
        Assert.Equal("Trash", active.Destination(mail));
    }

    [Fact]
    public async Task R02_R03_R05_UserConsentRulesAndSuppression()
    {
        await using var env = await Environment.CreateAsync();
        await using var db = await env.Factory.CreateDbContextAsync();
        var account = await db.Accounts.SingleAsync(a => a.LocalPart == "alice");
        db.Mailboxes.Add(new Mailbox { Account = account, Name = "Archive" });
        var now = DateTimeOffset.UtcNow;
        var pref = new MailPreferences([new("归档", "Subject", "contains", ["quota"], "Archive", true)],
            "away", now.AddDays(-1), now.AddDays(1));
        await pref.SaveAsync(db, account.Id, default);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => (pref with { Rules = [] }).SaveAsync(db, account.Id, default, 0));
        await Assert.ThrowsAsync<FormatException>(() => (pref with { Rules = [pref.Rules[0] with { Op = "invalid" }] }).SaveAsync(db, account.Id, default));
        for (var n = 0; n < 2; n++)
        {
            using var raw = Content();
            await env.Inbound.AcceptAsync(Envelope(), raw, default);
        }
        Assert.Equal(2, await db.MailboxMessages.CountAsync(x => x.Mailbox.Name == "Archive"));
        var bob = await db.Accounts.SingleAsync(a => a.LocalPart == "bob");
        Assert.Empty((await MailPreferences.ReadAsync(db, bob.Id, default)).Rules);
        using (var copy = Content()) await env.Inbound.AcceptAsync(Envelope(["bob@example.test"]), copy, default);
        Assert.Single(await db.MailboxMessages.Where(x => x.Mailbox.AccountId == bob.Id && x.Mailbox.Name == "INBOX").ToListAsync());
        Assert.Single(await db.BounceNotifications.Where(x => x.Kind == DeliveryNotificationKind.Vacation).ToListAsync());
        using var message = MimeMessage.Load(Content());
        var actions = env.Services.GetRequiredService<MessageActions>();
        Task<bool> Respond(bool confirm) => actions.ReceiptAsync(account.Id, "alice@example.test", "sender@origin.test", message, confirm, default);
        Assert.False(await Respond(true));
        message.Headers.Add("Disposition-Notification-To", "sender@origin.test");
        Assert.True(await Respond(true));
        Assert.False(await Respond(true));
        var originalId = message.MessageId;
        message.MessageId = "other@origin.test";
        Assert.False(await Respond(false));
        Assert.False(await Respond(true));
        var mdn = await db.Messages.SingleAsync(x => x.SourceType == "mdn");
        await using var stream = await env.Services.GetRequiredService<IMessageContentStore>().OpenReadAsync(mdn.ContentKey, default);
        using var receipt = await MimeMessage.LoadAsync(stream);
        var status = Assert.IsType<MessageDispositionNotification>(Assert.IsType<MultipartReport>(receipt.Body)[1]);
        Assert.Equal("<" + originalId + ">", status.Fields["Original-Message-ID"]);
        Assert.Contains("displayed", status.Fields["Disposition"]);
    }

    [Fact]
    public async Task E02_DetachedOpenPgpSignatureSurvivesDeliveryAndDetectsChanges()
    {
        using var rsa = RSA.Create(2048);
        var keys = new PgpKeyPair(PublicKeyAlgorithmTag.RsaGeneral,
            Org.BouncyCastle.Security.DotNetUtilities.GetKeyPair(rsa), DateTime.UtcNow);
        var generator = new PgpSignatureGenerator(PublicKeyAlgorithmTag.RsaGeneral, HashAlgorithmTag.Sha256);
        generator.InitSign(PgpSignature.BinaryDocument, keys.PrivateKey);
        const string entity = "Content-Type: text/plain; charset=utf-8\r\n\r\noriginal signed text\r\n";
        generator.Update(Encoding.UTF8.GetBytes(entity));
        var signature = Convert.ToBase64String(generator.Generate().GetEncoded(), Base64FormattingOptions.InsertLineBreaks);
        var mime = "From: sender@origin.test\r\nMIME-Version: 1.0\r\nContent-Type: multipart/signed; " +
            "protocol=\"application/pgp-signature\"; micalg=pgp-sha256; boundary=sign\r\n\r\n--sign\r\n" +
            entity + "\r\n--sign\r\nContent-Type: application/pgp-signature\r\nContent-Transfer-Encoding: base64\r\n\r\n" +
            signature + "\r\n--sign--\r\n";
        await using var env = await Environment.CreateAsync();
        await using var smtp = await SmtpSession.ConnectAsync(env, false);
        Assert.StartsWith("250", await smtp.CommandAsync("MAIL FROM:<sender@origin.test>"));
        Assert.StartsWith("250", await smtp.CommandAsync("RCPT TO:<alice@example.test>"));
        Assert.StartsWith("354", await smtp.CommandAsync("DATA"));
        Assert.StartsWith("250", await smtp.CommandAsync(mime + "."));
        await using var db = await env.Factory.CreateDbContextAsync();
        await using var raw = await env.Services.GetRequiredService<IMessageContentStore>().OpenReadAsync((await db.Messages.SingleAsync()).ContentKey, default);
        var received = await new StreamReader(raw, Encoding.UTF8, false, 1024, true).ReadToEndAsync();
        var signedPart = received.Split("--sign\r\n")[1][..^2];
        raw.Position = 0;
        using var message = await MimeMessage.LoadAsync(raw);
        using var data = new MemoryStream();
        ((MimePart)((Multipart)message.Body!)[1]).Content!.DecodeTo(data);
        bool Check(string input)
        {
            var verifier = ((PgpSignatureList)new PgpObjectFactory(data.ToArray()).NextPgpObject())[0];
            verifier.InitVerify(keys.PublicKey);
            verifier.Update(Encoding.UTF8.GetBytes(input));
            return verifier.Verify();
        }
        Assert.True(Check(signedPart));
        Assert.False(Check(signedPart + "tampered"));
    }

    [Fact]
    public async Task E02_P08_OpenPgpPayloadSurvivesSmtpAndImap()
    {
        var pass = Guid.NewGuid().ToString().ToCharArray();
        var generator = new PgpEncryptedDataGenerator(SymmetricKeyAlgorithmTag.Aes256, true);
        generator.AddMethod(pass, HashAlgorithmTag.Sha256);
        var literal = new PgpLiteralDataGenerator();
        using var output = new MemoryStream();
        var bytes = "Subject: encrypted\r\n\r\nhello"u8.ToArray();
        using (var encrypted = generator.Open(output, new byte[4096]))
        using (var body = literal.Open(encrypted, PgpLiteralData.Binary, "mail", bytes.Length, DateTime.UtcNow))
            body.Write(bytes);
        var encoded = Convert.ToBase64String(output.ToArray(), Base64FormattingOptions.InsertLineBreaks);
        var text = "From: sender@origin.test\r\nMIME-Version: 1.0\r\nContent-Type: multipart/encrypted; protocol=\"application/pgp-encrypted\"; boundary=crypt\r\n\r\n" +
            "--crypt\r\nContent-Type: application/pgp-encrypted\r\n\r\nVersion: 1\r\n--crypt\r\nContent-Type: application/octet-stream\r\nContent-Transfer-Encoding: base64\r\n\r\n" + encoded + "\r\n--crypt--\r\n";
        await using var env = await Environment.CreateAsync();
        await using var session = await SmtpSession.ConnectAsync(env, false);
        Assert.StartsWith("250", await session.CommandAsync("MAIL FROM:<sender@origin.test>"));
        Assert.StartsWith("250", await session.CommandAsync("RCPT TO:<alice@example.test>"));
        Assert.StartsWith("354", await session.CommandAsync("DATA"));
        Assert.StartsWith("250", await session.CommandAsync(text + "."));
        await using var db = await env.Factory.CreateDbContextAsync();
        var mailbox = await db.Mailboxes.SingleAsync(m => m.Account.LocalPart == "alice" && m.Name == "INBOX");
        var imap = new ImapServerService(env.Services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new ImapServerOptions()), null!, NullLogger<ImapServerService>.Instance);
        var state = new ImapSessionState { AccountId = mailbox.AccountId, UserName = "alice@example.test",
            MailboxId = mailbox.Id, MailboxName = "INBOX", Exists = 1, UidNext = 2, HighestModSeq = 2 };
        await using var wire = new MemoryStream();
        await using var connection = new ImapConnection(wire, TimeSpan.FromSeconds(5), 4096);
        await imap.FetchAsync(connection, state, "1 (UID BODYSTRUCTURE BODY.PEEK[] BODY.PEEK[]<0.4>)", "local", false, default);
        var response = Encoding.ASCII.GetString(wire.ToArray());
        Assert.Contains("UID 1", response);
        Assert.Contains("BODY[]<0> {4}", response);
        Assert.Contains(encoded, response);
        var start = response.IndexOf(encoded, StringComparison.Ordinal);
        var block = Convert.FromBase64String(response.Substring(start, encoded.Length));
        var packet = (PgpEncryptedDataList)new PgpObjectFactory(block).NextPgpObject();
        var pbe = (PgpPbeEncryptedData)packet[0];
        using var clear = pbe.GetDataStream(pass);
        var content = (PgpLiteralData)new PgpObjectFactory(clear).NextPgpObject();
        using var decoded = new MemoryStream();
        content.GetInputStream().CopyTo(decoded);
        Assert.Equal(bytes, decoded.ToArray());
        Assert.True(pbe.Verify());
        Assert.DoesNotContain("\\Seen", (await db.MailboxMessages.SingleAsync()).Flags);
    }

    [Fact]
    public async Task E01_EncryptedSignedBodySurvivesDelivery()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=mail-test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1));
        var signed = new SignedCms(new ContentInfo("signed body"u8.ToArray()));
        signed.ComputeSignature(new CmsSigner(cert));
        var encrypted = new EnvelopedCms(new ContentInfo(signed.Encode()));
        encrypted.Encrypt(new CmsRecipient(cert));
        await using var env = await Environment.CreateAsync();
        await using var session = await SmtpSession.ConnectAsync(env, false);
        Assert.StartsWith("250", await session.CommandAsync("MAIL FROM:<sender@origin.test>"));
        Assert.StartsWith("250", await session.CommandAsync("RCPT TO:<alice@example.test>"));
        Assert.StartsWith("354", await session.CommandAsync("DATA"));
        var body = Convert.ToBase64String(encrypted.Encode(), Base64FormattingOptions.InsertLineBreaks);
        Assert.StartsWith("250", await session.CommandAsync($"From: sender@origin.test\r\nContent-Type: application/pkcs7-mime\r\nContent-Transfer-Encoding: base64\r\n\r\n{body}\r\n."));
        await using var db = await env.Factory.CreateDbContextAsync();
        await using var stream = await env.Services.GetRequiredService<IMessageContentStore>().OpenReadAsync((await db.Messages.SingleAsync()).ContentKey, default);
        using var received = await MimeMessage.LoadAsync(stream);
        using var payload = new MemoryStream();
        ((MimePart)received.Body!).Content!.DecodeTo(payload);
        var decrypted = new EnvelopedCms();
        decrypted.Decode(payload.ToArray());
        decrypted.Decrypt(new X509Certificate2Collection(cert));
        var verified = new SignedCms();
        verified.Decode(decrypted.ContentInfo.Content);
        verified.CheckSignature(true);
        var altered = decrypted.ContentInfo.Content.ToArray();
        altered[^1] ^= 1;
        var tampered = new SignedCms();
        tampered.Decode(altered);
        Assert.Throws<CryptographicException>(() => tampered.CheckSignature(true));
        Assert.Equal("signed body"u8.ToArray(), verified.ContentInfo.Content);
    }
}
