// Licensed under the MIT License.

using Microsoft.Data.Sqlite;
using PrCopilot.Inbox;

namespace PrCopilot.Tests;

public class InboxStoreTests
{
    internal static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-09-10T12:00:00Z");
    internal static readonly InboxAccount Account = new("github.com", "42", "reviewer");

    [Fact]
    public void ReopeningStorePreservesEvidenceDecisionOverlaysAndAudit()
    {
        using var workspace = new InboxTestWorkspace();
        InboxItem saved;
        using (var store = CreateStore(workspace))
        {
            var item = Ready(store);
            item = Command(store, item, InboxQueueOperation.Pin);
            saved = store.ApplyCommand(new InboxQueueCommand
            {
                ItemId = item.Id, ExpectedVersion = item.Version, Operation = InboxQueueOperation.Snooze,
                SnoozedUntil = Now.AddDays(1)
            }, Now);
        }
        using var reopened = CreateStore(workspace);
        Assert.Equal(InboxJson.Serialize(saved), InboxJson.Serialize(reopened.GetItem(saved.Id)));
        Assert.Equal(4, reopened.ListHistory().Count);
        Assert.Equal("Snooze", reopened.ListHistory(limit: 1)[0].Action);
        Assert.True(File.Exists(Path.Combine(reopened.ProfileDirectory, "queue.db")));
    }

