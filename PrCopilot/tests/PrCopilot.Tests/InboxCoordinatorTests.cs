// Licensed under the MIT License.

using PrCopilot.Inbox;

namespace PrCopilot.Tests;

public class InboxCoordinatorTests
{
    [Fact]
    public async Task EngageRequiresExplicitApproval()
    {
        await using var f = new InboxCoordinatorFixture();
        var item = f.Ready();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            f.Coordinator.EngageAsync(item.Id, item.Version, false, null, CancellationToken.None));
        Assert.Empty(f.Launcher.Launches);
        Assert.Empty(f.Store.ListEngagements());
    }

    [Fact]
    public async Task NonTopItemIsHandedOffAndRemainsLaunchingUntilAcknowledged()
    {
        await using var f = new InboxCoordinatorFixture();
        var top = f.Ready(1);
        var selected = f.Ready(2);
        f.Store.ApplyCommand(new InboxQueueCommand
        {
            ItemId = top.Id, ExpectedVersion = top.Version, Operation = InboxQueueOperation.Pin, PinOrder = 0
        }, f.Clock.GetUtcNow());
        var job = await f.Coordinator.EngageAsync(selected.Id, selected.Version, true, "Focus on the question.", CancellationToken.None);
        Assert.Equal(selected.Id, Assert.Single(f.Launcher.Launches).ItemId);
        Assert.Equal(InboxWorkerStatus.Launching, job.Status);
        Assert.True(File.Exists(job.HandoffPath));
        Assert.Equal(InboxItemState.Launching, f.Store.GetItem(selected.Id).State);
        f.Coordinator.Report(new InboxWorkerReport
        {
            EngagementId = job.Id, WorkerSessionId = job.WorkerSessionId, SignalGeneration = job.SignalGeneration,
            Sequence = 1, Status = InboxWorkerStatus.Active, Summary = "Handoff loaded."
        });
        Assert.Equal(InboxItemState.Active, f.Store.GetItem(selected.Id).State);
    }

    [Fact]
    public async Task LaunchFailureRemainsVisibleAndUnacknowledged()
    {
        await using var f = new InboxCoordinatorFixture();
        var item = f.Ready();
        f.Launcher.Failure = new InvalidOperationException("Windows Terminal unavailable");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            f.Coordinator.EngageAsync(item.Id, item.Version, true, null, CancellationToken.None));
        var job = Assert.Single(f.Store.ListEngagements());
        Assert.Contains("unavailable", job.LaunchError);
        Assert.Equal(0, f.Store.GetItem(item.Id).AcknowledgedGeneration);
    }

    [Fact]
    public async Task NineEnrichmentJobsNeverExceedEightConcurrentOperations()
    {
        await using var f = new InboxCoordinatorFixture();
        f.GitHub.Notifications = (_, _, _) => new InboxNotificationPage
        {
            Items = Enumerable.Range(1, 9).Select(InboxCoordinatorFixture.Notification).ToList()
        };
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.GitHub.Evidence = async (notification, ct) =>
        {
            await release.Task.WaitAsync(ct);
            return InboxCoordinatorFixture.Evidence(int.Parse(notification.ThreadId));
        };
        var poll = f.Coordinator.PollOnceAsync(CancellationToken.None);
        try
        {
            await WaitUntil(() => f.GitHub.EvidenceCalls == 8);
            Assert.Equal(8, f.GitHub.Peak);
        }
        finally
        {
            release.TrySetResult();
        }
        await poll;
        Assert.Equal(9, f.Store.ListItems().Count);
        Assert.Equal(8, f.GitHub.Peak);
        Assert.Empty(f.Launcher.Launches);
    }

    [Fact]
    public async Task PaginationFailureDoesNotAdvanceWatermarkOrConsumeRawWork()
    {
        await using var f = new InboxCoordinatorFixture();
        f.GitHub.Notifications = (_, page, _) => page == null
            ? new InboxNotificationPage { Items = [InboxCoordinatorFixture.Notification(1)], NextPageUrl = "next" }
            : throw new IOException("Page two unavailable");
        await f.Coordinator.PollOnceAsync(CancellationToken.None);
        Assert.Null(f.Store.ReadPollState().Watermark);
        Assert.Single(f.Store.PendingNotifications(f.Clock.GetUtcNow(), 100));
        Assert.Contains("Page two", f.Store.ReadPollState().Error);
    }

    [Fact]
    public async Task SnapshotPagesExposeEveryItemAndStableIdentifiers()
    {
        await using var f = new InboxCoordinatorFixture();
        for (var i = 1; i <= 4; i++)
            f.Ready(i);
        var first = f.Coordinator.Snapshot(new InboxQuery { Limit = 2 });
        var second = f.Coordinator.Snapshot(new InboxQuery { Limit = 2, Offset = 2 });
        Assert.Equal(4, first.TotalCount);
        Assert.Equal(4, first.Items.Concat(second.Items).Select(i => i.Id).Distinct().Count());
        Assert.Empty(f.Launcher.Launches);
    }

    [Fact]
    public async Task SuccessfulPollMustNotEraseCorruptWorkerReportError()
    {
        await using var f = new InboxCoordinatorFixture();
        var item = f.Ready();
        var job = await f.Coordinator.EngageAsync(item.Id, item.Version, true, null, CancellationToken.None);
        var path = await InboxHandoffFiles.PersistReportAsync(job, new InboxWorkerReport
        {
            EngagementId = job.Id, WorkerSessionId = job.WorkerSessionId, SignalGeneration = job.SignalGeneration,
            Sequence = 1, Status = InboxWorkerStatus.Active, Summary = "Starting."
        }, CancellationToken.None);
        await File.WriteAllTextAsync(path, "{ invalid");
        await f.Coordinator.PollOnceAsync(CancellationToken.None);
        Assert.False(string.IsNullOrWhiteSpace(f.Store.ReadPollState().Error));
        Assert.Equal(InboxWorkerStatus.Launching, f.Store.GetEngagement(job.Id).Status);
    }

    [Fact]
    public async Task RefreshMustRespectServerMinimumPollInterval()
    {
        await using var f = new InboxCoordinatorFixture();
        f.GitHub.Notifications = (_, _, _) => new InboxNotificationPage { NotModified = true, PollIntervalSeconds = 120 };
        await f.Coordinator.PollOnceAsync(CancellationToken.None);
        f.Coordinator.Refresh();
        await f.Coordinator.PollOnceAsync(CancellationToken.None);
        Assert.Single(f.GitHub.Calls);
        f.Clock.Advance(TimeSpan.FromSeconds(120));
        await f.Coordinator.PollOnceAsync(CancellationToken.None);
        Assert.Equal(2, f.GitHub.Calls.Count);
    }

    [Fact]
    public async Task SuccessfulPollKeepsDeferredEnrichmentFailureVisible()
    {
        await using var f = new InboxCoordinatorFixture();
        var notification = InboxCoordinatorFixture.Notification(1);
        f.Store.EnqueueNotification(notification);
        f.Store.FailNotification(notification, "Repository access denied", f.Clock.GetUtcNow().AddHours(1));
        f.Store.WritePollState(new InboxPollState { Error = "Repository access denied" });
        await f.Coordinator.PollOnceAsync(CancellationToken.None);
        Assert.Contains("Repository access denied", f.Store.ReadPollState().Error);
        Assert.Single(f.Store.PendingNotifications(DateTimeOffset.MaxValue, 100));
    }

    [Fact]
    public async Task SnoozeExpirationWakesManagerDuringGitHubBackoff()
    {
        await using var f = new InboxCoordinatorFixture();
        var item = f.Ready();
        f.Store.ApplyCommand(new InboxQueueCommand
        {
            ItemId = item.Id, ExpectedVersion = item.Version, Operation = InboxQueueOperation.Snooze,
            SnoozedUntil = f.Clock.GetUtcNow().AddMinutes(1)
        }, f.Clock.GetUtcNow());
        f.Store.WritePollState(new InboxPollState { NextAttemptAt = f.Clock.GetUtcNow().AddHours(1), Error = "Rate limited" });
        f.Coordinator.Start();
        var initial = await f.Coordinator.WaitForWorkAsync(null, CancellationToken.None);
        var pending = f.Coordinator.WaitForWorkAsync(initial.Revision, CancellationToken.None);
        f.Clock.Advance(TimeSpan.FromMinutes(2));
        await f.Coordinator.PollOnceAsync(CancellationToken.None);
        var changed = await pending.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Contains(changed.NewAttention, row => row.Id == item.Id);
        Assert.Empty(f.GitHub.Calls);
    }

    [Fact]
    public async Task TriageWorkIsCompactAndCarriesThePriorDecision()
    {
        await using var f = new InboxCoordinatorFixture();
        var item = f.Ready(5);
        var evidence = InboxCoordinatorFixture.Evidence(5);
        var followUp = evidence.Signals[0] with
        {
            Id = "comment-5b", Body = "@reviewer one more question.", CreatedAt = evidence.Signals[0].CreatedAt.AddMinutes(30)
        };
        f.Store.UpsertEvidence(evidence with { Signals = [evidence.Signals[0], followUp] }, f.Clock.GetUtcNow());
        var work = await f.Coordinator.WaitForWorkAsync(null, CancellationToken.None);
        var packet = Assert.Single(work.Triage);
        Assert.Equal(item.Id, packet.Id);
        Assert.Equal("A personal question needs an answer.", packet.PriorTriage?.Summary);
        Assert.Equal("@reviewer one more question.", Assert.Single(packet.NewSignals).Body);
        Assert.Null(Assert.Single(packet.EarlierSignals).Body);
        Assert.True(packet.PersonalSignalExceptionRequired);
        Assert.True(InboxJson.Serialize(work).Length < 8 * 1024);
    }

    [Fact]
    public async Task WatchedItemUpdatesDoNotWakeTheManager()
    {
        await using var f = new InboxCoordinatorFixture();
        var evidence = InboxCoordinatorFixture.Evidence(6);
        var request = evidence.Signals[0] with { Kind = InboxSignalKind.ReviewRequest };
        var created = f.Store.UpsertEvidence(evidence with { Signals = [request] }, f.Clock.GetUtcNow())!;
        var watched = f.Store.RecordTriage(created.Id, created.Version, new InboxTriageDecision
        {
            Recommendation = InboxRecommendation.Watch, Summary = "Routine ownership request.",
            Reasons = ["The request came from ownership automation."], EvidenceUrls = [created.Evidence.Url], Confidence = 0.9
        }, f.Clock.GetUtcNow());
        f.GitHub.Notifications = (_, _, _) => new InboxNotificationPage { Items = [InboxCoordinatorFixture.Notification(6)] };
        f.GitHub.Evidence = (_, _) => Task.FromResult(evidence with { Signals = [request with { AsCodeOwner = true }] });
        f.Coordinator.Start();
        var initial = await f.Coordinator.WaitForWorkAsync(null, CancellationToken.None);
        using var cancel = new CancellationTokenSource();
        var pending = f.Coordinator.WaitForWorkAsync(initial.Revision, cancel.Token);
        await WaitUntil(() => f.Store.GetItem(watched.Id).Version > watched.Version);
        await Task.Delay(200);
        Assert.False(pending.IsCompleted);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Fact]
    public async Task BatchTriageRecordsEachResultWithoutEchoingTheManagersOwnDecisions()
    {
        await using var f = new InboxCoordinatorFixture();
        f.Store.UpsertEvidence(InboxCoordinatorFixture.Evidence(8), f.Clock.GetUtcNow());
        f.Coordinator.Start();
        var first = await f.Coordinator.WaitForWorkAsync(null, CancellationToken.None);
        var packet = Assert.Single(first.Triage);
        object Decision(string recommendation) => new
        {
            itemId = packet.Id, expectedVersion = packet.Version,
            decision = new
            {
                recommendation, summary = "A direct question needs an answer.", reasons = new[] { "The author asked the user directly." },
                evidenceUrls = new[] { packet.Url }, confidence = 0.9
            }
        };
        var results = f.Coordinator.TriageBatch(InboxJson.Serialize(new[] { Decision("should_address"), Decision("watch") }));
        Assert.True(results[0].Success);
        Assert.Equal(InboxItemState.ShouldAddress, results[0].State);
        Assert.False(results[1].Success);
        Assert.Equal(packet.Id, results[1].ItemId);
        using var quiet = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.Coordinator.WaitForWorkAsync(first.Revision, quiet.Token));
    }

    [Fact]
    public async Task ReadyItemsDecidedOutsideTheManagerAreStillReported()
    {
        await using var f = new InboxCoordinatorFixture();
        var item = f.Store.UpsertEvidence(InboxCoordinatorFixture.Evidence(9), f.Clock.GetUtcNow())!;
        f.Coordinator.Start();
        var first = await f.Coordinator.WaitForWorkAsync(null, CancellationToken.None);
        f.Store.RecordTriage(item.Id, item.Version, new InboxTriageDecision
        {
            Recommendation = InboxRecommendation.ShouldAddress, Summary = "A direct question needs an answer.",
            Reasons = ["The author asked the user directly."], EvidenceUrls = [item.Evidence.Url], Confidence = 0.9
        }, f.Clock.GetUtcNow());
        var pending = f.Coordinator.WaitForWorkAsync(first.Revision, CancellationToken.None);
        await f.Coordinator.PollOnceAsync(CancellationToken.None);
        var next = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(item.Id, Assert.Single(next.NewAttention).Id);
    }

    [Fact]
    public async Task TriageBatchStaysWithinTheInlineToolOutputBudget()
    {
        await using var f = new InboxCoordinatorFixture();
        for (var number = 1; number <= 8; number++)
        {
            var evidence = InboxCoordinatorFixture.Evidence(number);
            f.Store.UpsertEvidence(evidence with
            {
                Body = new string('b', 3000),
                Signals = [evidence.Signals[0] with { Body = "@reviewer " + new string('s', 1200) }]
            }, f.Clock.GetUtcNow());
        }
        var work = await f.Coordinator.WaitForWorkAsync(null, CancellationToken.None);
        Assert.InRange(work.Triage.Count, 1, 7);
        Assert.True(InboxJson.SerializeForModel(work).Length <= 16 * 1024);
    }

    [Fact]
    public async Task TriageBatchPrefersTheNewestRequests()
    {
        await using var f = new InboxCoordinatorFixture();
        for (var number = 1; number <= 9; number++)
        {
            var evidence = InboxCoordinatorFixture.Evidence(number);
            f.Store.UpsertEvidence(evidence with
            {
                Signals = [evidence.Signals[0] with { CreatedAt = evidence.Signals[0].CreatedAt.AddDays(number) }]
            }, f.Clock.GetUtcNow());
        }
        f.Coordinator.Start();
        var work = await f.Coordinator.WaitForWorkAsync(null, CancellationToken.None);
        Assert.Equal(Enumerable.Range(2, 8).Reverse().Select(n => $"node-{n}"), work.Triage.Select(p => p.Id));
        Assert.Equal(9, work.Counts.Triage);
    }

    [Fact]
    public async Task ItemsFromAnOlderEvidenceBuilderAreRebuiltBeforeTriage()
    {
        await using var f = new InboxCoordinatorFixture();
        f.Store.MarkEvidenceBuilder(1, f.Clock.GetUtcNow());
        var item = f.Store.UpsertEvidence(InboxCoordinatorFixture.Evidence(4), f.Clock.GetUtcNow())!;
        f.Clock.Advance(TimeSpan.FromMinutes(1));
        f.Coordinator.PrepareQueue();
        var before = await f.Coordinator.WaitForWorkAsync(null, CancellationToken.None);
        Assert.Empty(before.Triage);
        Assert.Equal(1, before.Counts.AwaitingRefresh);
        await f.Coordinator.PollOnceAsync(CancellationToken.None);
        Assert.Equal(new[] { item.Id }, f.GitHub.Refreshed.ToArray());
        var after = await f.Coordinator.WaitForWorkAsync(null, CancellationToken.None);
        Assert.Equal(item.Id, Assert.Single(after.Triage).Id);
    }

    [Fact]
    public async Task StartMovesQuietClosedItemsToHistoryBeforeTriage()
    {
        await using var f = new InboxCoordinatorFixture();
        var evidence = InboxCoordinatorFixture.Evidence(7);
        var merged = f.Store.UpsertEvidence(evidence with
        {
            State = "merged", Signals = [evidence.Signals[0] with { Kind = InboxSignalKind.ReviewRequest }]
        }, f.Clock.GetUtcNow())!;
        Assert.Equal(InboxItemState.NeedsTriage, merged.State);
        f.Coordinator.Start();
        Assert.Equal(InboxItemState.Done, f.Store.GetItem(merged.Id).State);
    }

    [Fact]
    public async Task IdleWaitReturnsTheSameRevisionBeforeTheClientTimeout()
    {
        await using var f = new InboxCoordinatorFixture();
        f.Coordinator.Start();
        var first = await f.Coordinator.WaitForWorkAsync(null, CancellationToken.None);
        var idle = await f.Coordinator.WaitForWorkAsync(first.Revision, CancellationToken.None, idleAfter: TimeSpan.FromMilliseconds(200))
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(idle.Idle);
        Assert.Equal(first.Revision, idle.Revision);
        Assert.Empty(idle.Triage);
    }

    [Fact]
    public async Task BackgroundWaitEndsOnlyForWorkTheManagerHasNotReceived()
    {
        await using var f = new InboxCoordinatorFixture();
        var ready = f.Ready(1);
        f.Coordinator.Start();
        var shown = await f.Coordinator.WaitForWorkAsync(null, CancellationToken.None, waitForChange: false);
        Assert.Equal(ready.Id, Assert.Single(shown.NewAttention).Id);

        var waiting = f.Coordinator.WaitForUndeliveredWorkAsync(CancellationToken.None);
        f.Coordinator.Command(new InboxQueueCommand
        {
            ItemId = ready.Id,
            ExpectedVersion = ready.Version,
            Operation = InboxQueueOperation.Pin,
            PinOrder = 1
        });
        await Task.Delay(200);
        Assert.False(waiting.IsCompleted);

        var fresh = f.Store.UpsertEvidence(InboxCoordinatorFixture.Evidence(2), f.Clock.GetUtcNow())!;
        await f.Coordinator.PollOnceAsync(CancellationToken.None);
        Assert.Equal(1, (await waiting.WaitAsync(TimeSpan.FromSeconds(5))).Triage);
        var next = await f.Coordinator.WaitForWorkAsync(shown.Revision, CancellationToken.None, waitForChange: false);
        var packet = Assert.Single(next.Triage);
        Assert.Equal(fresh.Id, packet.Id);

        f.Coordinator.TriageBatch(InboxJson.Serialize(new[]
        {
            new
            {
                itemId = packet.Id, expectedVersion = packet.Version,
                decision = new
                {
                    recommendation = "should_address", summary = "A direct question needs an answer.",
                    reasons = new[] { "The author asked the user directly." }, evidenceUrls = new[] { packet.Url }, confidence = 0.9
                }
            }
        }));
        await f.Coordinator.WaitForWorkAsync(next.Revision, CancellationToken.None, waitForChange: false);
        var quiet = f.Coordinator.WaitForUndeliveredWorkAsync(CancellationToken.None);
        await Task.Delay(200);
        Assert.False(quiet.IsCompleted);
    }

    [Fact]
    public async Task BackgroundWaitReportsASustainedPollingFailureOnceAndIgnoresBriefOnes()
    {
        await using var f = new InboxCoordinatorFixture();
        f.GitHub.Notifications = (_, _, _) => throw new InvalidOperationException("GitHub read failed with HTTP 503");
        f.Coordinator.Start();
        var shown = await f.Coordinator.WaitForWorkAsync(null, CancellationToken.None, waitForChange: false);
        var waiting = f.Coordinator.WaitForUndeliveredWorkAsync(CancellationToken.None);
        f.Clock.Advance(TimeSpan.FromMinutes(10));
        await f.Coordinator.PollOnceAsync(CancellationToken.None);
        await Task.Delay(200);
        Assert.False(waiting.IsCompleted);

        f.Clock.Advance(InboxCoordinator.SustainedPollFailure);
        await f.Coordinator.PollOnceAsync(CancellationToken.None);
        Assert.True((await waiting.WaitAsync(TimeSpan.FromSeconds(5))).PollFailing);
        Assert.True((await f.Coordinator.WaitForWorkAsync(shown.Revision, CancellationToken.None, waitForChange: false)).NewPollFailure);

        var quiet = f.Coordinator.WaitForUndeliveredWorkAsync(CancellationToken.None);
        f.Clock.Advance(TimeSpan.FromMinutes(5));
        await f.Coordinator.PollOnceAsync(CancellationToken.None);
        await Task.Delay(200);
        Assert.False(quiet.IsCompleted);
    }

    [Fact]
    public async Task ModelFacingStatusAndItemRepliesOmitSnapshotsAndEvidence()
    {
        await using var f = new InboxCoordinatorFixture();
        InboxItem item = f.Ready(1);
        for (var number = 2; number <= 40; number++)
            item = f.Ready(number);
        var status = PrCopilot.Tools.InboxFlowTools.StatusReply(new InboxRpcResponse { Success = true, Snapshot = f.Coordinator.Snapshot() });
        var reply = PrCopilot.Tools.InboxFlowTools.ItemReply(new InboxRpcResponse { Success = true, Item = item });
        Assert.True(status.Length < 300, status);
        Assert.Contains("\"isRunning\":false", status);
        Assert.True(reply.Length < 400, reply);
        Assert.Contains($"\"version\":{item.Version}", reply);
        Assert.DoesNotContain("please take a look", reply);
    }

    [Fact]
    public void ManagerWithNothingToDoGetsARunnableQuotedWaiterCommand()
    {
        var work = new InboxWork { Revision = "r1", IsRunning = true, Counts = new InboxWorkCounts(0, 0, 0, 0, 0, 0) };
        var reply = System.Text.Json.Nodes.JsonNode.Parse(InboxJson.SerializeForModel(PrCopilot.Tools.InboxFlowTools.NextStepReply(
            work, null, longPoll: false, @"C:\Users\o'brien\.copilot\gh-inbox\github.com\42", @"C:\Users\o'brien\bin\PrCopilot.exe")))!;
        Assert.Equal("wait", (string?)reply["action"]);
        Assert.Equal(@"& 'C:\Users\o''brien\bin\PrCopilot.exe' --inbox-wait --profile 'C:\Users\o''brien\.copilot\gh-inbox\github.com\42'",
            (string?)reply["waitCommand"]);
    }

    [Fact]
    public void TriageRepliesCarryTheProfilesTriageRulesWhenTheyFit()
    {
        using var workspace = new InboxTestWorkspace();
        var work = new InboxWork
        {
            Revision = "r1",
            IsRunning = true,
            Counts = new InboxWorkCounts(1, 0, 0, 0, 0, 0),
            Triage =
            [
                new InboxTriagePacket
                {
                    Id = "i1",
                    Version = 1,
                    Repository = "owner/repo",
                    Number = 1,
                    IsPullRequest = true,
                    Title = "Title",
                    Url = "https://github.com/owner/repo/pull/1",
                    Author = "alice",
                    SubjectState = "open",
                    Body = "",
                    WatchAllowed = true,
                    PersonalSignalExceptionRequired = false
                }
            ]
        };
        System.Text.Json.Nodes.JsonNode Reply() => System.Text.Json.Nodes.JsonNode.Parse(InboxJson.SerializeForModel(
            PrCopilot.Tools.InboxFlowTools.NextStepReply(work, null, longPoll: false, workspace.DirectoryPath, "PrCopilot.exe")))!;
        var path = Path.Combine(workspace.DirectoryPath, InboxRuleFile.TriageRulesFileName);

        Assert.Null((string?)Reply()["triageRules"]);
        File.WriteAllText(path, "Docs-only pull requests are low priority.\n");
        var reply = Reply();
        Assert.Equal("Docs-only pull requests are low priority.", (string?)reply["triageRules"]);
        Assert.Contains("Apply triageRules", (string?)reply["instructions"]);
        File.WriteAllText(path, new string('x', 17 * 1024));
        reply = Reply();
        Assert.Null((string?)reply["triageRules"]);
        Assert.Contains("was not applied", (string?)reply["instructions"]);
    }

    [Fact]
    public async Task RefreshOnlyRevisitsOpenItemsStillInTheQueue()
    {
        await using var f = new InboxCoordinatorFixture();
        var open = f.Ready(1);
        f.Store.UpsertEvidence(InboxCoordinatorFixture.Evidence(2) with { State = "merged" }, f.Clock.GetUtcNow());
        var handled = f.Ready(3);
        f.Store.ApplyCommand(new InboxQueueCommand
        {
            ItemId = handled.Id, ExpectedVersion = handled.Version, Operation = InboxQueueOperation.MarkDone, Note = "Handled."
        }, f.Clock.GetUtcNow());
        f.Clock.Advance(TimeSpan.FromMinutes(20));
        await f.Coordinator.PollOnceAsync(CancellationToken.None);
        Assert.Equal(new[] { open.Id }, f.GitHub.Refreshed.ToArray());
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }
}
