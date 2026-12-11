// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed partial class InboxStore
{
    /// <summary>Moves an item an ignore rule handled to history, with every signal so far acknowledged.</summary>
    public InboxItem IgnoreByRule(string itemId, long expectedVersion, string rule, string note, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rule);
        Meaningful(note);
        return Write((connection, transaction) =>
        {
            var item = ReadItem(connection, transaction, itemId);
            RequireVersion(item, expectedVersion);
            RequireRuleOwnable(item);
            var updated = item with
            {
                Version = checked(item.Version + 1),
                State = InboxItemState.Done,
                AcknowledgedGeneration = item.Generation,
                RuleCheck = null,
                Note = note
            };
            SaveItem(connection, transaction, updated, item.Version);
            Audit(connection, transaction, item.Id, "rule_ignore", InboxJson.Serialize(new { Rule = rule, updated.Generation, Note = note }), now);
            return updated;
        });
    }

    /// <summary>Records why an ignore rule could not vouch for an item and sends it to triage, so the user sees it.</summary>
    public InboxItem RecordRuleCheck(string itemId, long expectedVersion, InboxRuleCheck check, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(check);
        ArgumentException.ThrowIfNullOrWhiteSpace(check.Rule);
        Meaningful(check.Failure);
        return Write((connection, transaction) =>
        {
            var item = ReadItem(connection, transaction, itemId);
            RequireVersion(item, expectedVersion);
            RequireRuleOwnable(item);
            var updated = item with
            {
                Version = checked(item.Version + 1),
                State = InboxItemState.NeedsTriage,
                Decision = null,
                RuleCheck = check
            };
            SaveItem(connection, transaction, updated, item.Version);
            Audit(connection, transaction, item.Id, "rule_check_failed", InboxJson.Serialize(check), now);
            return updated;
        });
    }

    private static void RequireRuleOwnable(InboxItem item)
    {
        if (item.ActiveEngagementId != null || item.State is not (InboxItemState.NeedsTriage or InboxItemState.Watching))
            throw new InvalidOperationException("Rules only act on unengaged items that await triage or are being watched.");
    }
}
