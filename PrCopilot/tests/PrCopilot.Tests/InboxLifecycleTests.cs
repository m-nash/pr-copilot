// Licensed under the MIT License.

using PrCopilot.Inbox;

namespace PrCopilot.Tests;

public class InboxLifecycleTests
{
    [Fact]
    public async Task RestartReconcilesOfflineOutcomeWithoutLosingNewerMention()
    {
        using var workspace = new InboxTestWorkspace();
        var home = Path.Combine(workspace.DirectoryPath, ".copilot");
        var profile = Path.Combine(home, "gh-inbox", "github.com", "42");
        var sessions = Path.Combine(home, "session-state");
        var firstSession = Path.Combine(sessions, Guid.NewGuid().ToString());
        Directory.CreateDirectory(firstSession);
        var github = new InboxCoordinatorGitHubFake();
        var clock = new InboxTestClock();
        InboxEngagement engagement;
        var store = new InboxStore(profile, github.Account);
        await using (var manager = new InboxCoordinator(store, github, new InboxCoordinatorLauncherFake(), firstSession, clock: clock))
        {
            var item = store.UpsertEvidence(InboxCoordinatorFixture.Evidence(), clock.GetUtcNow())!;
            item = manager.Triage(item.Id, item.Version, new InboxTriageDecision
            {
                Recommendation = InboxRecommendation.ShouldAddress,
                Summary = "A direct question needs attention.",
                Reasons = ["Personal mention from author."],
                EvidenceUrls = [item.Evidence.Url],
                Confidence = 1
            });
            engagement = await manager.EngageAsync(item.Id, item.Version, true, null, CancellationToken.None);
            var active = Report(engagement, 1, InboxWorkerStatus.Active);
            await InboxHandoffFiles.PersistReportAsync(engagement, active, CancellationToken.None);
            manager.Report(active);
            var waiting = Report(engagement, 2, InboxWorkerStatus.AwaitingUser);
            await InboxHandoffFiles.PersistReportAsync(engagement, waiting, CancellationToken.None);
            manager.Report(waiting);
        }

        await InboxHandoffFiles.PersistReportAsync(engagement,
            Report(engagement, 3, InboxWorkerStatus.Completed), CancellationToken.None);
        var secondSession = Path.Combine(sessions, Guid.NewGuid().ToString());
        Directory.CreateDirectory(secondSession);
        var reopenedStore = new InboxStore(profile, github.Account);
        await using var resumed = new InboxCoordinator(reopenedStore, github, new InboxCoordinatorLauncherFake(), secondSession, clock: clock);
        var evidence = InboxCoordinatorFixture.Evidence();
        reopenedStore.UpsertEvidence(evidence with
        {
            Signals = [evidence.Signals[0] with { Revision = "2", Body = "@reviewer a new question." }]
        }, clock.GetUtcNow());
        await resumed.PollOnceAsync(CancellationToken.None);

        var result = resumed.GetItem(evidence.Id);
        Assert.Equal(InboxWorkerStatus.Completed, resumed.GetEngagement(engagement.Id).Status);
        Assert.Equal(engagement.SignalGeneration, result.AcknowledgedGeneration);
        Assert.True(result.Generation > result.AcknowledgedGeneration);
        Assert.NotEmpty(result.PendingSignals);
        Assert.Equal(InboxItemState.NeedsTriage, result.State);
        Assert.Null(result.ActiveEngagementId);
        Assert.True(File.Exists(engagement.HandoffPath));
        resumed.Report(Report(engagement, 2, InboxWorkerStatus.AwaitingUser));
        Assert.Equal(InboxItemState.NeedsTriage, resumed.GetItem(evidence.Id).State);
    }

    private static InboxWorkerReport Report(InboxEngagement engagement, long sequence, InboxWorkerStatus status) => new()
    {
        EngagementId = engagement.Id,
        WorkerSessionId = engagement.WorkerSessionId,
        SignalGeneration = engagement.SignalGeneration,
        Sequence = sequence,
        Status = status,
        Summary = status == InboxWorkerStatus.Completed ? "The captured request was handled in this fixture." : "Fixture progress."
    };
}
