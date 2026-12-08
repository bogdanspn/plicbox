using System.Text.RegularExpressions;

namespace Plicbox.Auth;

/// <summary>
/// Google app passwords, for Gmail's mail while Plicbox's Google sign-in covers calendar, contacts and tasks only:
/// where to make one, and spotting one that was copied from Google's page.
/// </summary>
public static partial class GoogleAppPasswords
{
    /// <summary>Google's app password page, as the given account (authuser picks it among those signed in to the browser).</summary>
    public static string PageUrl(string email) => "https://myaccount.google.com/apppasswords?authuser=" + Uri.EscapeDataString(email);

    /// <summary>Where 2-Step Verification is turned on: Google offers app passwords only after that.</summary>
    public static string TwoStepUrl(string email) => "https://myaccount.google.com/signinoptions/twosv?authuser=" + Uri.EscapeDataString(email);

    /// <summary>
    /// The app password in text copied from Google's page (16 lowercase letters, shown in groups of four), without its
    /// spaces; null when the text isn't one.
    /// </summary>
    public static string? Read(string? text)
    {
        if (text is null || text.Length > 40) return null;
        var match = Shape().Match(text.Trim());
        return match.Success ? string.Concat(match.Groups[1].Value, match.Groups[2].Value, match.Groups[3].Value, match.Groups[4].Value) : null;
    }

    // \s takes the no-break spaces a browser may copy between the groups too.
    [GeneratedRegex(@"^([a-z]{4})\s?([a-z]{4})\s?([a-z]{4})\s?([a-z]{4})$")]
    private static partial Regex Shape();
}
