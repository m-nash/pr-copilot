// Licensed under the MIT License.

using PrCopilot.Inbox;
using PrCopilot.Viewer;

namespace PrCopilot.Tests;

public class InboxViewerModelTests
{
    internal static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-09-10T22:00:00Z");

    [Fact]
    public void SelectionSurvivesServerReorderWithoutResortingTheRows()
    {
        var model = Loaded(Row("first"), Row("selected", version: 7), Row("third"));
        Assert.True(model.SelectIndex(1));

        Assert.True(model.ApplySnapshot(Response(Row("third"), Row("first"), Row("selected", version: 8)), model.QueryRevision));

        Assert.Equal(["third", "first", "selected"], model.Rows.Select(row => row.Id));
        Assert.Equal("selected", model.SelectedId);
        Assert.Equal(2, model.SelectedIndex);
        Assert.Equal(8, model.CaptureSelection()!.Version);
    }

    [Fact]
    public void RemovingTheSelectedItemDoesNotSelectItsReplacement()
    {
        var model = Loaded(Row("first"), Row("removed"));
        model.SelectIndex(1);
        var captured = model.CaptureSelection()!;

        model.ApplySnapshot(Response(Row("first"), Row("replacement")), model.QueryRevision);

        Assert.Null(model.SelectedId);
        Assert.Equal(-1, model.SelectedIndex);
        Assert.Null(model.CaptureSelection());
        Assert.Equal("removed", InboxViewerModel.QueueRequest(captured, InboxQueueOperation.Unpin).Command!.ItemId);
    }

    [Fact]
    public void CapturedVersionIsNotReplacedByALiveRefresh()
    {
        var model = Loaded(Row("first"), Row("selected", version: 13));
        model.SelectIndex(1);
        var captured = model.CaptureSelection()!;
        model.ApplySnapshot(Response(Row("selected", version: 14), Row("first")), model.QueryRevision);

        var command = InboxViewerModel.QueueRequest(captured, InboxQueueOperation.Pin, pinOrder: 4);
        var engage = InboxViewerModel.EngageRequest(captured, userApproved: true, "Inspect this exact item");

        Assert.Equal("selected", command.Command!.ItemId);
        Assert.Equal(13, command.Command.ExpectedVersion);
        Assert.Equal(13, engage.ExpectedVersion);
        Assert.Equal("selected", engage.ItemId);
        Assert.Equal(14, model.CaptureSelection()!.Version);
    }

    [Fact]
    public void AnyNonTopItemCanBeExplicitlyEngaged()
    {
        var model = Loaded(Row("top"), Row("middle"), Row("chosen", version: 9));
        model.SelectIndex(2);

        var request = InboxViewerModel.EngageRequest(model.CaptureSelection()!, userApproved: true);

        Assert.Equal(InboxRpcOperation.Engage, request.Operation);
        Assert.Equal("chosen", request.ItemId);
        Assert.Equal(9, request.ExpectedVersion);
        Assert.True(request.UserApproved);
    }

    [Fact]
    public void ChangingPageClearsSelectionAndRejectsLateSnapshots()
    {
        var model = new InboxViewerModel();
        model.SetFilter("all", null, 2);
        var firstRevision = model.QueryRevision;
        model.ApplySnapshot(new InboxRpcResponse { Success = true, Snapshot = Snapshot(Row("one"), Row("two")) with { TotalCount = 4 } }, firstRevision);
        model.SelectIndex(1);
        Assert.True(model.CanNextPage);

        Assert.True(model.GoToPage(2));
        Assert.Equal(2, model.SnapshotRequest().Query!.Offset);
        Assert.False(model.SelectIndex(1));
        Assert.Null(model.CaptureSelection());
        Assert.False(model.ApplySnapshot(Response(Row("one"), Row("two")), firstRevision));
        Assert.False(model.IsCurrentPage);
        Assert.True(model.ApplySnapshot(new InboxRpcResponse
        {
            Success = true,
            Snapshot = Snapshot(Row("three"), Row("four")) with { Offset = 2, TotalCount = 4 }
        }, model.QueryRevision));

        Assert.Null(model.CaptureSelection());
        Assert.True(model.CanPreviousPage);
        Assert.False(model.CanNextPage);
        model.SelectIndex(1);
        Assert.Equal("four", model.CaptureSelection()!.Id);
    }

