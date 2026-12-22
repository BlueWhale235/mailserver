using MailServer.Domain;
using MailServer.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Text;
using Xunit;

namespace MailServer.Tests;

public sealed partial class QuotaFailureTests
{
    [Fact]
    public async Task ExternalCalendarReplyUsesVerifiedPeerAndCurrentInvitation()
    {
        var auth = new InboundAuthentication((name, _, _) => Task.FromResult<string[]>(name == "qq.com"
            ? ["v=spf1 ip4:192.0.2.1 -all"] : []));
        await using var env = await Environment.CreateAsync(configure: c => c.AddSingleton(auth));
        await using var db = await env.Factory.CreateDbContextAsync();
        var owner = (await db.Accounts.SingleAsync(a => a.LocalPart == "sender")).Id;
        var meetings = env.Services.GetRequiredService<MeetingService>();
        const string guest = "guest@qq.com";
        var invite = (await meetings.SaveAsync(owner, Guid.NewGuid().ToString(), "", 0, "明日宣讲会", "教学楼2楼",
            "", "2026-12-13T16:00:00Z", "2026-12-13T17:00:00Z", [guest, "pending@qq.com"], "", default)).Event;

        async Task Receive(string status, string stamp, string expected, string ip = "192.0.2.1",
            int sequence = 0, string from = guest, string sender = guest)
        {
            var raw = $"""
                From: <{from}>
                To: <{invite.Organizer}>
                Authentication-Results: untrusted; dkim=pass; spf=pass
                MIME-Version: 1.0
                Content-Type: application/octet-stream
                Content-Disposition: attachment; filename="meeting.ics"

                BEGIN:VCALENDAR
                PRODID:PRODID:-//Tencent Corporation//XMail
                VERSION:2.0
                METHOD:REPLY
                BEGIN:VEVENT
                UID:{invite.Uid}
                DTSTAMP:{stamp}
                DTSTART:20261213T160000Z
                DTEND:20261213T170000Z
                SUMMARY:明日宣讲会
                DESCRIPTION:明日宣讲会
                LOCATION:教学楼2楼
                ORGANIZER;CN=admin:mailto:{invite.Organizer}
                SEQUENCE:{sequence}
                ATTENDEE;ROLE=REQ-PARTICIPANT;PARTSTAT={status};RSVP=TRUE:mailto:{guest}
                BEGIN:VALARM
                ACTION:DISPLAY
                TRIGGER:-PT15M
                DESCRIPTION:
                END:VALARM
                END:VEVENT
                END:VCALENDAR
                """;
            using var content = new MemoryStream(Encoding.UTF8.GetBytes(raw));
            var accepted = await env.Inbound.AcceptAsync(new InboundEnvelope(sender, [invite.Organizer], null, ip, "mx.qq.com")
                { SmtpPeer = IPAddress.Parse(ip) }, content, default);
            Assert.Equal(1, accepted.LocalDeliveries);
            Assert.Equal(expected, (await meetings.GetAsync(owner, invite.Organizer, invite.Uid, default)).Event.Guests[guest]);
        }

        await Receive("ACCEPTED", "20261213T155707Z", "NEEDS-ACTION", ip: "192.0.2.2");
        await Receive("ACCEPTED", "20261213T155707Z", "NEEDS-ACTION", from: "other@qq.com");
        await Receive("ACCEPTED", "20261213T155707Z", "NEEDS-ACTION", sender: "other@qq.com");
        await Receive("ACCEPTED", "20261213T155707Z", "NEEDS-ACTION", sequence: 1);
        await Receive("ACCEPTED", "20261213T155707Z", "ACCEPTED");
        await Receive("DECLINED", "20261213T155706Z", "ACCEPTED");
        await Receive("TENTATIVE", "20261213T155708Z", "TENTATIVE");
        await Receive("DECLINED", "20261213T155709Z", "DECLINED");
        var current = await meetings.GetAsync(owner, invite.Organizer, invite.Uid, default);
        Assert.Equal(3, current.History.Count);
        Assert.Empty(await meetings.HostedDomainsAsync(current, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => meetings.RemindAsync(owner, invite.Uid, 1, default));
        var reminded = await meetings.RemindAsync(owner, invite.Uid, 0, default);
        Assert.NotNull(reminded.RemindedAt);
        Assert.Equal("DECLINED", reminded.Event.Guests[guest]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => meetings.RemindAsync(owner, invite.Uid, 0, default));
    }
}
