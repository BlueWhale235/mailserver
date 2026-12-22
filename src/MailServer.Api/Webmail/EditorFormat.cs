using System.Text;
using System.Text.RegularExpressions;

namespace MailServer.Webmail;

// Both MIME generation and the sandboxed reader use the editor's finite style vocabulary.
internal static class EditorFormat
{
    private static readonly Regex Color = new(
        @"\A(#[a-fA-F0-9]{6}|rgb\([0-9]{1,3}, *[0-9]{1,3}, *[0-9]{1,3}\))\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static void AppendStyle(StringBuilder output, string? style)
    {
        if (style is not { Length: > 0 and <= 512 }) return;
        var rules = new StringBuilder();
        foreach (var rule in style.Split(';'))
        {
            var parts = rule.Split(':', 2);
            if (parts.Length != 2) continue;
            var key = parts[0].Trim();
            var value = parts[1].Trim().Trim('\'', '"');
            var valid = key switch
            {
                "font-family" => value is "Microsoft YaHei" or "Arial" or "Georgia" or "monospace",
                "font-size" => value is "10px" or "12px" or "14px" or "16px" or "18px" or "24px" or "32px",
                "color" or "background-color" => Color.IsMatch(value),
                "text-align" => value is "left" or "center" or "right" or "justify",
                "white-space" => value == "pre-wrap",
                "font-weight" => value == "bold",
                "font-style" => value == "italic",
                "text-decoration" => value is "underline" or "line-through",
                _ => false
            };
            if (valid) rules.Append(key).Append(':').Append(value).Append(';');
        }
        if (rules.Length > 0) output.Append(" style=\"").Append(rules).Append('"');
    }

    internal static bool IsImage([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? source)
    {
        if (source is not { Length: > 24 and <= 1048576 }) return false;
        var comma = source.IndexOf(',');
        return comma > 0 && source[..comma] is "data:image/png;base64" or "data:image/jpeg;base64" or "data:image/webp;base64"
            && System.Buffers.Text.Base64.IsValid(source.AsSpan(comma + 1));
    }
}
