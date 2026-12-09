// Licensed under the MIT License.

using System.Text.RegularExpressions;

namespace PrCopilot.Inbox;

internal static class InboxStoreAuditText
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);

    public static string Redact(string text)
    {
        text = Regex.Replace(text, @"\b(?:gh[pousr]_[A-Za-z0-9_]+|github_pat_[A-Za-z0-9_]+)\b",
            "[redacted]", RegexOptions.CultureInvariant, MatchTimeout);
        text = Regex.Replace(text, @"\b(Bearer|Basic|token)\s+[A-Za-z0-9_.+/=-]+",
            "$1 [redacted]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);
        text = Regex.Replace(text, @"\b((?:access_token|refresh_token|client_secret|password|GH_TOKEN|GITHUB_TOKEN)\s*[=:]\s*)[^&\s""\\]+",
            "$1[redacted]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);
        return Regex.Replace(text, @"(https?://)[^/\s""@]+:[^/\s""@]+@",
            "$1[redacted]@", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);
    }
}
