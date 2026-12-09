// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxQueueRow
{
    public required string Id { get; init; }
    public required long Version { get; init; }
    public required string Repository { get; init; }
    public required int Number { get; init; }
    public required bool IsPullRequest { get; init; }
    public required string Title { get; init; }
    public required string Url { get; init; }
    public required InboxItemState State { get; init; }
    public required int PriorityTier { get; init; }
    public required DateTimeOffset WaitingSince { get; init; }
    public int? PinOrder { get; init; }
    public DateTimeOffset? SnoozedUntil { get; init; }
    public InboxRecommendation? Recommendation { get; init; }
    public string? Summary { get; init; }
    public List<string> Reasons { get; init; } = [];
    public string? LastError { get; init; }
    public string? ActiveEngagementId { get; init; }
    public int PendingSignalCount { get; init; }

    public static InboxQueueRow FromItem(InboxItem item) => new()
    {
        Id = item.Id,
        Version = item.Version,
        Repository = item.Evidence.Repository,
        Number = item.Evidence.Number,
        IsPullRequest = item.Evidence.IsPullRequest,
        Title = item.Evidence.Title,
        Url = item.Evidence.Url,
        State = item.State,
        PriorityTier = InboxPriority.Tier(item),
        WaitingSince = InboxPriority.WaitingSince(item),
        PinOrder = item.PinOrder,
        SnoozedUntil = item.SnoozedUntil,
        Recommendation = item.Decision?.Recommendation,
        Summary = item.Decision?.Summary,
        Reasons = item.Decision?.Reasons ?? [],
        LastError = item.LastError,
        ActiveEngagementId = item.ActiveEngagementId,
        PendingSignalCount = item.PendingSignals.Count()
    };
}
