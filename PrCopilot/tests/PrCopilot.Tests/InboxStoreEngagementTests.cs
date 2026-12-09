// Licensed under the MIT License.

using PrCopilot.Inbox;
using static PrCopilot.Tests.InboxStoreTests;

namespace PrCopilot.Tests;

public class InboxStoreEngagementTests
{
    [Fact]
    public void EveryReservationRequiresManualApprovalAndStartsLaunching()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var item = Ready(store);
        var reservation = Reservation(store, item);
        Assert.Throws<InvalidOperationException>(() => store.ReserveEngagement(reservation, item.Version, false, Now));
        Assert.Empty(store.ListEngagements());
        Assert.Equal(item.Version, store.GetItem(item.Id).Version);
        var job = store.ReserveEngagement(reservation, item.Version, true, Now);
        Assert.Equal(reservation.Id, job.Id);
        Assert.Equal(InboxWorkerStatus.Launching, job.Status);
        Assert.Equal(InboxItemState.Launching, store.GetItem(item.Id).State);
        Assert.Equal(0, store.GetItem(item.Id).AcknowledgedGeneration);
        Assert.Null(job.LastReportAt);
        Assert.Contains(store.ListHistory(), h => h.Action == "engagement_reserved" && h.Detail.Contains("\"userApproved\":true"));
    }

    [Fact]
    public void MoreThanTwoDistinctItemsCanHaveUnfinishedJobs()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        for (var i = 1; i <= 5; i++)
        {
            var item = Ready(store, $"item-{i}");
            store.ReserveEngagement(Reservation(store, item), item.Version, true, Now);
        }
        Assert.Equal(5, store.ListEngagements().Count(j => j.IsUnfinished));
        Assert.Equal(5, store.ListEngagements().Select(j => j.WorkerSessionId).Distinct().Count());
    }

    [Fact]
    public void DuplicateReservationsReturnExistingJobButDoNotBypassCas()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var item = Ready(store);
        var reservation = Reservation(store, item);
        var job = store.ReserveEngagement(reservation, item.Version, true, Now);
        Assert.Throws<InvalidOperationException>(() => store.ReserveEngagement(reservation, item.Version, true, Now));
        var current = store.GetItem(item.Id);
        var repeated = store.ReserveEngagement(Reservation(store, current), current.Version, true, Now);
        Assert.Equal(job.Id, repeated.Id);
        Assert.Equal(job.EvidenceVersion, repeated.EvidenceVersion);
        Assert.Equal(current.Version, store.GetItem(item.Id).Version);
        Assert.Single(store.ListEngagements());
        Assert.Single(store.ListHistory(), h => h.Action == "engagement_reserved");
    }

    [Fact]
    public async Task ConcurrentReservationsCannotCreateDuplicateWorkers()
    {
        using var workspace = new InboxTestWorkspace();
        using var first = CreateStore(workspace);
        using var second = CreateStore(workspace);
        var item = Ready(first);
        var firstProposal = Reservation(first, item);
        var secondProposal = Reservation(second, item);
        var results = await Task.WhenAll(
            Task.Run(() => Record.Exception(() => first.ReserveEngagement(firstProposal, item.Version, true, Now))),
            Task.Run(() => Record.Exception(() => second.ReserveEngagement(secondProposal, item.Version, true, Now))));
        Assert.Single(results, e => e == null);
        Assert.Single(first.ListEngagements());
        Assert.IsType<InvalidOperationException>(Assert.Single(results, e => e != null));
    }

    [Theory]
    [InlineData("version")]
    [InlineData("generation")]
    [InlineData("id")]
    [InlineData("worker")]
    [InlineData("manager-path")]
    [InlineData("handoff-path")]
    [InlineData("profile")]
    [InlineData("results-path")]
    [InlineData("status")]
    [InlineData("sequence")]
    [InlineData("hash")]
    [InlineData("schema")]
    public void ForgedReservationMetadataIsRejectedAtomically(string field)
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var item = Ready(store);
        var proposal = Reservation(store, item);
        proposal = field switch
        {
            "version" => proposal with { EvidenceVersion = item.Version + 1 },
            "generation" => proposal with { SignalGeneration = item.Generation + 1 },
            "id" => proposal with { Id = Guid.Empty.ToString() },
            "worker" => proposal with { WorkerSessionId = "not-a-uuid" },
            "manager-path" => proposal with { ManagerSessionFolder = "" },
            "handoff-path" => proposal with { HandoffPath = "relative.md" },
            "profile" => proposal with { ProfileDirectory = workspace.DirectoryPath },
            "results-path" => proposal with { ResultDirectory = workspace.DirectoryPath },
            "status" => proposal with { Status = InboxWorkerStatus.Completed },
            "sequence" => proposal with { LastSequence = 4 },
            "hash" => proposal with { HandoffHash = new string('a', 64) },
            _ => proposal with { SchemaVersion = 2 }
        };
        Assert.ThrowsAny<Exception>(() => store.ReserveEngagement(proposal, item.Version, true, Now));
        Assert.Equal(item.Version, store.GetItem(item.Id).Version);
        Assert.Empty(store.ListEngagements());
        Assert.Equal(2, store.ListHistory().Count);
    }

    [Theory]
    [InlineData(nameof(InboxQueueOperation.MarkDone))]
    [InlineData(nameof(InboxQueueOperation.Dismiss))]
    public void ClosedItemsRequireExplicitReopeningBeforeEngagement(string operationName)
    {
        var operation = Enum.Parse<InboxQueueOperation>(operationName);
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var item = Command(store, Ready(store), operation, "The original obligation was handled.");
        Assert.Throws<InvalidOperationException>(() =>
            store.ReserveEngagement(Reservation(store, item), item.Version, true, Now));
        item = Command(store, item, InboxQueueOperation.Reopen);
        Assert.NotNull(store.ReserveEngagement(Reservation(store, item), item.Version, true, Now));
    }

    [Fact]
    public void PinDoesNotBypassExplicitSnoozeAndExpiryMakesReservationEligible()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var item = Command(store, Ready(store), InboxQueueOperation.Pin);
        item = store.ApplyCommand(new InboxQueueCommand
        {
            ItemId = item.Id, ExpectedVersion = item.Version, Operation = InboxQueueOperation.Snooze,
            SnoozedUntil = Now.AddMinutes(1)
        }, Now);
        Assert.Throws<InvalidOperationException>(() =>
            store.ReserveEngagement(Reservation(store, item), item.Version, true, Now));
        Assert.NotNull(store.ReserveEngagement(Reservation(store, item), item.Version, true, Now.AddMinutes(1)));
    }

    [Fact]
    public void SavedHandoffHashIsImmutableAndDoesNotClaimWorkerAcknowledgment()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var item = Ready(store);
        var job = store.ReserveEngagement(Reservation(store, item), item.Version, true, Now);
        var before = store.GetItem(item.Id);
        var hash = InboxJson.Hash("immutable handoff");
        store.SaveHandoff(job.Id, hash.ToUpperInvariant());
        store.SaveHandoff(job.Id, hash);
        Assert.Throws<InvalidOperationException>(() => store.SaveHandoff(job.Id, InboxJson.Hash("rewritten")));
        Assert.Throws<ArgumentException>(() => store.SaveHandoff(job.Id, "not-a-sha256"));
        var saved = store.GetEngagement(job.Id);
        Assert.Equal(hash, saved.HandoffHash);
        Assert.Equal(InboxWorkerStatus.Launching, saved.Status);
        Assert.Equal(before.Version, store.GetItem(item.Id).Version);
        Assert.Single(store.ListHistory(), h => h.Action == "handoff_saved");
        Assert.False(File.Exists(job.HandoffPath));
    }

    [Fact]
    public void LaunchFailureIsDurableRecoverableAndCannotBeBlindlyDuplicated()
    {
        using var workspace = new InboxTestWorkspace();
        string jobId;
        using (var store = CreateStore(workspace))
        {
            var item = Ready(store);
            var job = store.ReserveEngagement(Reservation(store, item), item.Version, true, Now);
            jobId = job.Id;
            store.RecordLaunchFailure(job.Id, "Windows Terminal was unavailable.", Now);
        }
        using var reopened = CreateStore(workspace);
        var failed = reopened.GetEngagement(jobId);
        Assert.Equal(InboxWorkerStatus.Failed, failed.Status);
        Assert.True(failed.IsUnfinished);
        Assert.Contains("unavailable", failed.LaunchError);
        var pending = reopened.GetItem(failed.ItemId);
        Assert.NotNull(pending.LastError);
        Assert.Equal(0, pending.AcknowledgedGeneration);
        var retried = Command(reopened, pending, InboxQueueOperation.Retry);
        Assert.Equal(jobId, retried.ActiveEngagementId);
        Assert.NotNull(retried.LastError);
        Assert.Equal(jobId, reopened.ReserveEngagement(Reservation(reopened, retried), retried.Version, true, Now).Id);
        Assert.Single(reopened.ListEngagements());
        reopened.ApplyReport(Report(failed, InboxWorkerStatus.Active), Now);
        Assert.Equal(InboxItemState.Active, reopened.GetItem(failed.ItemId).State);
        Assert.Null(reopened.GetItem(failed.ItemId).LastError);
    }

    [Fact]
    public void LateLaunchFailureCannotOverwriteAnAcknowledgedWorker()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var item = Ready(store);
        var job = store.ReserveEngagement(Reservation(store, item), item.Version, true, Now);
        var active = store.ApplyReport(Report(job, InboxWorkerStatus.Active), Now);
        var before = store.GetItem(item.Id);
        store.RecordLaunchFailure(job.Id, "The launcher returned an error after acknowledgment.", Now);
        Assert.Equal(InboxJson.Serialize(active), InboxJson.Serialize(store.GetEngagement(job.Id)));
        Assert.Equal(before.Version, store.GetItem(item.Id).Version);
        Assert.Null(store.GetItem(item.Id).LastError);
        Assert.Contains(store.ListHistory(), h => h.Action == "late_launch_failure");
    }

    [Fact]
    public void NewSignalsDoNotInterruptActiveWorkerOrEraseSnooze()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var item = Ready(store);
        var job = store.ReserveEngagement(Reservation(store, item), item.Version, true, Now);
        store.ApplyReport(Report(job, InboxWorkerStatus.Active), Now);
        var active = store.GetItem(item.Id);
        store.ApplyCommand(new InboxQueueCommand
        {
            ItemId = item.Id, ExpectedVersion = active.Version, Operation = InboxQueueOperation.Snooze,
            SnoozedUntil = Now.AddHours(1)
        }, Now);
        var updated = store.UpsertEvidence(Evidence() with { Signals = [Signal(), Signal("fresh")] }, Now)!;
        Assert.Equal(InboxItemState.Active, updated.State);
        Assert.Equal(job.Id, updated.ActiveEngagementId);
        Assert.True(updated.IsSnoozed(Now));
        Assert.Null(updated.Decision);
        Assert.Equal(job.SignalGeneration + 1, updated.Generation);
        var triaged = store.RecordTriage(updated.Id, updated.Version, Decision(), Now);
        Assert.Equal(InboxItemState.Active, triaged.State);
        Assert.True(triaged.IsSnoozed(Now));
    }

    [Fact]
    public void AwaitingUserIsUnfinishedAndCannotBeMarkedDoneOrDismissed()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var item = Ready(store);
        var job = store.ReserveEngagement(Reservation(store, item), item.Version, true, Now);
        var awaiting = store.ApplyReport(Report(job, InboxWorkerStatus.AwaitingUser), Now);
        Assert.True(awaiting.IsUnfinished);
        var pending = store.GetItem(item.Id);
        Assert.Equal(InboxItemState.AwaitingUser, pending.State);
        Assert.Equal(0, pending.AcknowledgedGeneration);
        Assert.Throws<InvalidOperationException>(() => Command(store, pending, InboxQueueOperation.MarkDone, "Draft is ready."));
        Assert.Throws<InvalidOperationException>(() => Command(store, pending, InboxQueueOperation.Dismiss, "Ignore this."));
        var retriaged = store.RecordTriage(pending.Id, pending.Version, Decision(), Now);
        Assert.Equal(InboxItemState.AwaitingUser, retriaged.State);
        Assert.Equal(job.Id, store.ReserveEngagement(Reservation(store, retriaged), retriaged.Version, true, Now).Id);
    }

    [Theory]
    [InlineData(nameof(InboxWorkerStatus.Completed))]
    [InlineData(nameof(InboxWorkerStatus.NoActionNeeded))]
    public void CompletionAcknowledgesOnlyTheCapturedGeneration(string statusName)
    {
        var status = Enum.Parse<InboxWorkerStatus>(statusName);
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var item = Ready(store);
        var job = store.ReserveEngagement(Reservation(store, item), item.Version, true, Now);
        var newer = store.UpsertEvidence(Evidence() with { Signals = [Signal(), Signal("new-mention")] }, Now)!;
        store.ApplyReport(Report(job, status), Now);
        var pending = store.GetItem(item.Id);
        Assert.Equal(job.SignalGeneration, pending.AcknowledgedGeneration);
        Assert.Equal(newer.Generation, pending.Generation);
        Assert.Equal(InboxItemState.NeedsTriage, pending.State);
        Assert.Equal("new-mention", Assert.Single(pending.PendingSignals).Id);
        Assert.Null(pending.ActiveEngagementId);
        var next = store.ReserveEngagement(Reservation(store, pending), pending.Version, true, Now);
        Assert.NotEqual(job.Id, next.Id);
        Assert.Equal(newer.Generation, next.SignalGeneration);
    }

    [Fact]
    public void CompletionKeepsNewerTriagedSignalsReady()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var item = Ready(store);
        var job = store.ReserveEngagement(Reservation(store, item), item.Version, true, Now);
        var newer = store.UpsertEvidence(Evidence() with { Signals = [Signal(), Signal("new-mention")] }, Now)!;
        store.RecordTriage(item.Id, newer.Version, Decision(), Now);
        store.ApplyReport(Report(job, InboxWorkerStatus.Completed), Now);
        Assert.Equal(InboxItemState.ShouldAddress, store.GetItem(item.Id).State);
        Assert.Single(store.GetItem(item.Id).PendingSignals);
    }

    [Theory]
    [InlineData(nameof(InboxWorkerStatus.Completed))]
    [InlineData(nameof(InboxWorkerStatus.NoActionNeeded))]
    public void CompletionWithoutNewSignalsClosesItemAndSurvivesRestart(string statusName)
    {
        var status = Enum.Parse<InboxWorkerStatus>(statusName);
        using var workspace = new InboxTestWorkspace();
        string itemId;
        using (var store = CreateStore(workspace))
        {
            var item = Ready(store);
            itemId = item.Id;
            var job = store.ReserveEngagement(Reservation(store, item), item.Version, true, Now);
            store.ApplyReport(Report(job, status), Now);
        }
        using var reopened = CreateStore(workspace);
        var completed = reopened.GetItem(itemId);
        Assert.Equal(InboxItemState.Done, completed.State);
        Assert.Equal(completed.Generation, completed.AcknowledgedGeneration);
        Assert.Empty(completed.PendingSignals);
        Assert.Null(completed.ActiveEngagementId);
        Assert.False(Assert.Single(reopened.ListEngagements()).IsUnfinished);
    }

    [Theory]
    [InlineData(nameof(InboxWorkerStatus.WaitingExternal))]
    [InlineData(nameof(InboxWorkerStatus.Cancelled))]
    [InlineData(nameof(InboxWorkerStatus.Failed))]
    public void NonCompletionOutcomesDoNotAcknowledgeObligations(string statusName)
    {
        var status = Enum.Parse<InboxWorkerStatus>(statusName);
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var item = Ready(store);
        var job = store.ReserveEngagement(Reservation(store, item), item.Version, true, Now);
        var reported = store.ApplyReport(Report(job, status), Now);
        var pending = store.GetItem(item.Id);
        Assert.Equal(0, pending.AcknowledgedGeneration);
        Assert.Single(pending.PendingSignals);
        Assert.NotEqual(InboxItemState.Done, pending.State);
        if (status == InboxWorkerStatus.Failed)
        {
            Assert.True(reported.IsUnfinished);
            Assert.Equal(job.Id, pending.ActiveEngagementId);
            Assert.NotNull(pending.LastError);
            var again = store.ReserveEngagement(Reservation(store, pending), pending.Version, true, Now);
            Assert.Equal(job.Id, again.Id);
        }
        else
        {
            Assert.Null(pending.ActiveEngagementId);
            Assert.False(reported.IsUnfinished);
        }
    }

    [Theory]
    [InlineData("job")]
    [InlineData("worker")]
    [InlineData("generation")]
    [InlineData("sequence")]
    [InlineData("summary")]
    [InlineData("schema")]
    [InlineData("launching")]
    [InlineData("unknown-state")]
    public void ReportsRejectForgedIdentityGenerationAndInvalidPayloads(string field)
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var item = Ready(store);
        var job = store.ReserveEngagement(Reservation(store, item), item.Version, true, Now);
        var report = Report(job, InboxWorkerStatus.Completed);
        report = field switch
        {
            "job" => report with { EngagementId = Guid.NewGuid().ToString() },
            "worker" => report with { WorkerSessionId = Guid.NewGuid().ToString() },
            "generation" => report with { SignalGeneration = job.SignalGeneration + 1 },
            "sequence" => report with { Sequence = 0 },
            "summary" => report with { Summary = "..." },
            "schema" => report with { SchemaVersion = 2 },
            "launching" => report with { Status = InboxWorkerStatus.Launching },
            _ => report with { Status = (InboxWorkerStatus)99 }
        };
        Assert.ThrowsAny<Exception>(() => store.ApplyReport(report, Now));
        Assert.Equal(InboxWorkerStatus.Launching, store.GetEngagement(job.Id).Status);
        Assert.Equal(0, store.GetItem(item.Id).AcknowledgedGeneration);
        Assert.DoesNotContain(store.ListHistory(), h => h.Action.StartsWith("worker_report", StringComparison.Ordinal));
    }

    [Fact]
    public void DuplicateOutOfOrderAndConflictingReportsDoNotRegressState()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var item = Ready(store);
        var job = store.ReserveEngagement(Reservation(store, item), item.Version, true, Now);
        var latest = Report(job, InboxWorkerStatus.AwaitingUser, 3) with { Artifacts = ["draft.md"] };
        store.ApplyReport(latest, Now);
        var version = store.GetItem(item.Id).Version;
        store.ApplyReport(latest, Now.AddMinutes(1));
        store.ApplyReport(Report(job, InboxWorkerStatus.Active, 2), Now.AddMinutes(2));
        Assert.Throws<InvalidOperationException>(() =>
            store.ApplyReport(latest with { Status = InboxWorkerStatus.Completed }, Now));
        Assert.Equal(version, store.GetItem(item.Id).Version);
        Assert.Equal(3, store.GetEngagement(job.Id).LastSequence);
        Assert.Equal(InboxItemState.AwaitingUser, store.GetItem(item.Id).State);
        Assert.Single(store.ListHistory(), h => h.Action == "worker_report");
        Assert.Single(store.ListHistory(), h => h.Action == "worker_report_ignored");
        store.ApplyReport(Report(job, InboxWorkerStatus.Completed, 4), Now);
        Assert.Contains("draft.md", store.GetEngagement(job.Id).Artifacts);
    }

    [Fact]
    public void LateReportsFromTerminalJobCannotMutateNewerJob()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var item = Ready(store);
        var first = store.ReserveEngagement(Reservation(store, item), item.Version, true, Now);
        store.ApplyReport(Report(first, InboxWorkerStatus.Completed), Now);
        var newer = store.UpsertEvidence(Evidence() with { Signals = [Signal(), Signal("new-round")] }, Now)!;
        var second = store.ReserveEngagement(Reservation(store, newer), newer.Version, true, Now);
        var before = store.GetItem(item.Id);
        var old = store.ApplyReport(Report(first, InboxWorkerStatus.Completed, 99), Now);
        Assert.Equal(1, old.LastSequence);
        Assert.Equal(before.Version, store.GetItem(item.Id).Version);
        Assert.Equal(second.Id, store.GetItem(item.Id).ActiveEngagementId);
        Assert.Equal(InboxItemState.Launching, store.GetItem(item.Id).State);
    }

    [Fact]
    public void EquivalentUuidSpellingsAreTheSameIdempotentReport()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var item = Ready(store);
        var job = store.ReserveEngagement(Reservation(store, item), item.Version, true, Now);
        var first = Report(job, InboxWorkerStatus.Active);
        store.ApplyReport(first, Now);
        var version = store.GetItem(item.Id).Version;
        var duplicate = first with
        {
            EngagementId = Guid.Parse(job.Id).ToString("N").ToUpperInvariant(),
            WorkerSessionId = Guid.Parse(job.WorkerSessionId).ToString("D").ToUpperInvariant()
        };
        store.ApplyReport(duplicate, Now.AddMinutes(1));
        Assert.Equal(version, store.GetItem(item.Id).Version);
        Assert.Single(store.ListHistory(), h => h.Action == "worker_report");
    }

    [Fact]
    public void ReservationCannotPointAtADifferentWorkersSessionFolder()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var item = Ready(store);
        var proposal = Reservation(store, item);
        var other = Path.Combine(workspace.DirectoryPath, "session-state", Guid.NewGuid().ToString());
        proposal = proposal with { WorkerSessionFolder = other, ResultDirectory = Path.Combine(other, "files", "inbox") };
        Assert.Throws<ArgumentException>(() => store.ReserveEngagement(proposal, item.Version, true, Now));
        Assert.Empty(store.ListEngagements());
    }
}
