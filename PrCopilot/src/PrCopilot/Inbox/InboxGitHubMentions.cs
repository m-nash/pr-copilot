// Licensed under the MIT License.

using System.Text.RegularExpressions;

namespace PrCopilot.Inbox;

internal static class InboxGitHubMentions
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1);

    public static IReadOnlyList<InboxGitHubMention> Find(string body)
    {
        var quoted = new bool[body.Length];
        var offset = 0;
        char fence = '\0';
        var fenceLength = 0;
        var blockQuote = false;
        foreach (var line in body.Split('\n'))
        {
            var trimmed = line.TrimStart(' ', '\t', '\r');
            if (trimmed.Length == 0)
                blockQuote = false;
            if (trimmed.StartsWith('>'))
                blockQuote = true;
            var delimiter = Regex.Match(line, @"\A {0,3}(`{3,}|~{3,})", RegexOptions.None, Timeout);
            if (fence != '\0')
            {
                Array.Fill(quoted, true, offset, line.Length);
                if (delimiter.Success && delimiter.Value.TrimStart()[0] == fence &&
                    delimiter.Value.TrimStart().Length >= fenceLength &&
                    line[delimiter.Length..].Trim().Length == 0)
                    fence = '\0';
            }
            else if (delimiter.Success)
            {
                fence = delimiter.Value.TrimStart()[0];
                fenceLength = delimiter.Value.TrimStart().Length;
                Array.Fill(quoted, true, offset, line.Length);
            }
            else if (blockQuote || line.StartsWith("    ", StringComparison.Ordinal) || line.StartsWith('\t'))
                Array.Fill(quoted, true, offset, line.Length);
            offset += line.Length + 1;
        }
        foreach (var pattern in new[]
        {
            @"(?<!`)(`+)(?!`)[\s\S]*?(?<!`)\1(?!`)",
            @"<!--[\s\S]*?(?:-->|\z)",
            @"<[^>\r\n]*>",
            @"\]\([^)\r\n]*\)"
        })
        {
            foreach (Match match in Regex.Matches(body, pattern, RegexOptions.CultureInvariant, Timeout))
                Array.Fill(quoted, true, match.Index, match.Length);
        }

        List<InboxGitHubMention> found = [];
        foreach (Match match in Regex.Matches(body,
            @"(?<![\p{L}\p{N}_@./-])@(?<login>[A-Za-z0-9][A-Za-z0-9_-]*)(?:/(?<team>[A-Za-z0-9][A-Za-z0-9_-]*))?(?![A-Za-z0-9_/-])",
            RegexOptions.CultureInvariant, Timeout))
        {
            var team = match.Groups["team"];
            var target = (match.Groups["login"].Value + (team.Success ? "/" + team.Value : "")).ToLowerInvariant();
            var escapes = 0;
            for (var i = match.Index - 1; i >= 0 && body[i] == '\\'; i--)
                escapes++;
            found.Add(new(target, team.Success, quoted[match.Index] || escapes % 2 != 0));
        }
        return found.GroupBy(mention => mention.Target, StringComparer.OrdinalIgnoreCase)
            .Select(group => new InboxGitHubMention(group.Key, group.First().IsTeam, group.All(mention => mention.IsQuoted)))
            .ToList();
    }
}
