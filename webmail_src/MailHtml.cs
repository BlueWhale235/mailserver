using System.Text;
using System.Text.Encodings.Web;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace Webmail.Gateway;

internal static class MailHtml
{
    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
    {
        "address", "article", "b", "blockquote", "br", "caption", "code", "dd", "del", "div", "dl", "dt",
        "em", "h1", "h2", "h3", "h4", "h5", "h6", "hr", "i", "li", "mark", "ol", "p", "pre",
        "s", "section", "small", "span", "strong", "sub", "sup", "table", "tbody", "td", "tfoot", "th",
        "thead", "tr", "u", "ul"
    };
    private static readonly HashSet<string> Discard = new(StringComparer.Ordinal)
    {
        "applet", "audio", "canvas", "embed", "frame", "frameset", "iframe", "input", "noscript",
        "object", "script", "select", "style", "template", "textarea", "video"
    };

    public static string? CreateDocument(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;
        var document = new HtmlParser().ParseDocument(html);
        if (document.Body is not { } body) return null;
        var output = new StringBuilder();
        foreach (var node in body.ChildNodes) Append(node, output, 0);
        if (output.Length == 0) return null;
        return """
            <!doctype html><html lang="zh-CN"><head><meta charset="utf-8">
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; base-uri 'none'; form-action 'none'">
            <meta name="color-scheme" content="dark">
            </head><body>
            """ + output + "</body></html>";
    }

    private static void Append(INode node, StringBuilder output, int depth)
    {
        if (depth > 64) return;
        if (node is IText text)
        {
            output.Append(HtmlEncoder.Default.Encode(text.Data));
            return;
        }
        if (node is not IElement element || element.NamespaceUri != "http://www.w3.org/1999/xhtml" ||
            Discard.Contains(element.LocalName)) return;

        var tag = element.LocalName;
        if (tag == "img")
        {
            output.Append(HtmlEncoder.Default.Encode(element.GetAttribute("alt") ?? ""));
            return;
        }
        var keep = Allowed.Contains(tag);
        if (keep) output.Append('<').Append(tag).Append('>');
        foreach (var child in element.ChildNodes) Append(child, output, depth + 1);
        if (keep && tag is not ("br" or "hr")) output.Append("</").Append(tag).Append('>');
    }
}
