// Licensed under the MIT License.

namespace PrCopilot.Inbox;

/// <summary>The review an auto review worker submits for the manager to validate and post.</summary>
internal sealed record InboxAutoSubmission
{
    public required string SnapshotId { get; init; }
    public required string HeadSha { get; init; }
    public required CoverageReport Coverage { get; init; }
    public List<Comment> Comments { get; init; } = [];
    public List<string> GeneralFindings { get; init; } = [];
    public string Summary { get; init; } = "";

    public List<string> Validate(int maxComments)
    {
        List<string> errors = [];
        if (string.IsNullOrWhiteSpace(SnapshotId))
            errors.Add("snapshotId is required; use the value gh_inbox_auto_context returned.");
        if (string.IsNullOrWhiteSpace(HeadSha))
            errors.Add("headSha is required; use the value gh_inbox_auto_context returned.");
        if (Coverage?.Blockers is null)
            errors.Add("coverage with complete and blockers is required.");
        if (Comments is null || GeneralFindings is null || Comments.Any(c => c is null))
        {
            errors.Add("comments and generalFindings must be lists.");
            return errors;
        }
        if (Comments.Count > maxComments)
            errors.Add($"{Comments.Count} inline comments exceed the limit of {maxComments}; keep the most important ones.");
        for (var i = 0; i < Comments.Count; i++)
        {
            var comment = Comments[i];
            if (string.IsNullOrWhiteSpace(comment.Path))
                errors.Add($"comments[{i}].path is required.");
            if (comment.Line < 1 || comment.StartLine is < 1 || comment.StartLine > comment.Line)
                errors.Add($"comments[{i}] needs line >= 1 and, for a range, 1 <= startLine <= line.");
            if (!HasSeverity(comment.Body))
                errors.Add($"comments[{i}].body must start with 🔴, 🟡, or ℹ️.");
            if (comment.Body?.Length > 60000)
                errors.Add($"comments[{i}].body is too long for GitHub.");
        }
        for (var i = 0; i < GeneralFindings.Count; i++)
        {
            if (!HasSeverity(GeneralFindings[i]))
                errors.Add($"generalFindings[{i}] must start with 🔴, 🟡, or ℹ️.");
        }
        return errors;
    }

    public static bool HasSeverity(string? text)
    {
        var trimmed = text?.TrimStart() ?? "";
        return trimmed.StartsWith("🔴", StringComparison.Ordinal) || trimmed.StartsWith("🟡", StringComparison.Ordinal) ||
            trimmed.StartsWith("ℹ", StringComparison.Ordinal);
    }

    internal sealed record CoverageReport
    {
        public bool Complete { get; init; }
        public List<string> Blockers { get; init; } = [];
    }

    internal sealed record Comment
    {
        public required string Path { get; init; }
        public required int Line { get; init; }
        public int? StartLine { get; init; }
        public required string Body { get; init; }
    }
}