    [Theory]
    [InlineData("all")]
    [InlineData("ready")]
    [InlineData("triage")]
    [InlineData("active")]
    [InlineData("watch")]
    [InlineData("history")]
    [InlineData("snoozed")]
    public void EveryServerViewAndSearchIsSentWithPaging(string view)
    {
        var model = Loaded(Row("old"));
        model.SelectIndex(0);
        model.SetFilter(view, "  owner/repo #42  ", 17);
        model.GoToPage(4);

        var request = model.SnapshotRequest();

        Assert.Equal(InboxRpcOperation.Snapshot, request.Operation);
        Assert.Equal(view, request.Query!.View);
        Assert.Equal("owner/repo #42", request.Query.Search);
        Assert.Equal(51, request.Query.Offset);
        Assert.Equal(17, request.Query.Limit);
        Assert.False(request.UserApproved);
        Assert.Null(model.CaptureSelection());
        model.SetFilter(view, "changed", 23);
        Assert.Equal(0, model.Query.Offset);
    }

    [Fact]
    public void IdenticalNormalizedQueryDoesNotLoseSelection()
    {
        var model = Loaded(Row("chosen"));
        model.SelectIndex(0);
        var revision = model.QueryRevision;
        Assert.False(model.SetFilter("all", "   ", 100));
        Assert.Equal(revision, model.QueryRevision);
        Assert.Equal("chosen", model.CaptureSelection()!.Id);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(2)]
    [InlineData(int.MaxValue)]
    public void InvalidRowIndexNeverCapturesADifferentItem(int index)
    {
        var model = Loaded(Row("one"), Row("two"));
        model.SelectIndex(0);
        Assert.False(model.SelectIndex(index));
        Assert.Null(model.CaptureSelection());
    }