    [Theory]
    [InlineData("reviewer")]
    [InlineData("REVIEWER")]
    [InlineData("ReViEwEr")]
    public void OwnPullRequestsNeverEnterTheQueue(string author)
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        Assert.Null(store.UpsertEvidence(Evidence() with { Author = author }, Now));
        Assert.Empty(store.ListItems());
        Assert.Empty(store.ListHistory());
    }

    [Fact]
    public void OwnIssueMentionsRemainEligible()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var item = store.UpsertEvidence(Evidence() with
        {
            Author = "REVIEWER", IsPullRequest = false, Url = "https://github.com/owner/repo/issues/42"
        }, Now);
        Assert.NotNull(item);
        Assert.Equal(InboxItemState.NeedsTriage, item.State);
        Assert.Single(item.PendingSignals);
    }

    [Fact]
    public void CompleteIrrelevantEvidenceDoesNotCreateAttention()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        Assert.Null(store.UpsertEvidence(InboxContractTests.Evidence(), Now));
        Assert.Empty(store.ListItems());
    }

    [Fact]
    public void IncompleteEvidenceIsVisibleAndCannotBeParkedAsComplete()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var item = store.UpsertEvidence(InboxContractTests.Evidence() with
        {
            IsComplete = false, ContextNotes = ["A history page is unavailable."]
        }, Now)!;
        Assert.Equal(InboxItemState.NeedsTriage, item.State);
        Assert.Contains("unavailable", item.LastError);
        Assert.Throws<InvalidOperationException>(() =>
            store.RecordTriage(item.Id, item.Version, Decision(InboxRecommendation.Watch), Now));
        var uncertain = store.RecordTriage(item.Id, item.Version, Decision(InboxRecommendation.Uncertain), Now);
        Assert.Equal(InboxItemState.Watching, uncertain.State);
        Assert.NotNull(uncertain.LastError);
        var refreshed = store.UpsertEvidence(Evidence(), Now.AddMinutes(1))!;
        Assert.Null(refreshed.LastError);
        Assert.Equal(InboxItemState.NeedsTriage, refreshed.State);
    }

    [Fact]
    public void ReplaysAndUpdatedAtAloneDoNotInvalidateTriageOrDuplicateSignals()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var item = Ready(store);
        var signal = Signal();
        var repeated = store.UpsertEvidence(Evidence() with
        {
            UpdatedAt = Now.AddMinutes(1), Signals = [signal, signal with { Generation = 999 }]
        }, Now.AddMinutes(1))!;
        Assert.Equal(item.Version, repeated.Version);
        Assert.Equal(item.Generation, repeated.Generation);
        Assert.Equal(InboxItemState.ShouldAddress, repeated.State);
        Assert.NotNull(repeated.Decision);
        Assert.Single(repeated.Signals);
        Assert.Equal(Now.AddMinutes(1), repeated.LastSeenAt);
        Assert.Equal(2, store.ListHistory().Count);
    }

    [Fact]
    public void NewSignalInvalidatesOldDecisionAndRejectsStaleTriage()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var item = Ready(store);
        var changed = store.UpsertEvidence(Evidence() with
        {
            HeadSha = "new-head", Signals = [Signal(), Signal("follow-up")]
        }, Now.AddMinutes(1))!;
        Assert.True(changed.Version > item.Version);
        Assert.Equal(item.Generation + 1, changed.Generation);
        Assert.Null(changed.Decision);
        Assert.Equal(InboxItemState.NeedsTriage, changed.State);
        Assert.Throws<InvalidOperationException>(() =>
            store.RecordTriage(item.Id, item.Version, Decision(), Now));
        Assert.Equal(changed.Version, store.GetItem(item.Id).Version);
    }

    [Fact]
    public void NewCommitsAndConversationEditsKeepTriageDecisionStateAndVersion()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var item = Ready(store);
        var changed = store.UpsertEvidence(Evidence() with
        {
            UpdatedAt = Now.AddMinutes(1), HeadSha = "new-head", Body = "Edited description.",
            Reviews =
            [
                new InboxReviewReference
                {
                    Id = "review-9", Author = "peer", Url = "https://github.com/owner/repo/pull/42#pullrequestreview-9",
                    SubmittedAt = Now, Body = "Looks good.", State = "APPROVED", CommitSha = "new-head"
                }
            ]
        }, Now.AddMinutes(1))!;
        Assert.Equal(item.Version, changed.Version);
        Assert.Equal(InboxItemState.ShouldAddress, changed.State);
        Assert.Equal(item.Decision!.Summary, changed.Decision?.Summary);
        Assert.Equal("Edited description.", store.GetItem(item.Id).Evidence.Body);
        Assert.Equal(InboxItemState.ShouldAddress, store.RecordTriage(item.Id, item.Version, Decision(), Now).State);
    }

    [Fact]
    public void RetiredRequestKeepsTriageWhileOtherSignalsRemainPending()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var request = Signal("request") with { Kind = InboxSignalKind.ReviewRequest };
        var item = store.UpsertEvidence(Evidence() with { Signals = [Signal(), request] }, Now)!;
        item = store.RecordTriage(item.Id, item.Version, Decision(), Now);
        var changed = store.UpsertEvidence(Evidence() with { UpdatedAt = Now.AddMinutes(1) }, Now.AddMinutes(1))!;
        Assert.False(changed.Signals.Single(s => s.Id == "request").IsActive);
        Assert.Equal(InboxItemState.ShouldAddress, changed.State);
        Assert.NotNull(changed.Decision);
    }

    [Fact]
    public void UncertainSignalsRetireWhenCompleteEvidenceNoLongerReportsThem()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var uncertain = Signal("mention:node:npm/package") with { Kind = InboxSignalKind.Uncertain, Target = "npm/package" };
        var first = store.UpsertEvidence(Evidence() with { IsComplete = false, Signals = [Signal(), uncertain] }, Now)!;
        Assert.Equal(2, first.PendingSignals.Count());
        var rebuilt = store.UpsertEvidence(Evidence() with { UpdatedAt = Now.AddMinutes(1) }, Now.AddMinutes(1))!;
        Assert.False(rebuilt.Signals.Single(s => s.Kind == InboxSignalKind.Uncertain).IsActive);
        Assert.Equal(InboxSignalKind.PersonalMention, Assert.Single(rebuilt.PendingSignals).Kind);
    }

    [Fact]
    public void MergedItemWithoutRecentPersonalSignalGoesStraightToHistory()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var evidence = Evidence() with { State = "merged", Signals = [Signal("request") with { Kind = InboxSignalKind.ReviewRequest }] };
        var item = store.UpsertEvidence(evidence, Now, TimeSpan.FromDays(30))!;
        Assert.Equal(InboxItemState.Done, item.State);
        Assert.Equal(item.Generation, item.AcknowledgedGeneration);
        Assert.Contains("merged", item.Note);
        Assert.Contains(store.ListHistory(item.Id), h => h.Action == "auto_close");
    }

    [Theory]
    [InlineData(5, nameof(InboxItemState.NeedsTriage))]
    [InlineData(45, nameof(InboxItemState.Done))]
    public void ClosedItemStaysInTriageOnlyForRecentPersonalSignals(int daysAgo, string expectedName)
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var evidence = Evidence() with { State = "closed", Signals = [Signal() with { CreatedAt = Now.AddDays(-daysAgo) }] };
        var item = store.UpsertEvidence(evidence, Now, TimeSpan.FromDays(30))!;
        Assert.Equal(Enum.Parse<InboxItemState>(expectedName), item.State);
    }

    [Fact]
    public void OpenItemThatMergesMovesToHistoryUnlessPinnedOrSnoozed()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var window = TimeSpan.FromDays(30);
        InboxItem Watched(string id)
        {
            var created = store.UpsertEvidence(Evidence(id) with { Signals = [Signal("request") with { Kind = InboxSignalKind.ReviewRequest }] }, Now)!;
            return store.RecordTriage(created.Id, created.Version, Decision(InboxRecommendation.Watch), Now);
        }
        var plain = Watched("plain");
        Command(store, Watched("pinned"), InboxQueueOperation.Pin);
        var snoozed = Watched("snoozed");
        store.ApplyCommand(new InboxQueueCommand
        {
            ItemId = snoozed.Id, ExpectedVersion = snoozed.Version, Operation = InboxQueueOperation.Snooze, SnoozedUntil = Now.AddDays(1)
        }, Now);
        foreach (var id in new[] { "plain", "pinned", "snoozed" })
            store.UpsertEvidence(store.GetItem(id).Evidence with { State = "merged", UpdatedAt = Now.AddMinutes(1) }, Now.AddMinutes(1), window);
        Assert.Equal(InboxItemState.Done, store.GetItem(plain.Id).State);
        Assert.Equal(InboxItemState.Watching, store.GetItem("pinned").State);
        Assert.Equal(InboxItemState.Watching, store.GetItem("snoozed").State);
    }

    [Fact]
    public void SweepMovesExistingQuietClosedItemsOnceAndKeepsDirectAsks()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var request = Signal("request") with { Kind = InboxSignalKind.ReviewRequest, CreatedAt = Now.AddDays(-60) };
        var quiet = store.UpsertEvidence(Evidence("quiet") with { State = "merged", Signals = [request] }, Now)!;
        store.RecordTriage(quiet.Id, quiet.Version, Decision(), Now);
        store.UpsertEvidence(Evidence("asked") with { State = "merged" }, Now);
        store.UpsertEvidence(Evidence("open") with { Signals = [request] }, Now);
        Assert.Equal(1, store.CloseQuietClosedItems(Now, TimeSpan.FromDays(30)));
        Assert.Equal(0, store.CloseQuietClosedItems(Now, TimeSpan.FromDays(30)));
        Assert.Equal(InboxItemState.Done, store.GetItem("quiet").State);
        Assert.Equal(InboxItemState.NeedsTriage, store.GetItem("asked").State);
        Assert.Equal(InboxItemState.NeedsTriage, store.GetItem("open").State);
    }

    [Fact]
    public void FreshPersonalMentionReopensAutoClosedItemWithoutClosingItAgain()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var window = TimeSpan.FromDays(30);
        var request = Signal("request") with { Kind = InboxSignalKind.ReviewRequest };
        var closed = store.UpsertEvidence(Evidence() with { State = "merged", Signals = [request] }, Now, window)!;
        Assert.Equal(InboxItemState.Done, closed.State);
        var reopened = store.UpsertEvidence(Evidence() with
        {
            State = "merged", UpdatedAt = Now.AddMinutes(1), Signals = [request, Signal("question")]
        }, Now.AddMinutes(1), window)!;
        Assert.Equal(InboxItemState.NeedsTriage, reopened.State);
    }

    [Fact]
    public void ItemWaitingOnOthersMovesToHistoryWhenItsSubjectCloses()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        Assert.Equal(InboxItemState.WaitingExternal, WaitingOnOthers(store).State);
        var merged = store.UpsertEvidence(Evidence() with { State = "merged", UpdatedAt = Now.AddMinutes(1) },
            Now.AddMinutes(1), TimeSpan.FromDays(30))!;
        Assert.Equal(InboxItemState.Done, merged.State);
        Assert.Contains("waiting on others", merged.Note);
        Assert.Contains(store.ListHistory(merged.Id), h => h.Action == "auto_close");
    }

    [Fact]
    public void NewAskOnAClosedItemThatWasWaitingOnOthersIsStillTriaged()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        WaitingOnOthers(store);
        var asked = store.UpsertEvidence(Evidence() with
        {
            State = "merged", UpdatedAt = Now.AddMinutes(1), Signals = [Signal(), Signal("follow-up") with { CreatedAt = Now.AddMinutes(1) }]
        }, Now.AddMinutes(1), TimeSpan.FromDays(30))!;
        Assert.Equal(InboxItemState.NeedsTriage, asked.State);
    }

    [Fact]
    public void SweepMovesClosedItemsThatWereWaitingOnOthers()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var waiting = WaitingOnOthers(store);
        store.UpsertEvidence(Evidence() with { State = "closed", UpdatedAt = Now.AddMinutes(1) }, Now.AddMinutes(1));
        Assert.Equal(InboxItemState.WaitingExternal, store.GetItem(waiting.Id).State);
        Assert.Equal(1, store.CloseQuietClosedItems(Now.AddMinutes(2), TimeSpan.FromDays(30)));
        Assert.Equal(InboxItemState.Done, store.GetItem(waiting.Id).State);
    }

    private static InboxItem WaitingOnOthers(InboxStore store)
    {
        var item = Ready(store);
        var job = store.ReserveEngagement(Reservation(store, item), item.Version, true, Now);
        store.ApplyReport(Report(job, InboxWorkerStatus.WaitingExternal), Now);
        return store.GetItem(item.Id);
    }

    [Fact]
    public void NewSignalRevisionsRetirePreviousRevisionWithoutDeletingHistory()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var first = store.UpsertEvidence(Evidence(), Now)!;
        var updated = store.UpsertEvidence(Evidence() with
        {
            UpdatedAt = Now.AddMinutes(1), Signals = [Signal() with { Revision = "edited", Body = "Another directed question." }]
        }, Now.AddMinutes(1))!;
        Assert.Equal(first.Generation + 1, updated.Generation);
        Assert.Equal(2, updated.Signals.Count);
        Assert.False(updated.Signals.Single(s => s.Revision == "one").IsActive);
        Assert.Equal(updated.Generation, Assert.Single(updated.PendingSignals).Generation);
        var replayed = store.UpsertEvidence(Evidence(), Now.AddMinutes(2))!;
        Assert.Equal(updated.Generation, replayed.Generation);
        Assert.Equal("edited", Assert.Single(replayed.PendingSignals).Revision);
        Assert.Equal(updated.Evidence.Fingerprint(), replayed.Evidence.Fingerprint());
    }

    [Theory]
    [InlineData(nameof(InboxSignalKind.ReviewRequest))]
    [InlineData(nameof(InboxSignalKind.ReReviewRequest))]
    public void CompleteSnapshotRetiresRemovedRequestsButReplayCannotReactivateThem(string kindName)
    {
        var kind = Enum.Parse<InboxSignalKind>(kindName);
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var evidence = Evidence() with { Signals = [Signal() with { Kind = kind }] };
        var first = store.UpsertEvidence(evidence, Now)!;
        var removed = store.UpsertEvidence(evidence with { Signals = [], UpdatedAt = Now.AddMinutes(1) }, Now.AddMinutes(1))!;
        Assert.Single(removed.Signals);
        Assert.Empty(removed.PendingSignals);
        Assert.Equal(first.Generation, removed.Generation);
        var replay = store.UpsertEvidence(evidence with { UpdatedAt = Now.AddMinutes(2) }, Now.AddMinutes(2))!;
        Assert.Empty(replay.PendingSignals);
        Assert.Equal(first.Generation, replay.Generation);
        var newRequest = store.UpsertEvidence(evidence with
        {
            Signals = [Signal("request-again") with { Kind = kind }], UpdatedAt = Now.AddMinutes(3)
        }, Now.AddMinutes(3))!;
        Assert.Equal(first.Generation + 1, newRequest.Generation);
        Assert.Equal(2, newRequest.Signals.Count);
    }

    [Fact]
    public void PartialSnapshotsDoNotRetireRequestsAndMissingMentionsRemainRecorded()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var evidence = Evidence() with
        {
            Signals = [Signal(), Signal("request") with { Kind = InboxSignalKind.ReviewRequest }]
        };
        var first = store.UpsertEvidence(evidence, Now)!;
        var partial = store.UpsertEvidence(evidence with { IsComplete = false, Signals = [] }, Now)!;
        Assert.Equal(2, partial.PendingSignals.Count());
        var complete = store.UpsertEvidence(evidence with { Signals = [] }, Now)!;
        Assert.Equal(first.Generation, complete.Generation);
        Assert.Equal(2, complete.Signals.Count);
        Assert.Equal(InboxSignalKind.PersonalMention, Assert.Single(complete.PendingSignals).Kind);
    }

    [Fact]
    public void InactiveSignalsReceiveAGenerationOnlyWhenFirstObservedActive()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var evidence = Evidence() with { Signals = [Signal(), Signal("later") with { IsActive = false }] };
        var first = store.UpsertEvidence(evidence, Now)!;
        Assert.Equal(1, first.Generation);
        Assert.Equal(0, first.Signals.Single(s => s.Id == "later").Generation);
        var active = store.UpsertEvidence(evidence with { Signals = [Signal(), Signal("later")] }, Now)!;
        Assert.Equal(2, active.Generation);
        Assert.Equal(2, active.PendingSignals.Count());
    }

    [Fact]
    public void CurrentSignalProvenanceCanBeRefinedWithoutInventingAnotherGeneration()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var unknown = Signal() with { Kind = InboxSignalKind.ReviewRequest, AsCodeOwner = null };
        var first = store.UpsertEvidence(Evidence() with { Signals = [unknown] }, Now)!;
        var refined = store.UpsertEvidence(Evidence() with { Signals = [unknown with { AsCodeOwner = false }] }, Now)!;
        Assert.False(Assert.Single(refined.PendingSignals).AsCodeOwner);
        Assert.Equal(first.Generation, refined.Generation);
        Assert.Equal(first.Version + 1, refined.Version);
    }

    [Fact]
    public void ReplayingRetiredRequestRevisionCannotRetireItsCurrentRevisionAtTheSameTimestamp()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var request = Signal() with { Kind = InboxSignalKind.ReReviewRequest };
        var original = Evidence() with { Signals = [request] };
        store.UpsertEvidence(original, Now);
        var updated = store.UpsertEvidence(original with
        {
            Signals = [request with { Revision = "new-request", Body = "Please review again." }]
        }, Now)!;
        var replayed = store.UpsertEvidence(original, Now.AddMinutes(1))!;
        Assert.Equal("new-request", Assert.Single(replayed.PendingSignals).Revision);
        Assert.Equal(updated.Generation, replayed.Generation);
        Assert.Equal(updated.Version, replayed.Version);
        Assert.Equal(updated.Evidence.Fingerprint(), replayed.Evidence.Fingerprint());
    }

    [Theory]
    [InlineData(nameof(InboxQueueOperation.MarkDone), nameof(InboxSignalKind.PersonalMention))]
    [InlineData(nameof(InboxQueueOperation.Dismiss), nameof(InboxSignalKind.PersonalMention))]
    [InlineData(nameof(InboxQueueOperation.MarkDone), nameof(InboxSignalKind.ReReviewRequest))]
    [InlineData(nameof(InboxQueueOperation.Dismiss), nameof(InboxSignalKind.ReReviewRequest))]
    public void FreshPersonalSignalsReopenClosedItemsAndPreserveExplicitSnooze(
        string closeName, string kindName)
    {
        var close = Enum.Parse<InboxQueueOperation>(closeName);
        var kind = Enum.Parse<InboxSignalKind>(kindName);
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var item = Ready(store);
        item = store.ApplyCommand(new InboxQueueCommand
        {
            ItemId = item.Id, ExpectedVersion = item.Version, Operation = InboxQueueOperation.Snooze,
            SnoozedUntil = Now.AddDays(1)
        }, Now);
        item = Command(store, item, close, "Handled the original request.");
        var replay = store.UpsertEvidence(Evidence(), Now)!;
        Assert.Equal(item.State, replay.State);
        var reopened = store.UpsertEvidence(Evidence() with
        {
            Signals = [Signal(), Signal("fresh") with { Kind = kind }]
        }, Now.AddMinutes(1))!;
        Assert.Equal(InboxItemState.NeedsTriage, reopened.State);
        Assert.True(reopened.IsSnoozed(Now));
        Assert.False(reopened.IsSnoozed(Now.AddDays(1)));
        Assert.Equal(item.AcknowledgedGeneration, reopened.AcknowledgedGeneration);
        Assert.Equal("fresh", Assert.Single(reopened.PendingSignals).Id);
    }

    [Fact]
    public void GenericUpdatesAndOwnershipRequestsDoNotReopenDismissedItems()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var item = Command(store, Ready(store), InboxQueueOperation.Dismiss, "Not pursuing this request.");
        var updated = store.UpsertEvidence(Evidence() with
        {
            HeadSha = "new-head",
            Signals = [Signal(), Signal("owner") with { Kind = InboxSignalKind.ReviewRequest, AsCodeOwner = true }]
        }, Now)!;
        Assert.Equal(InboxItemState.Dismissed, updated.State);
        Assert.Equal(item.AcknowledgedGeneration, updated.AcknowledgedGeneration);
    }

    [Theory]
    [InlineData(nameof(InboxRecommendation.Watch))]
    [InlineData(nameof(InboxRecommendation.Uncertain))]
    public void PersonalSignalDemotionRequiresCitedException(string recommendationName)
    {
        var recommendation = Enum.Parse<InboxRecommendation>(recommendationName);
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var item = store.UpsertEvidence(Evidence(), Now)!;
        var decision = Decision(recommendation);
        Assert.Throws<InvalidOperationException>(() => store.RecordTriage(item.Id, item.Version, decision, Now));
        Assert.Throws<InvalidOperationException>(() => store.RecordTriage(item.Id, item.Version, decision with
        {
            PersonalSignalException = "The question was answered after this mention.", EvidenceUrls = []
        }, Now));
        var accepted = store.RecordTriage(item.Id, item.Version, decision with
        {
            PersonalSignalException = "The author answered the question in the cited reply."
        }, Now);
        Assert.Equal(InboxItemState.Watching, accepted.State);
        Assert.Equal(0, accepted.AcknowledgedGeneration);
        Assert.Contains(store.ListHistory(item.Id), h => h.Action == "triage" && h.Detail.Contains("cited reply"));
    }

    [Fact]
    public void OwnershipDoesNotAutomaticallyDismissAndParkingRequiresCitations()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var item = store.UpsertEvidence(Evidence() with
        {
            Signals = [Signal() with { Kind = InboxSignalKind.ReviewRequest, AsCodeOwner = true }]
        }, Now)!;
        Assert.Equal(InboxItemState.NeedsTriage, item.State);
        Assert.Throws<InvalidOperationException>(() => store.RecordTriage(item.Id, item.Version,
            Decision(InboxRecommendation.Watch) with { EvidenceUrls = [] }, Now));
        var parked = store.RecordTriage(item.Id, item.Version, Decision(InboxRecommendation.Watch), Now);
        Assert.Equal(InboxItemState.Watching, parked.State);
        Assert.Single(parked.PendingSignals);
    }

    [Theory]
    [InlineData("schema")]
    [InlineData("summary")]
    [InlineData("reasons")]
    [InlineData("confidence")]
    [InlineData("enum")]
    [InlineData("url")]
    public void InvalidTriageDoesNotChangeItemOrAudit(string field)
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var item = Ready(store);
        var decision = field switch
        {
            "schema" => Decision() with { SchemaVersion = 99 },
            "summary" => Decision() with { Summary = "..." },
            "reasons" => Decision() with { Reasons = [" "] },
            "confidence" => Decision() with { Confidence = double.NaN },
            "enum" => Decision() with { Recommendation = (InboxRecommendation)99 },
            _ => Decision() with { EvidenceUrls = ["file:///private"] }
        };
        Assert.ThrowsAny<Exception>(() => store.RecordTriage(item.Id, item.Version, decision, Now));
        Assert.Equal(item.Version, store.GetItem(item.Id).Version);
        Assert.Equal(2, store.ListHistory().Count);
    }

    [Fact]
    public void CommandsAreLocalCasMutationsWithFutureSnoozeAndRequiredClosingNotes()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var item = Ready(store);
        Assert.Throws<ArgumentException>(() => store.ApplyCommand(new InboxQueueCommand
        {
            ItemId = item.Id, ExpectedVersion = item.Version, Operation = InboxQueueOperation.Snooze, SnoozedUntil = Now
        }, Now));
        Assert.ThrowsAny<ArgumentException>(() => Command(store, item, InboxQueueOperation.Dismiss));
        Assert.Throws<ArgumentException>(() => Command(store, item, InboxQueueOperation.MarkDone, " "));
        var pinned = Command(store, item, InboxQueueOperation.Pin);
        Assert.Throws<InvalidOperationException>(() => Command(store, item, InboxQueueOperation.Unpin));
        var unpinned = Command(store, pinned, InboxQueueOperation.Unpin);
        Assert.Null(unpinned.PinOrder);
        var snoozed = store.ApplyCommand(new InboxQueueCommand
        {
            ItemId = item.Id, ExpectedVersion = unpinned.Version, Operation = InboxQueueOperation.Snooze,
            SnoozedUntil = Now.AddHours(1)
        }, Now);
        var unsnoozed = Command(store, snoozed, InboxQueueOperation.Unsnooze);
        Assert.Null(unsnoozed.SnoozedUntil);
        var done = Command(store, unsnoozed, InboxQueueOperation.MarkDone, "Responded in the linked discussion.");
        Assert.Empty(done.PendingSignals);
        var reopened = Command(store, done, InboxQueueOperation.Reopen);
        Assert.Equal(InboxItemState.ShouldAddress, reopened.State);
        Assert.Empty(store.ListEngagements());
    }

    [Fact]
    public async Task ConcurrentStoreInstancesHaveExactlyOneCasWinner()
    {
        using var workspace = new InboxTestWorkspace();
        using var first = CreateStore(workspace);
        using var second = CreateStore(workspace);
        var item = Ready(first);
        var calls = new[] { first, second }.Select(store => Task.Run(() =>
            Record.Exception(() => Command(store, item, InboxQueueOperation.Pin)))).ToArray();
        var results = await Task.WhenAll(calls);
        Assert.Single(results, e => e == null);
        Assert.IsType<InvalidOperationException>(Assert.Single(results, e => e != null));
        Assert.Equal(item.Version + 1, first.GetItem(item.Id).Version);
        Assert.Single(first.ListHistory(), h => h.Action == "Pin");
    }

    [Fact]
    public async Task ConcurrentEvidenceIngestionDoesNotLoseSignals()
    {
        using var workspace = new InboxTestWorkspace();
        using var first = CreateStore(workspace);
        using var second = CreateStore(workspace);
        await Task.WhenAll(Enumerable.Range(1, 12).Select(i => Task.Run(() =>
            (i % 2 == 0 ? first : second).UpsertEvidence(Evidence() with { Signals = [Signal($"signal-{i}")] }, Now))));
        var item = first.GetItem("item");
        Assert.Equal(12, item.Generation);
        Assert.Equal(12, item.PendingSignals.Count());
        Assert.Equal(Enumerable.Range(1, 12).Select(i => (long)i), item.Signals.Select(s => s.Generation).Order());
    }

    [Fact]
    public void StableAccountIdentitySurvivesLoginRenameButRejectsOtherHostOrId()
    {
        using var workspace = new InboxTestWorkspace();
        string profile;
        using (var store = CreateStore(workspace))
        {
            profile = store.ProfileDirectory;
            Ready(store);
        }
        using (var renamed = new InboxStore(profile, Account with { Host = "GITHUB.COM", Login = "renamed" }))
        {
            Assert.Single(renamed.ListItems());
            Assert.Null(renamed.UpsertEvidence(Evidence("own") with { Author = "RENAMED" }, Now));
        }
        Assert.Throws<InvalidOperationException>(() => new InboxStore(profile, Account with { Id = "99" }));
        Assert.Throws<InvalidOperationException>(() => new InboxStore(profile, Account with { Host = "github.example.com" }));
        using var reopened = CreateStore(workspace);
        Assert.Single(reopened.ListItems());
    }

    [Theory]
    [InlineData("PRAGMA user_version = 99;")]
    [InlineData("PRAGMA user_version = 0;")]
    [InlineData("DROP INDEX one_unfinished_engagement;")]
    [InlineData("DELETE FROM metadata WHERE key = 'account';")]
    [InlineData("DROP TABLE reports;")]
    public void UnsupportedOrIncompleteSchemaFailsWithoutResettingData(string mutation)
    {
        using var workspace = new InboxTestWorkspace();
        string profile;
        using (var store = CreateStore(workspace))
        {
            profile = store.ProfileDirectory;
            Ready(store);
        }
        using (var connection = Database(profile))
        {
            using var command = connection.CreateCommand();
            command.CommandText = mutation;
            command.ExecuteNonQuery();
        }
        Assert.ThrowsAny<Exception>(() => new InboxStore(profile, Account));
        using var inspect = Database(profile);
        using var check = inspect.CreateCommand();
        check.CommandText = "SELECT COUNT(*) FROM items;";
        Assert.Equal(1L, check.ExecuteScalar());
    }

    [Fact]
    public void InvalidDatabaseBytesAreNotReplaced()
    {
        using var workspace = new InboxTestWorkspace();
        var profile = Path.Combine(workspace.DirectoryPath, "profile");
        Directory.CreateDirectory(profile);
        var path = Path.Combine(profile, "queue.db");
        var bytes = "This is not a SQLite database."u8.ToArray();
        File.WriteAllBytes(path, bytes);
        Assert.Throws<SqliteException>(() => new InboxStore(profile, Account));
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Fact]
    public void SqlValuesAreParameterizedAndAuditIsBoundedAndRedacted()
    {
        using var workspace = new InboxTestWorkspace();
        using var store = CreateStore(workspace);
        var item = Ready(store, "item'; DROP TABLE items; --");
        item = Command(store, item, InboxQueueOperation.Pin);
        var note = "Answered; Authorization: Bearer abc.def.xyz; ghp_notarealtoken; password=supersecret";
        Command(store, item, InboxQueueOperation.MarkDone, note);
        var history = store.ListHistory(item.Id, 2);
        Assert.Equal(2, history.Count);
        Assert.True(history[0].Id > history[1].Id);
        Assert.DoesNotContain("notarealtoken", history[0].Detail);
        Assert.DoesNotContain("abc.def.xyz", history[0].Detail);
        Assert.DoesNotContain("supersecret", history[0].Detail);
        Assert.Contains("[redacted]", history[0].Detail);
        Assert.Single(store.ListItems());
        Assert.Empty(store.ListHistory("another-item"));
        Assert.Throws<ArgumentOutOfRangeException>(() => store.ListHistory(limit: 0));
    }

    [Fact]
    public void DisposingStoreReleasesDatabaseAndRejectsSubsequentCalls()
    {
        using var workspace = new InboxTestWorkspace();
        var store = CreateStore(workspace);
        Ready(store);
        store.Dispose();
        store.Dispose();
        Assert.Throws<ObjectDisposedException>(() => store.ListItems());
        var path = Path.Combine(store.ProfileDirectory, "queue.db");
        using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.True(exclusive.Length > 0);
    }

    internal static InboxStore CreateStore(InboxTestWorkspace workspace) =>
        new(Path.Combine(workspace.DirectoryPath, "profile"), Account);

    internal static InboxSignal Signal(string id = "comment") => new()
    {
        Id = id, Revision = "one", Kind = InboxSignalKind.PersonalMention, CreatedAt = Now,
        Url = "https://github.com/owner/repo/pull/42#issuecomment-1",
        Actor = "author", Target = "reviewer", Body = "@reviewer could you answer this question?"
    };

    internal static InboxEvidence Evidence(string id = "item") => InboxContractTests.Evidence(id) with
    {
        UpdatedAt = Now, Signals = [Signal()]
    };

    internal static InboxTriageDecision Decision(InboxRecommendation recommendation = InboxRecommendation.ShouldAddress) => new()
    {
        Recommendation = recommendation, Summary = "A directed question needs an answer.",
        Reasons = ["The source contains an unanswered question about the API contract."],
        EvidenceUrls = ["https://github.com/owner/repo/pull/42#issuecomment-1"], Confidence = 0.95
    };

    internal static InboxItem Ready(InboxStore store, string id = "item")
    {
        var item = store.UpsertEvidence(Evidence(id), Now)!;
        return store.RecordTriage(item.Id, item.Version, Decision(), Now);
    }

    internal static InboxItem Command(InboxStore store, InboxItem item, InboxQueueOperation operation, string? note = null) =>
        store.ApplyCommand(new InboxQueueCommand
        {
            ItemId = item.Id, ExpectedVersion = item.Version, Operation = operation, Note = note
        }, Now);

    internal static InboxEngagement Reservation(InboxStore store, InboxItem item)
    {
        var id = Guid.NewGuid().ToString();
        var workerId = Guid.NewGuid().ToString();
        var root = Path.GetDirectoryName(store.ProfileDirectory)!;
        var manager = Path.Combine(root, "session-state", Guid.NewGuid().ToString());
        var worker = Path.Combine(root, "session-state", workerId);
        return new InboxEngagement
        {
            Id = id, ItemId = item.Id, WorkerSessionId = workerId, ManagerSessionFolder = manager,
            WorkerSessionFolder = worker, HandoffPath = Path.Combine(manager, "files", id, "handoff.md"),
            EnvelopePath = Path.Combine(manager, "files", id, "handoff.json"),
            ResultDirectory = Path.Combine(worker, "files", "inbox"), ProfileDirectory = store.ProfileDirectory,
            CreatedAt = Now, EvidenceVersion = item.Version, SignalGeneration = item.Generation
        };
    }

    internal static InboxWorkerReport Report(InboxEngagement job, InboxWorkerStatus status, long sequence = 1) => new()
    {
        EngagementId = job.Id, WorkerSessionId = job.WorkerSessionId, SignalGeneration = job.SignalGeneration,
        Sequence = sequence, Status = status, Summary = $"Worker reported {status} with a recorded explanation."
    };

    internal static SqliteConnection Database(string profile)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(profile, "queue.db"), Pooling = false
        }.ToString());
        connection.Open();
        return connection;
    }
}
