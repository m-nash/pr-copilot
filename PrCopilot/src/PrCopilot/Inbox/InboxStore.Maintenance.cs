// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed partial class InboxStore
{
    /// <summary>
    /// One-time maintenance pass over already-persisted items: collapses duplicate mention
    /// bodies and applies the signal body cap retroactively (see InboxSignalBodies), for data
    /// written before that fix existed. Skips items that are already clean.
    /// </summary>
    public IReadOnlyList<InboxSignalCleanupResult> DeduplicateSignalBodies() => Write((connection, transaction) =>
    {
        var results = new List<InboxSignalCleanupResult>();
        foreach (var item in ReadRecords<InboxItem>(connection, transaction, "SELECT data FROM items ORDER BY id;"))
        {
            var before = InboxJson.Serialize(item);
            var updated = item with
            {
                Signals = InboxSignalBodies.Deduplicate(item.Signals),
                Evidence = item.Evidence with { Signals = InboxSignalBodies.Deduplicate(item.Evidence.Signals) }
            };
            var after = InboxJson.Serialize(updated);
            if (after == before)
                continue;
            updated = updated with { Version = checked(item.Version + 1) };
            SaveItem(connection, transaction, updated, item.Version);
            results.Add(new InboxSignalCleanupResult(item.Id, before.Length, InboxJson.Serialize(updated).Length));
        }
        return results;
    });

    /// <summary>
    /// SQLite reuses freed pages internally but doesn't shrink the file on disk until VACUUM
    /// runs; call this once after DeduplicateSignalBodies to actually reclaim the space.
    /// </summary>
    public void Vacuum() => Read(connection =>
    {
        Execute(connection, null, "VACUUM;");
        return true;
    });

    /// <summary>
    /// Records which evidence builder version the queue is being maintained with. Returns when that
    /// version took over, so items last refreshed earlier can be rebuilt before they are triaged.
    /// </summary>
    public DateTimeOffset MarkEvidenceBuilder(int version, DateTimeOffset now) => Write((connection, transaction) =>
    {
        var stored = ReadRecord<InboxEvidenceBuilderMark>(connection, transaction,
            "SELECT value FROM metadata WHERE key = 'evidence_builder';");
        if (stored?.Version == version)
            return stored.Since;
        Execute(connection, transaction, """
            INSERT INTO metadata (key, value) VALUES ('evidence_builder', $value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """, ("$value", InboxJson.Serialize(new InboxEvidenceBuilderMark(version, now))));
        return now;
    });

    /// <summary>Reads the account identity already stored at a profile, without the mismatch guard the full constructor applies.</summary>
    public static InboxAccount ReadStoredAccount(string profileDirectory)
    {
        var fullPath = FullPath(profileDirectory);
        var dbPath = Path.Combine(fullPath, "queue.db");
        if (!File.Exists(dbPath))
            throw new FileNotFoundException("No inbox database exists at this profile.", dbPath);
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = dbPath, Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        connection.Open();
        return ReadRecord<InboxAccount>(connection, null, "SELECT value FROM metadata WHERE key = 'account';")
            ?? throw new InvalidOperationException("The inbox database account identity is missing.");
    }
}
