// Licensed under the MIT License.

using System.Globalization;
using Microsoft.Data.Sqlite;

namespace PrCopilot.Inbox;

internal sealed partial class InboxStore : IInboxStore
{
    private const int SchemaVersion = 1;
    private readonly object _gate = new();
    private readonly string _connectionString;
    private bool _disposed;

    public InboxStore(string profileDirectory, InboxAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentException.ThrowIfNullOrWhiteSpace(account.Host);
        ArgumentException.ThrowIfNullOrWhiteSpace(account.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(account.Login);
        if (Uri.CheckHostName(account.Host) == UriHostNameType.Unknown)
            throw new ArgumentException("A valid GitHub host is required.", nameof(account));

        ProfileDirectory = FullPath(profileDirectory);
        Account = account;
        Directory.CreateDirectory(ProfileDirectory);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(ProfileDirectory, "queue.db"),
            Mode = SqliteOpenMode.ReadWriteCreate,
            ForeignKeys = true,
            Pooling = false,
            DefaultTimeout = 30
        }.ToString();

        Write(Initialize);
        Read(connection =>
        {
            using var command = Command(connection, null, "PRAGMA journal_mode = WAL;");
            if (!string.Equals(command.ExecuteScalar() as string, "wal", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The inbox database could not enable durable WAL journaling.");
            return true;
        });
    }

    public string ProfileDirectory { get; }
    public InboxAccount Account { get; }

    public IReadOnlyList<InboxItem> ListItems() => Read(connection =>
        ReadRecords<InboxItem>(connection, null, "SELECT data FROM items ORDER BY id;"));

    public InboxItem GetItem(string itemId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);
        return Read(connection => ReadItem(connection, null, itemId));
    }

    public InboxEngagement GetEngagement(string engagementId) => Read(connection =>
        ReadEngagement(connection, null, engagementId));

    public IReadOnlyList<InboxEngagement> ListEngagements() => Read(connection =>
        ReadRecords<InboxEngagement>(connection, null, "SELECT data FROM engagements ORDER BY rowid;"));

    public void EnqueueNotification(InboxNotification notification)
    {
        ValidateNotification(notification);
        Write((connection, transaction) =>
        {
            var revision = NotificationRevision(notification);
            using var known = Command(connection, transaction,
                "SELECT COUNT(*) FROM notifications WHERE thread_id = $id AND revision = $revision;",
                ("$id", notification.ThreadId), ("$revision", revision));
            if ((long)known.ExecuteScalar()! != 0)
                return;

            using var newest = Command(connection, transaction,
                "SELECT MAX(updated_at) FROM notifications WHERE thread_id = $id;", ("$id", notification.ThreadId));
            var latest = newest.ExecuteScalar();
            var isCurrent = latest is DBNull or null || notification.UpdatedAt.UtcTicks >= (long)latest;
            if (isCurrent)
            {
                Execute(connection, transaction, "UPDATE notifications SET pending = 0 WHERE thread_id = $id;",
                    ("$id", notification.ThreadId));
            }
            Execute(connection, transaction, """
                INSERT INTO notifications (thread_id, revision, updated_at, priority, data, pending)
                VALUES ($id, $revision, $updated, $priority, $data, $pending);
                """,
                ("$id", notification.ThreadId), ("$revision", revision), ("$updated", notification.UpdatedAt.UtcTicks),
                ("$priority", notification.Reason is "mention" or "review_requested" or "re_review_requested" ? 0 : 1),
                ("$data", InboxJson.Serialize(notification)), ("$pending", isCurrent ? 1 : 0));
        });
    }

    public IReadOnlyList<InboxNotification> PendingNotifications(DateTimeOffset now, int limit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        return Read(connection => ReadRecords<InboxNotification>(connection, null, """
            SELECT data FROM notifications
            WHERE pending = 1 AND (retry_at IS NULL OR retry_at <= $now)
            ORDER BY priority, updated_at, thread_id
            LIMIT $limit;
            """, ("$now", now.UtcTicks), ("$limit", limit)));
    }

    public void CompleteNotification(InboxNotification notification)
    {
        ValidateNotification(notification);
        Write((connection, transaction) =>
        {
            RequireNotification(connection, transaction, notification);
            Execute(connection, transaction, """
                UPDATE notifications SET pending = 0
                WHERE thread_id = $id AND revision = $revision;
                """, ("$id", notification.ThreadId), ("$revision", NotificationRevision(notification)));
        });
    }

    public void FailNotification(InboxNotification notification, string error, DateTimeOffset retryAt)
    {
        ValidateNotification(notification);
        ArgumentException.ThrowIfNullOrWhiteSpace(error);
        error = InboxStoreAuditText.Redact(error);
        Write((connection, transaction) =>
        {
            RequireNotification(connection, transaction, notification);
            Execute(connection, transaction, """
                UPDATE notifications SET error = $error, retry_at = $retry
                WHERE thread_id = $id AND revision = $revision;
                """, ("$error", error), ("$retry", retryAt.UtcTicks), ("$id", notification.ThreadId),
                ("$revision", NotificationRevision(notification)));
            Audit(connection, transaction, $"notification:{notification.ThreadId}", "notification_failed",
                InboxJson.Serialize(new { error, retryAt, revision = NotificationRevision(notification) }), DateTimeOffset.UtcNow);
        });
    }

    public InboxPollState ReadPollState() => Read(connection =>
        ReadRecord<InboxPollState>(connection, null, "SELECT value FROM metadata WHERE key = 'poll';")
        ?? throw new InvalidOperationException("The inbox poll checkpoint is missing."));

    public void WritePollState(InboxPollState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentOutOfRangeException.ThrowIfNegative(state.ImportedCount);
        ArgumentOutOfRangeException.ThrowIfLessThan(state.PollIntervalSeconds, 1);
        ArgumentException.ThrowIfNullOrWhiteSpace(state.Coverage);
        Write((connection, transaction) =>
        {
            var saved = state with { Error = state.Error == null ? null : InboxStoreAuditText.Redact(state.Error) };
            if (Execute(connection, transaction, "UPDATE metadata SET value = $value WHERE key = 'poll';",
                ("$value", InboxJson.Serialize(saved))) != 1)
                throw new InvalidOperationException("The inbox poll checkpoint is missing.");
        });
    }

    public IReadOnlyList<InboxActionRecord> ListHistory(string? itemId = null, int limit = 100)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        if (itemId != null)
            ArgumentException.ThrowIfNullOrWhiteSpace(itemId);
        return Read(connection =>
        {
            using var command = Command(connection, null, """
                SELECT id, item_id, action, detail, created_at FROM history
                WHERE $item IS NULL OR item_id = $item
                ORDER BY id DESC LIMIT $limit;
                """, ("$item", itemId), ("$limit", limit));
            using var reader = command.ExecuteReader();
            var result = new List<InboxActionRecord>();
            while (reader.Read())
            {
                result.Add(new InboxActionRecord(reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                    InboxStoreAuditText.Redact(reader.GetString(3)),
                    DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture)));
            }
            return result;
        });
    }

    public InboxTriageRecord? LastTriage(string itemId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);
        return Read(connection =>
        {
            using var command = Command(connection, null, """
                SELECT detail, created_at FROM history
                WHERE item_id = $item AND action = 'triage'
                ORDER BY id DESC LIMIT 1;
                """, ("$item", itemId));
            using var reader = command.ExecuteReader();
            if (!reader.Read())
                return null;
            try
            {
                using var detail = System.Text.Json.JsonDocument.Parse(reader.GetString(0));
                var decision = InboxJson.Deserialize<InboxTriageDecision>(detail.RootElement.GetProperty("decision").GetRawText());
                return new InboxTriageRecord(detail.RootElement.GetProperty("generation").GetInt64(), decision,
                    DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture));
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
            {
                return null;
            }
        });
    }

    public void Dispose()
    {
        lock (_gate)
            _disposed = true;
    }

    private void Initialize(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var versionCommand = Command(connection, transaction, "PRAGMA user_version;");
        var version = (long)versionCommand.ExecuteScalar()!;
        if (version is not (0 or SchemaVersion))
            throw new InvalidOperationException($"Unsupported inbox database schema version {version}.");
        if (version == 0)
        {
            using var existing = Command(connection, transaction,
                "SELECT COUNT(*) FROM sqlite_schema WHERE name NOT LIKE 'sqlite_%';");
            if ((long)existing.ExecuteScalar()! != 0)
                throw new InvalidOperationException("An unversioned, nonempty inbox database cannot be initialized.");

            Execute(connection, transaction, """
                CREATE TABLE metadata (key TEXT PRIMARY KEY NOT NULL, value TEXT NOT NULL);
                CREATE TABLE items (
                    id TEXT PRIMARY KEY NOT NULL,
                    version INTEGER NOT NULL CHECK (version > 0),
                    fingerprint TEXT NOT NULL,
                    data TEXT NOT NULL
                );
                CREATE TABLE engagements (
                    id TEXT PRIMARY KEY COLLATE NOCASE NOT NULL,
                    item_id TEXT NOT NULL REFERENCES items(id),
                    worker_id TEXT COLLATE NOCASE NOT NULL UNIQUE,
                    unfinished INTEGER NOT NULL CHECK (unfinished IN (0, 1)),
                    data TEXT NOT NULL
                );
                CREATE UNIQUE INDEX one_unfinished_engagement ON engagements(item_id) WHERE unfinished = 1;
                CREATE TABLE reports (
                    engagement_id TEXT COLLATE NOCASE NOT NULL REFERENCES engagements(id),
                    sequence INTEGER NOT NULL CHECK (sequence > 0),
                    accepted INTEGER NOT NULL CHECK (accepted IN (0, 1)),
                    data TEXT NOT NULL,
                    PRIMARY KEY (engagement_id, sequence)
                );
                CREATE TABLE notifications (
                    thread_id TEXT NOT NULL,
                    revision TEXT NOT NULL,
                    updated_at INTEGER NOT NULL,
                    priority INTEGER NOT NULL,
                    data TEXT NOT NULL,
                    pending INTEGER NOT NULL CHECK (pending IN (0, 1)),
                    retry_at INTEGER,
                    error TEXT,
                    PRIMARY KEY (thread_id, revision)
                );
                CREATE UNIQUE INDEX one_pending_notification ON notifications(thread_id) WHERE pending = 1;
                CREATE INDEX notification_retry ON notifications(pending, retry_at, priority, updated_at);
                CREATE TABLE history (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    item_id TEXT NOT NULL,
                    action TEXT NOT NULL,
                    detail TEXT NOT NULL,
                    created_at TEXT NOT NULL
                );
                CREATE INDEX item_history ON history(item_id, id DESC);
                PRAGMA user_version = 1;
                """);
            Execute(connection, transaction, "INSERT INTO metadata (key, value) VALUES ('account', $account), ('poll', $poll);",
                ("$account", InboxJson.Serialize(Account)), ("$poll", InboxJson.Serialize(new InboxPollState())));
        }

        var stored = ReadRecord<InboxAccount>(connection, transaction, "SELECT value FROM metadata WHERE key = 'account';")
            ?? throw new InvalidOperationException("The inbox database account identity is missing.");
        if (!string.Equals(stored.Host, Account.Host, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(stored.Id, Account.Id, StringComparison.Ordinal))
            throw new InvalidOperationException("This inbox database belongs to a different GitHub host or account.");

        foreach (var sql in new[]
        {
            "SELECT id, version, fingerprint, data FROM items LIMIT 0;",
            "SELECT id, item_id, worker_id, unfinished, data FROM engagements LIMIT 0;",
            "SELECT engagement_id, sequence, accepted, data FROM reports LIMIT 0;",
            "SELECT thread_id, revision, updated_at, priority, data, pending, retry_at, error FROM notifications LIMIT 0;",
            "SELECT id, item_id, action, detail, created_at FROM history LIMIT 0;"
        })
        {
            using var command = Command(connection, transaction, sql);
            using var reader = command.ExecuteReader();
        }
        using var indexes = Command(connection, transaction, """
            SELECT COUNT(*) FROM sqlite_schema
            WHERE type = 'index' AND name IN ('one_unfinished_engagement', 'one_pending_notification');
            """);
        if ((long)indexes.ExecuteScalar()! != 2)
            throw new InvalidOperationException("The inbox database is missing required uniqueness constraints.");
        _ = ReadRecord<InboxPollState>(connection, transaction, "SELECT value FROM metadata WHERE key = 'poll';")
            ?? throw new InvalidOperationException("The inbox poll checkpoint is missing.");
        if (stored != Account)
        {
            Execute(connection, transaction, "UPDATE metadata SET value = $account WHERE key = 'account';",
                ("$account", InboxJson.Serialize(Account)));
        }
    }

    private T Read<T>(Func<SqliteConnection, T> read)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var connection = new SqliteConnection(_connectionString);
            connection.Open();
            return read(connection);
        }
    }

    private T Write<T>(Func<SqliteConnection, SqliteTransaction, T> write) => Read(connection =>
    {
        Execute(connection, null, "PRAGMA synchronous = FULL;");
        using var transaction = connection.BeginTransaction(deferred: false);
        var result = write(connection, transaction);
        transaction.Commit();
        return result;
    });

    private void Write(Action<SqliteConnection, SqliteTransaction> write) => Write((connection, transaction) =>
    {
        write(connection, transaction);
        return true;
    });

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static int Execute(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        using var command = Command(connection, transaction, sql, parameters);
        return command.ExecuteNonQuery();
    }

    private static T? ReadRecord<T>(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Name, object? Value)[] parameters) where T : class
    {
        using var command = Command(connection, transaction, sql, parameters);
        return command.ExecuteScalar() is string json ? InboxJson.Deserialize<T>(json) : null;
    }

    private static List<T> ReadRecords<T>(SqliteConnection connection, SqliteTransaction? transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        using var command = Command(connection, transaction, sql, parameters);
        using var reader = command.ExecuteReader();
        var records = new List<T>();
        while (reader.Read())
            records.Add(InboxJson.Deserialize<T>(reader.GetString(0)));
        return records;
    }

    private static InboxItem ReadItem(SqliteConnection connection, SqliteTransaction? transaction, string itemId) =>
        ReadRecord<InboxItem>(connection, transaction, "SELECT data FROM items WHERE id = $id;", ("$id", itemId))
        ?? throw new KeyNotFoundException($"Inbox item '{itemId}' was not found.");

    private static InboxEngagement ReadEngagement(SqliteConnection connection, SqliteTransaction? transaction, string id) =>
        ReadRecord<InboxEngagement>(connection, transaction, "SELECT data FROM engagements WHERE id = $id;", ("$id", Uuid(id)))
        ?? throw new KeyNotFoundException($"Inbox engagement '{id}' was not found.");

    private static InboxEngagement? Unfinished(SqliteConnection connection, SqliteTransaction transaction, string itemId) =>
        ReadRecord<InboxEngagement>(connection, transaction,
            "SELECT data FROM engagements WHERE item_id = $item AND unfinished = 1;", ("$item", itemId));

    private static void SaveItem(SqliteConnection connection, SqliteTransaction transaction, InboxItem item, long oldVersion)
    {
        if (Execute(connection, transaction, """
            UPDATE items SET version = $version, fingerprint = $fingerprint, data = $data
            WHERE id = $id AND version = $old;
            """, ("$version", item.Version), ("$fingerprint", item.Evidence.Fingerprint()),
            ("$data", InboxJson.Serialize(item)), ("$id", item.Id), ("$old", oldVersion)) != 1)
            throw new InvalidOperationException("The inbox item changed. Reload it before applying this action.");
    }

    private static void SaveEngagement(SqliteConnection connection, SqliteTransaction transaction, InboxEngagement job)
    {
        if (Execute(connection, transaction, "UPDATE engagements SET unfinished = $unfinished, data = $data WHERE id = $id;",
            ("$unfinished", job.IsUnfinished ? 1 : 0), ("$data", InboxJson.Serialize(job)), ("$id", Uuid(job.Id))) != 1)
            throw new InvalidOperationException("The inbox engagement is missing.");
    }

    private static void Audit(SqliteConnection connection, SqliteTransaction transaction, string itemId,
        string action, string detail, DateTimeOffset now) =>
        Execute(connection, transaction, """
            INSERT INTO history (item_id, action, detail, created_at) VALUES ($item, $action, $detail, $now);
            """, ("$item", itemId), ("$action", action), ("$detail", InboxStoreAuditText.Redact(detail)),
            ("$now", now.ToString("O", CultureInfo.InvariantCulture)));

    private static void RequireVersion(InboxItem item, long expectedVersion)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(expectedVersion, 1);
        if (item.Version != expectedVersion)
            throw new InvalidOperationException("The inbox item changed. Reload it before applying this action.");
    }

    private static void ValidateNotification(InboxNotification notification)
    {
        ArgumentNullException.ThrowIfNull(notification);
        ArgumentException.ThrowIfNullOrWhiteSpace(notification.ThreadId);
        ArgumentException.ThrowIfNullOrWhiteSpace(notification.Repository);
        ArgumentException.ThrowIfNullOrWhiteSpace(notification.SubjectType);
        ArgumentException.ThrowIfNullOrWhiteSpace(notification.Reason);
        ValidateUrl(notification.SubjectApiUrl);
    }

    private static string NotificationRevision(InboxNotification notification) => InboxJson.Hash(InboxJson.Serialize(new
    {
        notification.ThreadId, notification.Repository, notification.SubjectApiUrl, notification.SubjectType,
        UpdatedAt = notification.UpdatedAt.UtcTicks, notification.Reason
    }));

    private static void RequireNotification(SqliteConnection connection, SqliteTransaction transaction, InboxNotification notification)
    {
        using var command = Command(connection, transaction,
            "SELECT COUNT(*) FROM notifications WHERE thread_id = $id AND revision = $revision;",
            ("$id", notification.ThreadId), ("$revision", NotificationRevision(notification)));
        if ((long)command.ExecuteScalar()! != 1)
            throw new KeyNotFoundException("The notification revision has not been durably enqueued.");
    }

    private static string FullPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Path.IsPathFullyQualified(path))
            throw new ArgumentException("An absolute path is required.", nameof(path));
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    private static string Uuid(string value)
    {
        if (!Guid.TryParse(value, out var id) || id == Guid.Empty)
            throw new ArgumentException("A nonempty UUID is required.", nameof(value));
        return id.ToString("D");
    }

    private static void ValidateUrl(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            !string.IsNullOrEmpty(uri.UserInfo))
            throw new ArgumentException("An absolute HTTP(S) evidence URL without credentials is required.", nameof(value));
    }

    private static void Meaningful(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (!value.Any(char.IsLetterOrDigit))
            throw new ArgumentException("An explanation must contain meaningful text.", nameof(value));
    }
}
