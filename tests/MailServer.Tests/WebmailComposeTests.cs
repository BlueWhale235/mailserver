using MailServer.Api;
using MimeKit;
using Xunit;

namespace MailServer.Tests;

public sealed class WebmailComposeTests
{
    [Fact]
    public void W01_ReplyPreservesEditorFormattingAndNeverExecutesIncomingContent()
    {
        using var original = new MimeMessage { Subject = "报价 <明细>", Date = DateTimeOffset.UnixEpoch };
        original.From.Add(MailboxAddress.Parse("alice@example.test"));
        original.To.Add(MailboxAddress.Parse("bob@example.test"));
        original.Body = new TextPart("html")
        {
            Text = """
                <script>hidden()</script><img src="https://example.test/beacon">
                <p onclick="hidden()"><strong>原文</strong><br>第二行</p>
                """
        };
        var body = WebmailGrpcService.ComposeBody("确认", original, rich: """
            <span style="color:#b82121;position:fixed;background:url(https://example.test)"><b>确认</b></span>
            <img src="data:image/svg+xml;base64,PHN2Zy8+">
            """);
        Assert.Contains("color:#b82121", body.HtmlBody);
        Assert.Contains("<b>确认</b>", body.HtmlBody);
        Assert.Contains("<blockquote type=\"cite\"", body.HtmlBody);
        Assert.Contains("报价 &lt;明细&gt;", body.HtmlBody);
        Assert.Contains("<strong>原文</strong>", body.HtmlBody);
        Assert.Contains("第二行", body.TextBody);
        foreach (var forbidden in new[] { "hidden()", "https:", "onclick", "position:", "svg+xml", ">>>" })
        {
            Assert.DoesNotContain(forbidden, body.HtmlBody);
            Assert.DoesNotContain(forbidden, body.TextBody);
        }
    }

    [Fact]
    public void W01_PlainOriginalIsEncodedAndMarkersAreOptIn()
    {
        using var original = new MimeMessage { Body = new TextPart("plain") { Text = "甲\n乙 <img>" } };
        var body = WebmailGrpcService.ComposeBody("回复", original);
        Assert.Contains("甲<br>乙 &lt;img&gt;", body.HtmlBody);
        Assert.DoesNotContain(">>>", body.TextBody);
        Assert.Contains(">>> 甲\n>>> 乙", WebmailGrpcService.ComposeBody("回复", original, true).TextBody);
        Assert.DoesNotContain("blockquote", WebmailGrpcService.ComposeBody("独立正文", null).HtmlBody);
    }
}
