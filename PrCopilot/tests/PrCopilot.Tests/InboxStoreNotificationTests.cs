// Licensed under the MIT License.

using PrCopilot.Inbox;
using static PrCopilot.Tests.InboxStoreTests;

namespace PrCopilot.Tests;

public class InboxStoreNotificationTests
{
    [Fact]
    public void RawNotificationsAndPollCursorSurviveRestartBeforeEnrichment()
    {
        using var workspace = new InboxTestWorkspace();
        var notification = Notification();
        var poll = new InboxPollState
        {
            Watermark = Now, LastAttemptAt = Now, LastSuccessAt = Now.AddMinutes(-1),
            EarliestImportedAt = Now.AddDays(-30), NextAttemptAt = Now.AddMinutes(2), IsCatchingUp = true,
            ImportedCount = 501, LastModified = "a conditional validator", ConditionalUrl = "notifications:all=true",
            PollIntervalSeconds = 120, Error = "Page two is unavailable.", Coverage = "Imported the available first page."
        };
        using (var store = CreateStore(workspace))
        {
            store.EnqueueNotification(notification);
            store.WritePollState(poll);
        }
        using var reopened = CreateStore(workspace);
        Assert.Equal(notification, Assert.Single(reopened.PendingNotifications(Now, 1)));
        Assert.Equal(poll, reopened.ReadPollState());
        Assert.Empty(reopened.ListItems());
    }

    [Fact]
    public void UnchangedNotificationsAndReadFlagChangesDoNotCreateRepeatedWork()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var notification = Notification();
        store.EnqueueNotification(notification);
        store.EnqueueNotification(notification);
        store.EnqueueNotification(notification with { Unread = true });
        Assert.Single(store.PendingNotifications(Now, 10));
        store.CompleteNotification(notification);
        store.EnqueueNotification(notification);
        store.EnqueueNotification(notification with { Unread = true });
        Assert.Empty(store.PendingNotifications(Now, 10));
    }

    [Fact]
    public void CompletingOrFailingOlderRevisionCannotConsumeOrDelayNewerRevision()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var old = Notification();
        var updated = old with { UpdatedAt = Now.AddMinutes(1) };
        store.EnqueueNotification(old);
        store.EnqueueNotification(updated);
        store.CompleteNotification(old);
        store.FailNotification(old, "An older enrichment failed.", Now.AddHours(1));
        Assert.Equal(updated, Assert.Single(store.PendingNotifications(Now, 10)));
        store.CompleteNotification(updated);
        store.EnqueueNotification(old);
        Assert.Empty(store.PendingNotifications(Now, 10));
        Assert.Contains(store.ListHistory(), h => h.Action == "notification_failed" && h.Detail.Contains("older enrichment"));
    }

    [Fact]
    public void OldPageReplayDoesNotReplaceMoreRecentPendingRevision()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var newest = Notification() with { UpdatedAt = Now.AddHours(1) };
        store.EnqueueNotification(newest);
        store.EnqueueNotification(Notification());
        Assert.Equal(newest, Assert.Single(store.PendingNotifications(Now, 100)));
    }

    [Fact]
    public void RetryDeadlineAndErrorsSurviveRestartAndUnchangedPolls()
    {
        using var workspace = new InboxTestWorkspace();
        var notification = Notification();
        using (var store = CreateStore(workspace))
        {
            store.EnqueueNotification(notification);
            store.FailNotification(notification, "Repository access was denied.", Now.AddMinutes(5));
            store.EnqueueNotification(notification);
            Assert.Empty(store.PendingNotifications(Now, 100));
        }
        using var reopened = CreateStore(workspace);
        Assert.Empty(reopened.PendingNotifications(Now.AddMinutes(4), 100));
        Assert.Equal(notification, Assert.Single(reopened.PendingNotifications(Now.AddMinutes(5), 100)));
        Assert.Contains(reopened.ListHistory(), h => h.Detail.Contains("access was denied"));
        reopened.CompleteNotification(notification);
        Assert.Empty(reopened.PendingNotifications(Now.AddHours(1), 100));
        Assert.Contains(reopened.ListHistory(), h => h.Detail.Contains("access was denied"));
    }

    [Fact]
    public void ChangedRevisionIsImmediatelyEligibleDespiteOldRevisionBackoff()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var old = Notification();
        store.EnqueueNotification(old);
        store.FailNotification(old, "Temporary request failure.", Now.AddHours(1));
        var changed = old with { UpdatedAt = Now.AddMinutes(1) };
        store.EnqueueNotification(changed);
        Assert.Equal(changed, Assert.Single(store.PendingNotifications(Now, 100)));
    }

    [Fact]
    public void LateFailureAfterCompletionDoesNotResurrectCompletedWork()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var notification = Notification();
        store.EnqueueNotification(notification);
        store.CompleteNotification(notification);
        store.FailNotification(notification, "A duplicated in-flight request failed late.", Now);
        Assert.Empty(store.PendingNotifications(Now, 100));
    }

    [Fact]
    public void CallerLimitIsRespectedWithoutAnUndocumentedTotalCap()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        for (var i = 0; i < 130; i++)
            store.EnqueueNotification(Notification(i.ToString()) with { Reason = "subscribed" });
        store.EnqueueNotification(Notification("mention") with { Reason = "mention", UpdatedAt = Now.AddDays(1) });
        store.EnqueueNotification(Notification("rereview") with { Reason = "review_requested", UpdatedAt = Now.AddDays(1) });
        var prioritized = store.PendingNotifications(Now, 2);
        Assert.Equal(2, prioritized.Count);
        Assert.All(prioritized, n => Assert.Contains(n.Reason, new[] { "mention", "review_requested" }));
        Assert.Equal(132, store.PendingNotifications(Now, int.MaxValue).Count);
        Assert.Throws<ArgumentOutOfRangeException>(() => store.PendingNotifications(Now, 0));
    }

    [Fact]
    public async Task ConcurrentEnqueueDeduplicatesAtDatabaseBoundary()
    {
        using var workspace = new InboxTestWorkspace();
        using var first = CreateStore(workspace);
        using var second = CreateStore(workspace);
        await Task.WhenAll(Enumerable.Range(0, 12).Select(i => Task.Run(() =>
            (i % 2 == 0 ? first : second).EnqueueNotification(Notification()))));
        Assert.Single(first.PendingNotifications(Now, int.MaxValue));
        using var database = Database(first.ProfileDirectory);
        using var command = database.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM notifications;";
        Assert.Equal(1L, command.ExecuteScalar());
    }

    [Fact]
    public void UnknownRevisionsAndInvalidHealthAreRejectedExplicitly()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        Assert.Throws<KeyNotFoundException>(() => store.CompleteNotification(Notification()));
        Assert.Throws<KeyNotFoundException>(() => store.FailNotification(Notification(), "An error.", Now));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.WritePollState(new InboxPollState { PollIntervalSeconds = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.WritePollState(new InboxPollState { ImportedCount = -1 }));
        Assert.True(store.ReadPollState().IsCatchingUp);
        Assert.Null(store.ReadPollState().Watermark);
    }

    private static InboxNotification Notification(string id = "thread") => new()
    {
        ThreadId = id, Repository = "owner/repo", SubjectApiUrl = "https://api.github.com/repos/owner/repo/pulls/42",
        SubjectType = "PullRequest", UpdatedAt = Now, Reason = "mention", Unread = false
    };
}
