using System.Text;
using System.Text.Encodings.Web;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace Webmail.Gateway;

internal static class MailHtml
{
    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
    {
        "a", "address", "article", "b", "blockquote", "br", "caption", "center", "code", "col", "colgroup",
        "dd", "del", "div", "dl", "dt", "em", "font", "h1", "h2", "h3", "h4", "h5", "h6", "hr", "i", "img",
        "li", "mark", "ol", "p", "pre", "s", "section", "small", "span", "strong", "sub", "sup",
        "table", "tbody", "td", "tfoot", "th", "thead", "tr", "u", "ul"
    };
    private static readonly string[] LayoutAttributes =
    [
        "align", "bgcolor", "border", "cellpadding", "cellspacing", "colspan", "dir", "height", "rowspan", "valign", "width"
    ];
    private static readonly HashSet<string> Discard = new(StringComparer.Ordinal)
    {
        "applet", "audio", "canvas", "embed", "frame", "frameset", "iframe", "input", "noscript",
        "object", "script", "select", "style", "template", "textarea", "video"
    };

    public static string? CreateFragment(string html, Func<string, string?> resolveCid)
    {
        if (string.IsNullOrWhiteSpace(html)) return null;
        var document = new HtmlParser().ParseDocument(html);
        if (document.Body is not { } body) return null;
        var output = new StringBuilder();
        output.Append("<div");
        AppendLayout(body, output);
        output.Append('>');
        var contentStart = output.Length;
        foreach (var node in body.ChildNodes) Append(node, output, 0, resolveCid);
        if (output.Length == contentStart) return null;
        return output.Append("</div>").ToString();
    }

    private static void Append(INode node, StringBuilder output, int depth, Func<string, string?> resolveCid)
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
        var keep = Allowed.Contains(tag);
        if (keep)
        {
            output.Append('<').Append(tag);
            AppendLayout(element, output);
            if (tag == "img")
            {
                AppendAttribute(element, output, "alt");
                var source = element.GetAttribute("src")?.Trim();
                if (source is not null && source.StartsWith("cid:", StringComparison.OrdinalIgnoreCase))
                {
                    var cid = Uri.UnescapeDataString(source[4..]).Trim().Trim('<', '>');
                    if (resolveCid(cid) is { } localUrl) AppendAttribute(output, "data-mail-inline-src", localUrl);
                }
                else if (!string.IsNullOrEmpty(source))
                {
                    AppendAttribute(output, "data-mail-src", source);
                }
            }
            if (tag == "a") AppendAttribute(element, output, "href", "data-mail-href");
            if (tag == "font")
            {
                AppendAttribute(element, output, "color");
                AppendAttribute(element, output, "face");
                AppendAttribute(element, output, "size");
            }
            output.Append('>');
        }
        foreach (var child in element.ChildNodes) Append(child, output, depth + 1, resolveCid);
        if (keep && tag is not ("br" or "col" or "hr" or "img")) output.Append("</").Append(tag).Append('>');
    }

    private static void AppendLayout(IElement element, StringBuilder output)
    {
        foreach (var attribute in LayoutAttributes) AppendAttribute(element, output, attribute);
        AppendAttribute(element, output, "style", "data-mail-style");
    }

    private static void AppendAttribute(IElement element, StringBuilder output, string name, string? target = null)
    {
        if (element.GetAttribute(name) is { Length: > 0 } value)
            AppendAttribute(output, target ?? name, value);
    }

    private static void AppendAttribute(StringBuilder output, string name, string value) =>
        output.Append(' ').Append(name).Append("=\"").Append(HtmlEncoder.Default.Encode(value)).Append('"');
}