    [Fact]
    public void QueryValidationDoesNotDiscardTheDisplayedState()
    {
        var model = Loaded(Row("selected"));
        model.SelectIndex(0);
        Assert.Throws<ArgumentException>(() => model.SetFilter("invented", null, 100));
        Assert.Throws<ArgumentOutOfRangeException>(() => model.SetFilter("all", null, 501));
        Assert.Throws<ArgumentOutOfRangeException>(() => model.SetFilter("all", null, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => model.GoToPage(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => model.GoToPage(int.MaxValue));
        Assert.Equal("selected", model.SelectedId);
    }

    [Fact]
    public void EmptyLastPageCanReturnToFirstPageWithoutImplicitSelection()
    {
        var model = new InboxViewerModel();
        model.SetQuery(new InboxQuery { Offset = 100, Limit = 100 });
        Assert.True(model.ApplySnapshot(new InboxRpcResponse
        {
            Success = true,
            Snapshot = Snapshot() with { TotalCount = 1, Offset = 100 }
        }, model.QueryRevision));
        Assert.True(model.CanPreviousPage);
        Assert.False(model.CanNextPage);
        Assert.Empty(model.Rows);
        model.GoToPage(1);
        model.ApplySnapshot(Response(Row("remaining")), model.QueryRevision);
        Assert.Null(model.CaptureSelection());
    }

    [Fact]
    public void DisconnectedAndRejectedSnapshotsRetainTheLastRowsAndSelection()
    {
        var model = Loaded(Row("chosen"));
        model.SelectIndex(0);
        var snapshot = model.Snapshot;

        model.MarkDisconnected("Pipe unavailable");
        Assert.Same(snapshot, model.Snapshot);
        Assert.Equal("chosen", model.CaptureSelection()!.Id);
        Assert.False(model.IsConnected);
        Assert.True(model.IsStale);

        Assert.False(model.ApplySnapshot(new InboxRpcResponse { Error = "Authentication unavailable" }, model.QueryRevision));
        Assert.Same(snapshot, model.Snapshot);
        Assert.True(model.IsConnected);
        Assert.True(model.IsStale);
        Assert.Equal("Authentication unavailable", model.SnapshotError);

        Assert.True(model.ApplySnapshot(Response(Row("chosen")), model.QueryRevision));
        Assert.False(model.IsStale);
        Assert.Null(model.SnapshotError);
    }

    [Fact]
    public void InvalidAndMissingSnapshotsAreErrorsNotAnEmptySuccess()
    {
        var model = Loaded(Row("retained"));
        var snapshot = model.Snapshot;
        Assert.False(model.ApplySnapshot(new InboxRpcResponse { Success = true }, model.QueryRevision));
        Assert.True(model.IsStale);
        Assert.False(model.ApplySnapshot(Response(Row("duplicate"), Row("duplicate")), model.QueryRevision));
        Assert.False(model.ApplySnapshot(new InboxRpcResponse
        {
            Success = true, Snapshot = Snapshot(Row("wrong-offset")) with { Offset = 1 }
        }, model.QueryRevision));
        Assert.False(model.ApplySnapshot(Response(Row("invalid-version", version: 0)), model.QueryRevision));
        Assert.Same(snapshot, model.Snapshot);
        Assert.Equal("retained", Assert.Single(model.Rows).Id);
    }

    [Fact]
    public void OldQueryErrorsCannotReplaceTheCurrentSnapshotsHealth()
    {
        var model = Loaded(Row("old"));
        var revision = model.QueryRevision;
        model.SetFilter("history", null, 100);
        model.ApplySnapshot(Response(Row("new")), model.QueryRevision);

        Assert.False(model.ApplySnapshot(new InboxRpcResponse { Error = "old request failed" }, revision));
        Assert.False(model.IsStale);
        Assert.Null(model.SnapshotError);
        Assert.Equal("new", Assert.Single(model.Rows).Id);
    }

    [Fact]
    public void StaleActionErrorRemainsVisibleAfterSuccessfulSnapshotRefresh()
    {
        var model = Loaded(Row("chosen", version: 5));
        model.SelectIndex(0);
        var request = InboxViewerModel.QueueRequest(model.CaptureSelection()!, InboxQueueOperation.Unpin);
        model.RecordActionResponse(request, new InboxRpcResponse { Error = "Stale version: expected 5, current 6." });

        var refresh = model.SnapshotRequest();
        model.ApplySnapshot(Response(Row("chosen", version: 6)), model.QueryRevision);

        Assert.Contains("Stale version", model.Notice);
        Assert.Contains("not retried", model.Notice);
        Assert.Equal(InboxRpcOperation.Snapshot, refresh.Operation);
        Assert.Equal(5, request.Command!.ExpectedVersion);
        Assert.Equal(6, model.CaptureSelection()!.Version);
    }

    [Fact]
    public void RefreshAcknowledgmentDoesNotReplaceTheSelectedFilteredPageWithTheDefaultSnapshot()
    {
        var model = new InboxViewerModel();
        model.SetFilter("snoozed", "selected", 25);
        model.ApplySnapshot(Response(Row("selected")), model.QueryRevision);
        model.SelectIndex(0);
        model.RecordActionResponse(new InboxRpcRequest { Operation = InboxRpcOperation.Refresh }, Response(Row("default-all")));

        Assert.Equal("snoozed", model.SnapshotRequest().Query!.View);
        Assert.Equal("selected", model.Query.Search);
        Assert.Equal("selected", model.CaptureSelection()!.Id);
        Assert.Equal("selected", Assert.Single(model.Rows).Id);
    }

    [Theory]
    [InlineData("Pin")]
    [InlineData("Unpin")]
    [InlineData("Snooze")]
    [InlineData("Unsnooze")]
    [InlineData("Dismiss")]
    [InlineData("Reopen")]
    [InlineData("MarkDone")]
    [InlineData("Retry")]
    public void LocalActionsCarryTheCapturedIdentityAndNeverApproveAnEngagement(string operation)
    {
        var request = InboxViewerModel.QueueRequest(Row("non-top", version: 27),
            Enum.Parse<InboxQueueOperation>(operation), note: "chosen reason", pinOrder: 3, snoozedUntil: Now.AddDays(1), now: Now);
        Assert.Equal(InboxRpcOperation.Command, request.Operation);
        Assert.Equal("non-top", request.Command!.ItemId);
        Assert.Equal(27, request.Command.ExpectedVersion);
        Assert.Equal("chosen reason", request.Command.Note);
        Assert.False(request.UserApproved);
    }

    [Fact]
    public void LaunchAndWorkerActionsRequireExplicitApprovalAndCancellationRequiresAReason()
    {
        var target = Row("chosen", version: 6) with { ActiveEngagementId = "worker-id" };
        Assert.Throws<InvalidOperationException>(() => InboxViewerModel.EngageRequest(target, userApproved: false));
        Assert.Throws<InvalidOperationException>(() => InboxViewerModel.WorkerRequest(target, InboxRpcOperation.ResumeWorker));
        Assert.Throws<InvalidOperationException>(() => InboxViewerModel.WorkerRequest(target, InboxRpcOperation.CancelEngagement));
        Assert.Throws<ArgumentNullException>(() => InboxViewerModel.WorkerRequest(target, InboxRpcOperation.CancelEngagement, userApproved: true));
        Assert.Throws<ArgumentNullException>(() => InboxViewerModel.WorkerRequest(Row("no-worker"), InboxRpcOperation.GetEngagement));

        var inspect = InboxViewerModel.WorkerRequest(target, InboxRpcOperation.GetEngagement);
        Assert.False(inspect.UserApproved);
        var resume = InboxViewerModel.WorkerRequest(target, InboxRpcOperation.ResumeWorker, userApproved: true);
        var cancel = InboxViewerModel.WorkerRequest(target, InboxRpcOperation.CancelEngagement, userApproved: true, reason: "No longer needed");
        Assert.Equal("worker-id", resume.EngagementId);
        Assert.Equal("chosen", cancel.ItemId);
        Assert.Equal(6, cancel.ExpectedVersion);
        Assert.Equal("No longer needed", cancel.Instructions);
        Assert.True(cancel.UserApproved);
    }

    [Fact]
    public void LocalCommandInputsAreValidatedBeforeSending()
    {
        var row = Row("chosen");
        Assert.Throws<ArgumentNullException>(() => InboxViewerModel.QueueRequest(row, InboxQueueOperation.MarkDone));
        Assert.Throws<ArgumentException>(() => InboxViewerModel.QueueRequest(row, InboxQueueOperation.Dismiss, note: " "));
        Assert.Throws<ArgumentException>(() => InboxViewerModel.QueueRequest(row, InboxQueueOperation.Pin, pinOrder: -1));
        Assert.Throws<ArgumentException>(() => InboxViewerModel.QueueRequest(row, InboxQueueOperation.Snooze, snoozedUntil: Now, now: Now));
        Assert.Equal(0, InboxViewerModel.QueueRequest(row, InboxQueueOperation.Pin, pinOrder: 0).Command!.PinOrder);
    }

    [Theory]
    [InlineData("1m", 1)]
    [InlineData("30m", 30)]
    [InlineData("2h", 120)]
    [InlineData(" 1D ", 1440)]
    [InlineData("1w", 10080)]
    [InlineData("365d", 525600)]
    public void ChosenSnoozeDurationUsesTheExactDeadline(string input, int minutes)
    {
        Assert.True(InboxViewerModel.TrySnoozeDuration(input, Now, out var until, out var error));
        Assert.Equal("", error);
        Assert.Equal(Now.AddMinutes(minutes), until);
    }

    [Theory]
    [InlineData("")]
    [InlineData("1")]
    [InlineData("0m")]
    [InlineData("-1h")]
    [InlineData("+2h")]
    [InlineData("1.5h")]
    [InlineData("3s")]
    [InlineData("366d")]
    [InlineData("53w")]
    [InlineData("99999999999999999999999999m")]
    public void InvalidSnoozeDurationReportsAValidationError(string input)
    {
        Assert.False(InboxViewerModel.TrySnoozeDuration(input, Now, out var until, out var error));
        Assert.Equal(default, until);
        Assert.Contains("positive whole duration", error);
    }

    [Fact]
    public void SnoozeNearDateLimitDoesNotOverflow()
    {
        Assert.False(InboxViewerModel.TrySnoozeDuration("1m", DateTimeOffset.MaxValue.AddSeconds(-1), out _, out var error));
        Assert.NotEmpty(error);
    }

    internal static InboxViewerModel Loaded(params InboxQueueRow[] rows)
    {
        var model = new InboxViewerModel();
        Assert.True(model.ApplySnapshot(Response(rows), model.QueryRevision));
        return model;
    }

    internal static InboxQueueRow Row(string id, long version = 1) => new()
    {
        Id = id,
        Version = version,
        Repository = "owner/repo",
        Number = 42,
        IsPullRequest = true,
        Title = "A requested review",
        Url = "https://github.com/owner/repo/pull/42",
        State = InboxItemState.ShouldAddress,
        PriorityTier = 2,
        WaitingSince = Now.AddHours(-3),
        PendingSignalCount = 2,
        Reasons = ["Direct review request"]
    };

    internal static InboxRpcResponse Response(params InboxQueueRow[] rows) => new() { Success = true, Snapshot = Snapshot(rows) };

    internal static InboxSnapshot Snapshot(params InboxQueueRow[] rows) => new()
    {
        Account = new InboxAccount("github.com", "123", "reader"),
        ProfileDirectory = "profile",
        ManagerSessionFolder = "manager-session",
        IsRunning = true,
        Poll = new InboxPollState(),
        Items = rows.ToList(),
        Engagements = [],
        TotalCount = rows.Length,
        GeneratedAt = Now
    };

    internal static InboxEngagement Worker(string itemId = "chosen") => new()
    {
        Id = "engagement-id",
        ItemId = itemId,
        WorkerSessionId = "session-uuid",
        ManagerSessionFolder = "manager-session",
        WorkerSessionFolder = "worker-session",
        HandoffPath = "handoff",
        EnvelopePath = "envelope",
        ResultDirectory = "results",
        ProfileDirectory = "profile",
        CreatedAt = Now,
        EvidenceVersion = 7,
        SignalGeneration = 4,
        Status = InboxWorkerStatus.AwaitingUser
    };
}
