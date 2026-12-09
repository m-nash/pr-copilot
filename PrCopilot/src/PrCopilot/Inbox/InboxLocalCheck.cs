// Licensed under the MIT License.

using System.Reflection;
using Microsoft.Data.Sqlite;
using PrCopilot.Services;

namespace PrCopilot.Inbox;

internal static class InboxLocalCheck
{
    public static string Run(string sessionFolder)
    {
        var session = InboxPaths.ValidateSession(sessionFolder);
        return RunInDirectory(Path.Combine(session, "files", "inbox-checks", Guid.NewGuid().ToString("N")));
    }

    internal static string RunInDirectory(string directory)
    {
        var profile = Path.Combine(directory, "profile");
        var account = new InboxAccount("github.com", "1", "local-reviewer");
        var now = DateTimeOffset.UtcNow;
        var evidence = new InboxEvidence
        {
            Id = "local-check-item", Repository = "example/repo", Number = 1, IsPullRequest = false,
            Author = "sample-author", Title = "Synthetic local check", Url = "https://github.com/example/repo/issues/1",
            UpdatedAt = now,
            Signals =
            [
                new InboxSignal
                {
                    Id = "local-check-signal", Revision = "1", Kind = InboxSignalKind.PersonalMention,
                    CreatedAt = now, Url = "https://github.com/example/repo/issues/1#issuecomment-1",
                    Actor = "sample-author", Target = account.Login, Body = "@local-reviewer synthetic local check."
                }
            ]
        };
        using (var store = new InboxStore(profile, account))
            _ = store.UpsertEvidence(evidence, now) ?? throw new InvalidOperationException("The synthetic inbox item was not persisted.");
        using (var reopened = new InboxStore(profile, account))
            if (reopened.GetItem(evidence.Id).PendingSignals.Count() != 1)
                throw new InvalidOperationException("The persisted inbox signal did not survive reopening.");

        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(profile, "queue.db"), Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT sqlite_version()";
        var sqliteVersion = command.ExecuteScalar()?.ToString()
            ?? throw new InvalidOperationException("SQLite did not return its native engine version.");
        var skills = SkillInstaller.Install(Assembly.GetExecutingAssembly(), Path.Combine(directory, "installation"));
        return InboxJson.Serialize(new { directory, sqliteVersion, persistedItems = 1, installedSkills = skills });
    }
}
