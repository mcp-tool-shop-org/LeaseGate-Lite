using System.Text.RegularExpressions;

namespace LeaseGateLite.Contracts;

/// <summary>
/// Shared sensitive-data redactor for prompts and local/UNC file paths.
/// </summary>
public static partial class SensitiveDataRedactor
{
    [GeneratedRegex(@"prompt\s*[:=].*", RegexOptions.IgnoreCase | RegexOptions.Singleline, matchTimeoutMilliseconds: 250)]
    private static partial Regex PromptRedactionRegex();

    [GeneratedRegex(@"(?:[A-Za-z]:[\\/]|\\\\[^\\/\s""]+\\[^\\/\s""]+(?:[\\/])?)[^""\r\n]*", RegexOptions.None, matchTimeoutMilliseconds: 250)]
    private static partial Regex WindowsPathRegex();

    [GeneratedRegex(@"/[^\s]+", RegexOptions.None, matchTimeoutMilliseconds: 250)]
    private static partial Regex UnixPathRegex();

    /// <summary>
    /// Redacts prompt text (including multiline prompts) and, unless <paramref name="includePaths"/> is true,
    /// redacts Windows (backslash/forward-slash), UNC, and Unix file paths.
    /// Fails closed on regex timeout so sensitive text is never leaked.
    /// </summary>
    public static string RedactSensitiveText(string? input, bool includePaths = false)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }

        try
        {
            var redacted = PromptRedactionRegex().Replace(input, "prompt=[REDACTED]");

            if (!includePaths)
            {
                redacted = WindowsPathRegex().Replace(redacted, "[PATH]");
                redacted = UnixPathRegex().Replace(redacted, "[PATH]");
            }

            return redacted;
        }
        catch (RegexMatchTimeoutException)
        {
            return "[REDACTED]";
        }
    }
}
