// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed partial class InboxStore
{
    private const string TeamsWritesKey = "teamsWrites";
    private static readonly TimeSpan TeamsWriteRetention = TimeSpan.FromDays(30);

    /// <summary>The Teams calls the inbox has handed the manager for channel requests, by write ID.</summary>
    public IReadOnlyDictionary<string, InboxTeamsWriteState> TeamsWrites() => Read(connection =>
        ReadRecord<Dictionary<string, InboxTeamsWriteState>>(connection, null, "SELECT value FROM metadata WHERE key = $key;",
            ("$key", TeamsWritesKey)) ?? new Dictionary<string, InboxTeamsWriteState>());

    public void IssueTeamsWrites(IReadOnlyDictionary<string, InboxTeamsWriteState> issued, DateTimeOffset now) =>
        UpdateTeamsWrites(writes =>
        {
            foreach (var (id, write) in issued)
            {
                var previous = writes.GetValueOrDefault(id) ?? write;
                writes[id] = previous with { IssuedAt = now, Issues = previous.Issues + 1 };
            }
        }, now);

    /// <summary>Records the manager's result for a call it was handed. Returns null for a call the inbox never handed out.</summary>
    public InboxTeamsWriteState? RecordTeamsWrite(string id, bool ok, string? error, DateTimeOffset now)
    {
        InboxTeamsWriteState? recorded = null;
        UpdateTeamsWrites(writes =>
        {
            if (!writes.TryGetValue(id, out var write) || write.DoneAt != null)
            {
                recorded = write;
                return;
            }
            var reason = InboxStoreAuditText.Redact(string.IsNullOrWhiteSpace(error) ? "The call failed." : error.Trim());
            recorded = ok ? write with { DoneAt = now, Error = null }
                : write with { Failures = write.Failures + 1, Error = reason.Length > 300 ? reason[..300] + "…" : reason };
            writes[id] = recorded;
        }, now);
        return recorded;
    }

    private void UpdateTeamsWrites(Action<Dictionary<string, InboxTeamsWriteState>> update, DateTimeOffset now) =>
        Write((connection, transaction) =>
        {
            var writes = ReadRecord<Dictionary<string, InboxTeamsWriteState>>(connection, transaction,
                "SELECT value FROM metadata WHERE key = $key;", ("$key", TeamsWritesKey)) ?? [];
            update(writes);
            foreach (var stale in writes.Where(w => (w.Value.DoneAt ?? w.Value.IssuedAt) < now - TeamsWriteRetention)
                .Select(w => w.Key).ToList())
                writes.Remove(stale);
            Execute(connection, transaction, """
                INSERT INTO metadata (key, value) VALUES ($key, $value)
                ON CONFLICT(key) DO UPDATE SET value = excluded.value;
                """, ("$key", TeamsWritesKey), ("$value", InboxJson.Serialize(writes)));
        });
}
