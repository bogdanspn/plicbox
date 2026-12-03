using System.Text.RegularExpressions;

namespace Plicbox.Core;

public static partial class Subjects
{
    /// <summary>
    /// One line: some senders put line breaks or tabs in the subject (Google Maps starts some with three), which left the
    /// list showing it blank and the reading pane's header three lines tall.
    /// </summary>
    public static string OneLine(string? subject) =>
        string.IsNullOrEmpty(subject) ? "" : Whitespace().Replace(subject, " ").Trim();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    /// <summary>"Re: Fwd: Invoice" -> "Invoice", for sorting by subject (English, German and Nordic prefixes).</summary>
    public static string WithoutReplyPrefix(string subject) => ReplyPrefix().Replace(subject, "");

    [GeneratedRegex(@"^\s*(?:(?:re|fwd?|aw|wg|sv|vs)\s*(?:\[\d+\])?\s*:\s*)+", RegexOptions.IgnoreCase)]
    private static partial Regex ReplyPrefix();
}
