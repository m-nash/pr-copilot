// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxEvidence
{
    public required string Id { get; init; }
    public required string Repository { get; init; }
    public required int Number { get; init; }
    public required bool IsPullRequest { get; init; }
    public required string Author { get; init; }
    public required string Title { get; init; }
    public required string Url { get; init; }
    public required DateTimeOffset UpdatedAt { get; init; }
    public string Body { get; init; } = "";
    public string State { get; init; } = "open";
    public string? HeadSha { get; init; }
    public List<InboxSignal> Signals { get; init; } = [];
    public List<InboxReviewReference> Reviews { get; init; } = [];
    public List<string> ContextNotes { get; init; } = [];
    public bool IsComplete { get; init; } = true;

    public string Fingerprint() => InboxJson.Hash(InboxJson.Serialize(new
    {
        Id, Repository, Number, IsPullRequest, Author, Title, Body, State, HeadSha, IsComplete,
        Signals = Signals.OrderBy(s => s.Key, StringComparer.Ordinal),
        Reviews = Reviews.OrderBy(r => r.Id, StringComparer.Ordinal),
        ContextNotes
    }));
}
