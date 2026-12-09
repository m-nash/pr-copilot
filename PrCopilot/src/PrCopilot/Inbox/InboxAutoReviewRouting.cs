// Licensed under the MIT License.

namespace PrCopilot.Inbox;

/// <summary>Decides, without GitHub calls, whether auto review owns an item and whether the manager must route it first.</summary>
internal static class InboxAutoReviewRouting
{
    private static readonly string[] KnownBots =
    [
        "copilot", "copilot-pull-request-reviewer", "github-actions", "azure-pipelines", "dependabot", "msftbot",
        "microsoft-github-policy-service"
    ];

    public static string SignalId(string itemId) => "auto-review:" + itemId;

    /// <summary>The synthetic signal that records the owed initial review, so it is captured and acknowledged like any other.</summary>
    public static InboxSignal InitialSignal(InboxEvidence evidence, string rule, string target, DateTimeOffset createdAt) => new()
    {
        Id = SignalId(evidence.Id),
        Revision = "initial",
        Kind = InboxSignalKind.AutoReview,
        CreatedAt = createdAt,
        Url = evidence.Url,
        Actor = rule,
        Target = target
    };

    public static bool IsBot(string login, InboxAutoReviewOptions options)
    {
        if (string.IsNullOrWhiteSpace(login))
            return false;
        if (login.EndsWith("[bot]", StringComparison.OrdinalIgnoreCase) || login.StartsWith("app/", StringComparison.OrdinalIgnoreCase))
            return true;
        return KnownBots.Any(bot => InboxAutoReviewRule.SameLogin(bot, login)) || options.IsAutomatedReviewer(login) ||
            options.Rules.SelectMany(rule => rule.Authors).Any(author => InboxAutoReviewRule.SameLogin(author, login));
    }

    // Review requests carry no text to answer; text from a person may need the user's answer before a re-review.
    public static bool NeedsClarification(InboxSignal signal, InboxAutoReviewOptions options) =>
        signal.Kind is InboxSignalKind.PersonalMention or InboxSignalKind.TeamMention or InboxSignalKind.FollowUp
            or InboxSignalKind.Uncertain && !IsBot(signal.Actor, options);

    /// <summary>Where auto review wants the item now, or null when auto review does not own it.</summary>
    public static InboxAutoRoute? Route(InboxItem item, InboxAutoReviewOptions options, DateTimeOffset now)
    {
        if (item.ActiveEngagementId != null || item.IsSnoozed(now) || item.Auto?.Skipped != null)
            return null;
        var rule = options.Match(item.Evidence);
        if (rule == null)
            return null;
        var initial = item.Auto?.InitialDone != true;
        var claimable = item.State switch
        {
            InboxItemState.NeedsTriage or InboxItemState.AutoPending or InboxItemState.AutoClarify => true,
            // Catch-up: an open match that was never auto reviewed, unless it was already handed to the user.
            InboxItemState.Watching or InboxItemState.ShouldAddress or InboxItemState.WaitingExternal => initial && item.Auto?.Parked == null,
            _ => false
        };
        if (!claimable)
            return null;
        var pending = item.PendingSignals.ToList();
        if (!initial && pending.Count == 0)
            return null;
        var released = item.Auto?.ReleasedGeneration ?? 0;
        var clarify = (item.Auto?.Replies != null && released < item.Generation) ||
            pending.Any(signal => signal.Generation > released && NeedsClarification(signal, options));
        return new InboxAutoRoute(rule, clarify ? InboxItemState.AutoClarify : InboxItemState.AutoPending, initial);
    }
}
