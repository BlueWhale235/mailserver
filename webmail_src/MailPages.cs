using System.Globalization;
using Google.Protobuf.WellKnownTypes;
using MailServer.Webmail.V1;

namespace Webmail.Gateway;

public sealed class MailQuery
{
    public long? Folder { get; set; }
    public bool Search { get; set; }
    public bool Starred { get; set; }
    public string? Scope { get; set; }
    public string? Keyword { get; set; }
    public string? Subject { get; set; }
    public string? From { get; set; }
    public string? Recipient { get; set; }
    public string? Since { get; set; }
    public string? Until { get; set; }
    public string? Unread { get; set; }
    public string? Cursor { get; set; }
    public int? PageSize { get; set; }

    public bool HasFilters => Subject is not null || From is not null || Recipient is not null ||
        Since is not null || Until is not null || Unread is not null;

    public bool TryCreateSearch(out SearchMessagesRequest request)
    {
        request = new SearchMessagesRequest
        {
            Keyword = Keyword?.Trim() ?? "",
            Subject = Subject?.Trim() ?? "",
            From = From?.Trim() ?? "",
            Recipient = Recipient?.Trim() ?? "",
            Cursor = Cursor ?? "",
            Starred = Starred,
            PageSize = PageSize ?? 0
        };
        if (Scope is not (null or "folder" or "mailbox") || Unread is not (null or "unread" or "read") ||
            new[] { Keyword, Subject, From, Recipient }.Any(x => x?.Length > 200) ||
            !TryReadDate(Since, out var since) || !TryReadDate(Until, out var until) ||
            until == DateOnly.MaxValue || since > until)
            return false;
        if (Scope != "mailbox" && Folder is { } folder) request.FolderId = folder;
        if (Unread is not null) request.Unread = Unread == "unread";
        if (since is { } first) request.Since = AsTimestamp(first);
        if (until is { } last) request.Before = AsTimestamp(last.AddDays(1));
        return true;
    }

    public Microsoft.AspNetCore.Routing.RouteValueDictionary LinkValues(string? cursor = null)
    {
        var values = new Microsoft.AspNetCore.Routing.RouteValueDictionary();
        if (!string.IsNullOrEmpty(cursor)) values["cursor"] = cursor;
        if (Folder is { } folder) values["folder"] = folder.ToString(CultureInfo.InvariantCulture);
        if (Starred) values["starred"] = "true";
        if (PageSize is { } pageSize) values["pageSize"] = pageSize.ToString(CultureInfo.InvariantCulture);
        if (!Search) return values;
        values["search"] = "true";
        foreach (var (key, value) in new (string, string?)[]
        {
            ("scope", Scope), ("keyword", Keyword), ("subject", Subject), ("from", From),
            ("recipient", Recipient), ("since", Since), ("until", Until), ("unread", Unread)
        })
            if (!string.IsNullOrEmpty(value)) values[key] = value;
        return values;
    }

    private static bool TryReadDate(string? value, out DateOnly? date)
    {
        date = null;
        if (string.IsNullOrEmpty(value)) return true;
        if (!DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            return false;
        date = parsed;
        return true;
    }

    private static Timestamp AsTimestamp(DateOnly date) =>
        Timestamp.FromDateTime(date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc));
}

public sealed record SignInInput(string? Address, string? Password, bool Remember = false);
public sealed record MailNavigation(string Address, IReadOnlyList<Folder> Folders, long? SelectedFolder, IReadOnlyList<string> SharedAddresses);
public sealed record ReaderPage(MessageDetail Message, string ReturnUrl);

public static class MailDisplay
{
    public static string Id(long id) => id.ToString(CultureInfo.InvariantCulture);

    public static string FolderIcon(string name) => name.ToUpperInvariant() switch
    {
        "INBOX" => "inbox",
        "SENT" => "sent",
        "DRAFTS" => "draft",
        "TRASH" => "trash",
        "JUNK" => "junk",
        "ARCHIVES" => "archive",
        _ => "folder"
    };

    public static string FolderName(string name) => name.ToUpperInvariant() switch
    {
        "INBOX" => "收件箱",
        "SENT" => "已发送",
        "DRAFTS" => "草稿箱",
        "TRASH" => "已删除",
        "JUNK" => "垃圾邮件",
        "ARCHIVES" => "归档",
        _ => name
    };

    public static string Sender(string from)
    {
        var opening = from.LastIndexOf('<');
        var name = opening > 0 && from.EndsWith('>') ? from[..opening].Trim().Trim('"') : from;
        return string.IsNullOrWhiteSpace(name) ? (from.Length > 0 ? from : "未知发件人") : name;
    }

    public static string AttachmentSize(long size) => size switch
    {
        >= 1_048_576 => FormattableString.Invariant($"{size / 1_048_576d:0.#} M"),
        > 0 and < 52 => "<0.1 K",
        _ => FormattableString.Invariant($"{size / 1024d:0.#} K")
    };

    public static string FileSize(long size) => size switch
    {
        >= 1_048_576 => FormattableString.Invariant($"{size / 1_048_576d:0.#} MB"),
        >= 1024 => FormattableString.Invariant($"{size / 1024d:0.#} KB"),
        _ => FormattableString.Invariant($"{size} B")
    };
}
