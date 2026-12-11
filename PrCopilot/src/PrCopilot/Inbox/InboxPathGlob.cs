// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace PrCopilot.Inbox;

/// <summary>Repository path globs: <c>*</c> matches within one folder and <c>**</c> across folders.</summary>
internal static class InboxPathGlob
{
    private static readonly ConcurrentDictionary<string, Regex> Compiled = new(StringComparer.Ordinal);

    public static bool Matches(string glob, string path)
    {
        try { return Compiled.GetOrAdd(glob, Compile).IsMatch(path); }
        // A path that can't be classified gets the review the user confirms, not an unattended one.
        catch (RegexMatchTimeoutException) { return true; }
    }

    public static void Validate(string rule, string glob)
    {
        if (string.IsNullOrWhiteSpace(glob) || glob.StartsWith('/') || glob.Contains('\\') || glob.Any(char.IsControl) ||
            glob.Split('/').Any(segment => segment is "" or "." or ".."))
            throw new ArgumentException($"Rule '{rule}' has an invalid engagePaths entry '{glob}'. Use a repository path such as sdk/core/*/src/**.");
    }

    private static Regex Compile(string glob)
    {
        var pattern = new StringBuilder(@"\A");
        for (var i = 0; i < glob.Length; i++)
        {
            if (glob[i] == '*' && i + 1 < glob.Length && glob[i + 1] == '*')
            {
                pattern.Append(".*");
                i++;
            }
            else if (glob[i] == '*')
                pattern.Append("[^/]*");
            else
                pattern.Append(Regex.Escape(glob[i].ToString()));
        }
        // Git allows newlines in file names, so ** must cross them or such a file would dodge the glob.
        return new Regex(pattern.Append(@"\z").ToString(), RegexOptions.CultureInvariant | RegexOptions.Singleline,
            TimeSpan.FromMilliseconds(250));
    }
}
