// Licensed under the MIT License.

namespace PrCopilot.Inbox;

/// <summary>GitHub data the auto review dispatcher and broker read or write.</summary>
internal static class InboxAutoReviewData
{
    internal sealed record Actor(string Login, string Type);

    internal sealed record PullRequest
    {
        public required string Viewer { get; init; }
        public required int Number { get; init; }
        public required string Title { get; init; }
        public required string State { get; init; }
        public required bool IsDraft { get; init; }
        public required DateTimeOffset CreatedAt { get; init; }
        public required string HeadSha { get; init; }
        public required string BaseSha { get; init; }
        public required string Url { get; init; }
        public required Actor Author { get; init; }
        public List<Actor> PendingReviewers { get; init; } = [];
        public List<Actor> Reviewers { get; init; } = [];
        /// <summary>More reviews exist than were read, so <see cref="Reviewers"/> may be missing people.</summary>
        public bool ReviewsTruncated { get; init; }
    }

    internal sealed record WorkflowRun(string Name, string Status, string? Conclusion, string Url);

    internal sealed record SearchHit(int Number, string Title, string Author, bool IsDraft, DateTimeOffset CreatedAt, string Url);

    /// <summary>One review, inline review comment, or issue comment, by any author.</summary>
    internal sealed record Entry
    {
        public required string Id { get; init; }
        public required string Kind { get; init; }
        public required string Author { get; init; }
        public required string AuthorType { get; init; }
        public required string Body { get; init; }
        public required string Url { get; init; }
        public required DateTimeOffset CreatedAt { get; init; }
        public required DateTimeOffset UpdatedAt { get; init; }
        public string? ReviewState { get; init; }
        public string? CommitSha { get; init; }
        public string? ThreadId { get; init; }
        public string? Path { get; init; }
        public int? Line { get; init; }
        public int? StartLine { get; init; }
        public bool? IsResolved { get; init; }
        public bool? IsOutdated { get; init; }
        public string? ReplyTo { get; init; }
    }

    internal sealed record Conversation
    {
        public required string Fingerprint { get; init; }
        public List<Entry> Entries { get; init; } = [];
        public List<string> Notes { get; init; } = [];

        public static Conversation Create(List<Entry> entries, List<string> notes) => new()
        {
            Entries = entries.OrderBy(e => e.CreatedAt).ThenBy(e => e.Id, StringComparer.Ordinal).ToList(),
            Notes = notes,
            Fingerprint = InboxJson.Hash(InboxJson.Serialize(entries.OrderBy(e => e.Id, StringComparer.Ordinal)
                .Select(e => new { e.Id, e.UpdatedAt, Body = InboxJson.Hash(e.Body) })))[..32]
        };
    }

    internal sealed record ChangedFile(string Path, string Status, string? Patch, string? Sha = null, string? PreviousPath = null);

    internal sealed record ReviewComment(string Path, int Line, int? StartLine, string Body);

    internal sealed record ReviewPost(string CommitId, string Body, List<ReviewComment> Comments);

    internal sealed record PostedReview(long Id, string Url, string Body, string State, string? CommitId, string? Author);

    internal sealed record PostedComment(long Id, long? ReviewId, string Path, int? Line, int? StartLine, string Body, string Url);
}
