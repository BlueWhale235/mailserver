namespace MailServer.Domain;

// RFC 9979 §3. The index is the binary value, with $MailFlagBit0 as the low bit.
internal static class MailFlagColors
{
    private const string Flagged = @"\Flagged";
    private static readonly string[] Colors = ["red", "orange", "yellow", "green", "blue", "purple", "gray"];
    private static readonly string[] Bits = ["$MailFlagBit0", "$MailFlagBit1", "$MailFlagBit2"];

    public static bool IsValid(string color) => Array.IndexOf(Colors, color) >= 0;

    public static string Read(string value)
    {
        var flags = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (!flags.Contains(Flagged, StringComparer.OrdinalIgnoreCase)) return "";
        var index = 0;
        for (var bit = 0; bit < Bits.Length; bit++)
            if (flags.Contains(Bits[bit], StringComparer.OrdinalIgnoreCase)) index |= 1 << bit;
        return index < Colors.Length ? Colors[index] : ""; // 111 is unassigned.
    }

    public static void Set(HashSet<string> flags, string color)
    {
        var index = Array.IndexOf(Colors, color);
        if (index < 0) throw new ArgumentOutOfRangeException(nameof(color));
        flags.Add(Flagged);
        ClearBits(flags);
        for (var bit = 0; bit < Bits.Length; bit++)
            if ((index & (1 << bit)) != 0) flags.Add(Bits[bit]);
    }

    // RFC 9979 encodes red with no color bits. Remember an explicit Webmail
    // choice so ordinary \Flagged messages can keep their yellow star.
    private const string ExplicitRed = "$WebmailRed";

    public static string ReadForWebmail(string value)
    {
        var color = Read(value);
        return color == "red" && !value.Split(' ').Contains(ExplicitRed, StringComparer.OrdinalIgnoreCase)
            ? "" : color;
    }

    public static void SetForWebmail(HashSet<string> flags, string color)
    {
        Set(flags, color);
        if (color == "red") flags.Add(ExplicitRed);
    }

    public static void ClearBits(HashSet<string> flags)
    {
        flags.ExceptWith(Bits);
        flags.Remove(ExplicitRed);
    }
}
