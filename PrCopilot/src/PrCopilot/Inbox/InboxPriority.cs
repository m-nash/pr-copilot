// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal static class InboxPriority
{
    public static int Tier(InboxItem item)
    {
        if (item.PinOrder.HasValue)
            return 0;
        if (item.PendingSignals.Any(s => s.Kind is InboxSignalKind.PersonalMention or InboxSignalKind.ReReviewRequest))
            return 1;
        if (item.Decision?.Recommendation == InboxRecommendation.ShouldAddress ||
            item.PendingSignals.Any(s => s.Kind == InboxSignalKind.ReviewRequest && s.AsCodeOwner == false &&
                !string.IsNullOrWhiteSpace(s.Target) && !s.Target.Contains('/')))
            return 2;
        return 3;
    }

    public static bool IsPersonal(InboxSignal signal) =>
        signal.Kind is InboxSignalKind.PersonalMention or InboxSignalKind.ReReviewRequest;

    public static DateTimeOffset WaitingSince(InboxItem item) =>
        item.PendingSignals.Select(s => s.CreatedAt).DefaultIfEmpty(item.FirstSeenAt).Min();

    public static List<InboxItem> Order(IEnumerable<InboxItem> items, DateTimeOffset now) =>
        items.OrderBy(i => i.IsSnoozed(now))
            .ThenBy(Tier)
            .ThenBy(i => i.PinOrder ?? int.MaxValue)
            .ThenByDescending(i => i.Decision?.Urgent == true)
            .ThenBy(WaitingSince)
            .ThenBy(i => i.Id, StringComparer.Ordinal)
            .ToList();
}
