// Licensed under the MIT License.

using Microsoft.Data.Sqlite;

namespace PrCopilot.Inbox;

internal sealed partial class InboxStore
{
    private const string ChannelChecksKey = "channelChecks";
    private const string ChannelCoverageKey = "channelCoverage";

    /// <summary>When the manager last tried to read each channel rule's posts, by rule name.</summary>
    public IReadOnlyDictionary<string, DateTimeOffset> ChannelChecks() => ReadTimes(ChannelChecksKey);

    /// <summary>How far each channel rule's posts are known to be read, by rule name: the next read starts there.</summary>
    public IReadOnlyDictionary<string, DateTimeOffset> ChannelCoverage() => ReadTimes(ChannelCoverageKey);

    public void RecordChannelCheck(string rule, DateTimeOffset at, DateTimeOffset? coveredThrough)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rule);
        Write((connection, transaction) =>
        {
            WriteTime(connection, transaction, ChannelChecksKey, rule, at);
            if (coveredThrough is { } covered)
                WriteTime(connection, transaction, ChannelCoverageKey, rule, covered);
        });
    }

    private IReadOnlyDictionary<string, DateTimeOffset> ReadTimes(string key) => Read(connection =>
        ReadRecord<Dictionary<string, DateTimeOffset>>(connection, null, "SELECT value FROM metadata WHERE key = $key;",
            ("$key", key)) ?? new Dictionary<string, DateTimeOffset>());

    private void WriteTime(SqliteConnection connection, SqliteTransaction transaction, string key, string rule, DateTimeOffset at)
    {
        var times = ReadRecord<Dictionary<string, DateTimeOffset>>(connection, transaction,
            "SELECT value FROM metadata WHERE key = $key;", ("$key", key)) ?? [];
        times[rule] = at;
        Execute(connection, transaction, """
            INSERT INTO metadata (key, value) VALUES ($key, $value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """, ("$key", key), ("$value", InboxJson.Serialize(times)));
    }

    /// <summary>
    /// Withdraws a rule's pending channel requests, for example when the user already reviewed the pull request, and hands the
    /// item back. Other rules' requests and later requests still count, unlike an auto review skip.
    /// </summary>
    public InboxItem DeclineChannelRequest(string itemId, long expectedVersion, string rule, string reason, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rule);
        Meaningful(reason);
        return Write((connection, transaction) =>
        {
            var item = ReadItem(connection, transaction, itemId);
            RequireVersion(item, expectedVersion);
            if (item.ActiveEngagementId != null)
                throw new InvalidOperationException("An item with an unfinished engagement cannot decline a channel request.");
            var signals = item.Signals.Select(s => s.IsActive && s.Generation > item.AcknowledgedGeneration &&
                (s.Kind == InboxSignalKind.ChannelRequest && string.Equals(s.Target, rule, StringComparison.OrdinalIgnoreCase) ||
                    s.Kind == InboxSignalKind.AutoReview && string.Equals(s.Actor, rule, StringComparison.OrdinalIgnoreCase))
                ? s with { IsActive = false } : s).ToList();
            var withdrawn = item with { Signals = signals };
            var restored = item.State is InboxItemState.AutoPending or InboxItemState.AutoClarify ? RestoreAutoState(withdrawn) : item.State;
            var updated = withdrawn with
            {
                Version = checked(item.Version + 1),
                State = restored == InboxItemState.NeedsTriage && !withdrawn.PendingSignals.Any() ? InboxItemState.Watching : restored,
                Auto = item.Auto is { } auto ? auto with { PriorState = null } : null,
                Note = reason
            };
            SaveItem(connection, transaction, updated, item.Version);
            Audit(connection, transaction, item.Id, "channel_decline", reason, now);
            return updated;
        });
    }
}
