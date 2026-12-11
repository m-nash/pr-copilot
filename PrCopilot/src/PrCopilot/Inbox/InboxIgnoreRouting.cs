// Licensed under the MIT License.

namespace PrCopilot.Inbox;

/// <summary>Decides, without GitHub calls, which ignore rule will handle an item, if any.</summary>
internal static class InboxIgnoreRouting
{
    /// <summary>The ignore rule that will handle the item, or null when the user should see it.</summary>
    public static InboxRule? Match(InboxItem item, IReadOnlyList<InboxRule> rules, InboxAutoReviewOptions auto, DateTimeOffset now)
    {
        if (item.State is not (InboxItemState.NeedsTriage or InboxItemState.Watching) || item.ActiveEngagementId != null ||
            item.PinOrder != null || item.IsSnoozed(now))
            return null;
        var evidence = item.Evidence;
        if (!evidence.IsPullRequest || evidence.State != "open")
            return null;
        var rule = rules.FirstOrDefault(rule => rule.Action == InboxRule.IgnoreAction &&
            rule.Matches(evidence.Repository, evidence.Author, evidence.Title));
        if (rule == null || item.Signals.Any(signal => signal.IsActive && IsPersonAsking(signal, rule, auto)))
            return null;
        // A check that failed at this head stays failed until the pull request changes.
        return item.RuleCheck is { } check && check.Rule == rule.Name && check.HeadSha == evidence.HeadSha ? null : rule;
    }

    // Someone deliberately asking the user, here or in a watched channel, outranks any rule; requests the rule's own bot makes do not.
    private static bool IsPersonAsking(InboxSignal signal, InboxRule rule, InboxAutoReviewOptions auto) =>
        signal.Kind == InboxSignalKind.ChannelRequest ||
        signal.Kind is InboxSignalKind.PersonalMention or InboxSignalKind.ReviewRequest or InboxSignalKind.ReReviewRequest &&
        !string.IsNullOrWhiteSpace(signal.Actor) && !InboxAutoReviewRouting.IsBot(signal.Actor, auto) &&
        !rule.Authors.Any(author => InboxRule.SameLogin(author, signal.Actor));
}
