// Licensed under the MIT License.

using System.Globalization;
using System.Text.RegularExpressions;

namespace PrCopilot.Inbox;

/// <summary>
/// Checks inline comment anchors against the pull request diff before posting, because GitHub rejects the whole review
/// when any comment targets a line outside the diff.
/// </summary>
internal static class InboxAutoReviewAnchors
{
    private static readonly Regex Hunk = new(@"\A@@ -\d+(?:,\d+)? \+(\d+)(?:,\d+)? @@", RegexOptions.None, TimeSpan.FromSeconds(1));

    /// <summary>New-file line numbers (added or context lines) of each hunk in a unified diff patch.</summary>
    public static List<HashSet<int>> RightLines(string patch)
    {
        List<HashSet<int>> hunks = [];
        HashSet<int>? current = null;
        var line = 0;
        foreach (var raw in patch.Split('\n'))
        {
            var text = raw.TrimEnd('\r');
            var match = Hunk.Match(text);
            if (match.Success)
            {
                current = [];
                hunks.Add(current);
                line = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
                continue;
            }
            if (current == null || text.Length == 0 || text[0] is '\\' or '-')
                continue;
            current.Add(line++);
        }
        return hunks;
    }

    public static List<string> Validate(IReadOnlyList<InboxAutoSubmission.Comment> comments,
        IReadOnlyList<InboxAutoReviewData.ChangedFile> files)
    {
        var byPath = files.GroupBy(file => file.Path, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        List<string> errors = [];
        for (var i = 0; i < comments.Count; i++)
        {
            var comment = comments[i];
            if (!byPath.TryGetValue(comment.Path, out var file))
            {
                errors.Add($"comments[{i}]: {comment.Path} is not changed in this pull request.");
                continue;
            }
            if (file.Patch == null)
            {
                errors.Add($"comments[{i}]: GitHub shows no diff for {comment.Path} (too large or binary); move this finding to generalFindings.");
                continue;
            }
            var hunk = RightLines(file.Patch).FirstOrDefault(lines => lines.Contains(comment.Line));
            if (hunk == null)
            {
                errors.Add($"comments[{i}]: line {comment.Line} of {comment.Path} is not in the diff; anchor it to a changed or " +
                    "context line, or move it to generalFindings.");
                continue;
            }
            if (comment.StartLine is { } start && start != comment.Line && !hunk.Contains(start))
                errors.Add($"comments[{i}]: startLine {start} and line {comment.Line} must be in the same diff hunk.");
        }
        return errors;
    }
}
