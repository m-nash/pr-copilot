// Licensed under the MIT License.

using System.Diagnostics;
using System.Text.Json;
using PrCopilot.Inbox;
using static PrCopilot.Tests.InboxAutoReviewFixture;

namespace PrCopilot.Tests;

public class InboxAutoReviewTests
{
    private const string Footer = "\n\n---\n🤖 reviewer-copilot";

    [Theory]
    [InlineData(Repository, "azure-sdk-automation", AutoTitle, true)]
    [InlineData(Repository, "azure-sdk-automation[bot]", AutoTitle, true)]
    [InlineData(Repository, "someone", AutoTitle, false)]
    [InlineData("Azure/azure-sdk-for-java", "azure-sdk-automation", AutoTitle, false)]
    [InlineData(Repository, "azure-sdk-automation", "[DO NOT REVIEW OR MERGE] " + AutoTitle, false)]
    [InlineData(Repository, "azure-sdk-automation", "Failed-" + AutoTitle, false)]
    public void RulesMatchOnlyTheBotsAnchoredTitlesInAllowedRepositories(string repository, string author, string title, bool expected) =>
        Assert.Equal(expected, Options().Rules[0].Matches(repository, author, title));

    [Fact]
    public void OptionsRequireAnAnchoredTitleARuleAndAKnownEffort()
    {
        Assert.Throws<ArgumentException>(() => (Options().Rules[0] with { TitlePattern = @"\[AutoPR " }).Validate());
        Assert.Throws<ArgumentException>(() => new InboxOptions { AutoReview = new() { Enabled = true } }.Validate());
        Assert.Throws<ArgumentException>(() => (Options() with { ReasoningEffort = "extreme" }).Validate());
    }

    [Fact]
    public void TopLevelRulesNeedAKnownActionAndNamesUniqueAcrossBothLists()
    {
        var rule = Options().Rules[0];
        new InboxOptions { Rules = [rule with { Action = InboxRule.AutoReviewAction }], AutoReview = Options() with { Rules = [] } }.Validate();
        Assert.Throws<ArgumentException>(() => new InboxOptions { Rules = [rule] }.Validate());
        Assert.Throws<ArgumentException>(() => new InboxOptions { Rules = [rule with { Action = "explode" }] }.Validate());
        Assert.Throws<ArgumentException>(() =>
            new InboxOptions { Rules = [rule with { Action = InboxRule.AutoReviewAction }], AutoReview = Options() }.Validate());
    }

    [Fact]
    public async Task TopLevelAutoReviewRulesApplyLikeLegacyOnes()
    {
        await using var f = new InboxAutoReviewFixture();
        f.SetRawOptions(new
        {
            rules = new[] { Options().Rules[0] with { Action = InboxRule.AutoReviewAction } },
            autoReview = Options() with { Rules = [] }
        });
        var item = f.Track(AutoPr(42, signals: Request(42)));

        await f.PollAsync();

        Assert.Equal(f.AutoJob(item.Id).Id, Assert.Single(f.Workers.Starts).Id);
        Assert.Equal("autopr", f.Store.GetItem(item.Id).Auto!.Rule);
    }

    [Fact]
    public async Task MatchingPullRequestIsReviewedHeadlessInsteadOfTriaged()
    {
        await using var f = new InboxAutoReviewFixture();
        var item = f.Track(AutoPr(42, signals: Request(42)));
        Assert.Empty((await f.Coordinator.WaitForWorkAsync(null, CancellationToken.None, waitForChange: false)).Triage);

        await f.PollAsync();

        var job = f.AutoJob(item.Id);
        Assert.Equal(job.Id, Assert.Single(f.Workers.Starts).Id);
        Assert.True(job.Auto!.Initial);
        Assert.Equal(1000, job.Auto.ProcessId);
        Assert.Contains("# AUTO REVIEW", File.ReadAllText(job.HandoffPath));
        var tracked = f.Store.GetItem(item.Id);
        Assert.Equal(InboxItemState.Launching, tracked.State);
        Assert.Contains(tracked.Signals, s => s.Kind == InboxSignalKind.AutoReview && s.Generation == job.SignalGeneration);
        var work = await f.Coordinator.WaitForWorkAsync(null, CancellationToken.None, waitForChange: false);
        Assert.Empty(work.Triage);
        Assert.True(Assert.Single(work.Engagements).Auto);
    }

    [Fact]
    public async Task UnconfiguredAzureReviewWorkflowsDoNotDelayAnotherUsersReview()
    {
        await using var f = new InboxAutoReviewFixture();
        f.SetOptions(new InboxAutoReviewOptions { Enabled = true, Rules = Options().Rules });
        f.AutoGitHub.Runs = [new("Management Naming Review", "in_progress", null, "https://github.com/runs/1")];
        f.Track(AutoPr(42, signals: Request(42)));

        await f.PollAsync();

        Assert.Single(f.Workers.Starts);
    }

    [Fact]
    public async Task HumanTextWaitsForTheManagerAndTheAnswerReachesTheWorker()
    {
        await using var f = new InboxAutoReviewFixture();
        var item = f.Track(AutoPr(42, signals: Mention(42, "alice", "@reviewer should this ship as GA?")));
        await f.PollAsync();
        var clarifying = f.Store.GetItem(item.Id);
        Assert.Equal(InboxItemState.AutoClarify, clarifying.State);
        Assert.Empty(f.Workers.Starts);
        var packet = Assert.Single((await f.Coordinator.WaitForWorkAsync(null, CancellationToken.None, waitForChange: false)).Triage);
        Assert.Contains("gh_inbox_auto_release", packet.AutoReview);

        f.Coordinator.ReleaseAutoClarify(item.Id, clarifying.Version, "The user confirmed GA is intended.");
        await f.PollAsync();

        var job = f.AutoJob(item.Id);
        Assert.Equal("The user confirmed GA is intended.", job.UserInstructions);
        Assert.Contains("The user confirmed GA is intended.", File.ReadAllText(job.HandoffPath));
    }

    [Fact]
    public async Task ManagerCanHandAClarificationToTheUserWithoutItBeingReclaimed()
    {
        await using var f = new InboxAutoReviewFixture();
        var item = f.Track(AutoPr(42, signals: Mention(42, "alice", "@reviewer please approve when ready.")));
        await f.PollAsync();
        var clarifying = f.Store.GetItem(item.Id);
        var recorded = f.Coordinator.TriageBatch(InboxJson.Serialize(new[]
        {
            new
            {
                itemId = item.Id,
                expectedVersion = clarifying.Version,
                decision = new InboxTriageDecision
                {
                    Recommendation = InboxRecommendation.ShouldAddress,
                    Summary = "Alice asks for an approval, not a review.",
                    Reasons = ["The mention asks for approval."],
                    EvidenceUrls = [item.Evidence.Url],
                    Confidence = 0.9
                }
            }
        }));
        Assert.True(Assert.Single(recorded).Success);

        await f.PollAsync();
        await f.PollAsync();

        Assert.Equal(InboxItemState.ShouldAddress, f.Store.GetItem(item.Id).State);
        Assert.Empty(f.Workers.Starts);
    }

    [Fact]
    public async Task RunningCopilotReviewDelaysDispatchAndParksAfterTheWait()
    {
        await using var f = new InboxAutoReviewFixture();
        var basePull = f.AutoGitHub.Pull;
        f.AutoGitHub.Pull = n => basePull(n) with { PendingReviewers = [new("copilot-pull-request-reviewer", "Bot")] };
        var item = f.Track(AutoPr(42, signals: Request(42)));
        await f.PollAsync();
        Assert.Equal(InboxItemState.AutoPending, f.Store.GetItem(item.Id).State);

        f.AutoGitHub.Pull = basePull;
        f.AutoGitHub.Runs = [new("Copilot code review", "in_progress", null, "https://github.com/runs/1")];
        f.Clock.Advance(TimeSpan.FromMinutes(10));
        await f.PollAsync();
        Assert.Equal(InboxItemState.AutoPending, f.Store.GetItem(item.Id).State);

        f.Clock.Advance(TimeSpan.FromMinutes(20));
        await f.PollAsync();

        var parked = f.Store.GetItem(item.Id);
        Assert.Equal(InboxItemState.ShouldAddress, parked.State);
        Assert.Contains("Copilot code review", parked.Decision!.Summary);
        Assert.Empty(f.Workers.Starts);
    }

    [Fact]
    public async Task CatchUpSkipsPullRequestsAPersonReviewedBeforeAutoReviewWasEnabled()
    {
        await using var f = new InboxAutoReviewFixture();
        await f.PollAsync();
        var enabledAt = f.Clock.GetUtcNow();
        var basePull = f.AutoGitHub.Pull;
        f.AutoGitHub.Pull = n => basePull(n) with { CreatedAt = enabledAt.AddDays(-3), Reviewers = [new("alice", "User")] };
        var item = f.Track(AutoPr(42, signals: Request(42)));

        await f.PollAsync();

        var skipped = f.Store.GetItem(item.Id);
        Assert.Contains("@alice", skipped.Auto!.Skipped);
        Assert.DoesNotContain(skipped.PendingSignals, s => s.Kind == InboxSignalKind.AutoReview);
        Assert.Empty(f.Workers.Starts);
        Assert.Equal(item.Id, Assert.Single((await f.Coordinator.WaitForWorkAsync(null, CancellationToken.None, waitForChange: false)).Triage).Id);
    }

    [Fact]
    public async Task CopiedTitleFromAPersonIsNeverAutoReviewed()
    {
        await using var f = new InboxAutoReviewFixture();
        var basePull = f.AutoGitHub.Pull;
        f.AutoGitHub.Pull = n => basePull(n) with { Author = new("azure-sdk-automation", "User") };
        var item = f.Track(AutoPr(42, signals: Request(42)));

        await f.PollAsync();
        await f.PollAsync();

        Assert.NotNull(f.Store.GetItem(item.Id).Auto!.Skipped);
        Assert.Empty(f.Workers.Starts);
    }

    [Fact]
    public async Task DiscoveryTracksAutoPullRequestsThatNeverNotifiedTheUser()
    {
        await using var f = new InboxAutoReviewFixture();
        var now = f.Clock.GetUtcNow();
        f.AutoGitHub.Hits =
        [
            new(77, AutoTitle, "azure-sdk-automation[bot]", false, now.AddDays(1), $"https://github.com/{Repository}/pull/77"),
            new(78, AutoTitle, "azure-sdk-automation[bot]", false, now.AddDays(-10), $"https://github.com/{Repository}/pull/78"),
            new(79, "Fix a typo", "azure-sdk-automation[bot]", false, now.AddDays(1), $"https://github.com/{Repository}/pull/79")
        ];
        var basePull = f.AutoGitHub.Pull;
        f.AutoGitHub.Pull = n => n == 78 ? basePull(n) with { CreatedAt = now.AddDays(-10), Reviewers = [new("alice", "User")] } : basePull(n);
        f.GitHub.PullRequestEvidence = (_, n) => AutoPr(n);

        await f.PollAsync();

        var tracked = Assert.Single(f.Store.ListItems());
        Assert.Equal(77, tracked.Evidence.Number);
        Assert.Equal(tracked.Id, Assert.Single(f.Workers.Starts).ItemId);
        Assert.True(f.Store.AutoReviewSkips().ContainsKey("azure/azure-sdk-for-net#78"));
    }

    [Fact]
    public async Task NoFindingsWithEveryThreadResolvedIsReadyForApproval()
    {
        await using var f = new InboxAutoReviewFixture();
        f.AutoGitHub.Conversation = () => InboxAutoReviewData.Conversation.Create(
            [InboxAutoReviewGitHubFake.CopilotComment("c1", "Consider a null check here.") with { IsResolved = true }], []);
        var (item, job, snapshot) = await f.StartReviewAsync();

        var result = await f.CallAsync(job, InboxAutoOperation.Submit, Review(snapshot));

        Assert.Equal("no_findings", result.GetProperty("action").GetString());
        Assert.Empty(f.AutoGitHub.Posts);
        var ready = f.Store.GetItem(item.Id);
        Assert.Equal(InboxItemState.ShouldAddress, ready.State);
        Assert.StartsWith("Auto GA review: no new findings; ready for your approval.", ready.Decision!.Summary);
        Assert.Equal(job.SignalGeneration, ready.AcknowledgedGeneration);
        Assert.True(ready.Auto!.InitialDone);
        Assert.Equal(InboxWorkerStatus.Completed, f.Store.GetEngagement(job.Id).Status);
        Assert.Contains((await f.Coordinator.WaitForWorkAsync(null, CancellationToken.None, waitForChange: false)).NewAttention,
            attention => attention.Id == item.Id);
    }

    [Fact]
    public async Task NoFindingsWithUnresolvedThreadsWaitsOnTheAuthor()
    {
        await using var f = new InboxAutoReviewFixture();
        var (item, job, snapshot) = await f.StartReviewAsync();

        var result = await f.CallAsync(job, InboxAutoOperation.Submit, Review(snapshot));

        Assert.Empty(f.AutoGitHub.Posts);
        Assert.NotEqual("no_findings", result.GetProperty("action").GetString());
        var waiting = f.Store.GetItem(item.Id);
        Assert.Equal(InboxItemState.WaitingExternal, waiting.State);
        Assert.Contains("1 unresolved review thread", waiting.Note);
        Assert.Equal(job.SignalGeneration, waiting.AcknowledgedGeneration);
        Assert.True(waiting.Auto!.InitialDone);
        Assert.Equal(InboxWorkerStatus.WaitingExternal, f.Store.GetEngagement(job.Id).Status);
        Assert.DoesNotContain((await f.Coordinator.WaitForWorkAsync(null, CancellationToken.None, waitForChange: false)).NewAttention,
            attention => attention.Id == item.Id);
    }

    [Fact]
    public async Task FindingsArePostedAsOneCommentReviewWithMarkerAndFooters()
    {
        await using var f = new InboxAutoReviewFixture();
        var (item, job, snapshot) = await f.StartReviewAsync();

        var result = await f.CallAsync(job, InboxAutoOperation.Submit, Review(snapshot,
            [Comment(3, "🟡 This public type needs XML docs.")], ["ℹ️ The changelog has no entry for this release."]));

        Assert.Equal("posted", result.GetProperty("action").GetString());
        var post = Assert.Single(f.AutoGitHub.Posts);
        Assert.Equal(InboxAutoReviewGitHubFake.Head, post.CommitId);
        Assert.StartsWith(InboxAutoReviewState.Marker(job.Id), post.Body);
        Assert.Contains("ℹ️ The changelog has no entry for this release.", post.Body);
        Assert.EndsWith(Footer, post.Body);
        var comment = Assert.Single(post.Comments);
        Assert.Equal(("src/A.cs", 3), (comment.Path, comment.Line));
        Assert.Equal("🟡 This public type needs XML docs." + Footer, comment.Body);
        var done = f.Store.GetEngagement(job.Id);
        Assert.Equal(InboxWorkerStatus.WaitingExternal, done.Status);
        Assert.Equal(101, done.Auto!.ReviewId);
        Assert.DoesNotContain("Check it on GitHub", done.Summary);
        Assert.Equal(InboxItemState.WaitingExternal, f.Store.GetItem(item.Id).State);
    }

    [Fact]
    public async Task SubmissionsWithoutSeverityOrOutsideTheDiffAreRejectedForTheWorkerToFix()
    {
        await using var f = new InboxAutoReviewFixture();
        var (_, job, snapshot) = await f.StartReviewAsync();

        var unmarked = await f.CallAsync(job, InboxAutoOperation.Submit, Review(snapshot, [Comment(3, "Rename this.")]));
        var outside = await f.CallAsync(job, InboxAutoOperation.Submit, Review(snapshot, [Comment(40, "🟡 Rename this.")]));

        Assert.Equal("rejected", unmarked.GetProperty("action").GetString());
        Assert.Contains("must start with", unmarked.GetProperty("errors")[0].GetString());
        Assert.Contains("not in the diff", outside.GetProperty("errors")[0].GetString());
        Assert.Empty(f.AutoGitHub.Posts);
        Assert.True(f.Store.GetEngagement(job.Id).IsUnfinished);
    }

    [Fact]
    public async Task ChangesDuringTheReviewAskForRechecksAndThenFailClosedWithDrafts()
    {
        await using var f = new InboxAutoReviewFixture();
        var (item, job, snapshot) = await f.StartReviewAsync();
        var basePull = f.AutoGitHub.Pull;
        var newHead = new string('c', 40);
        f.AutoGitHub.Pull = n => basePull(n) with { HeadSha = newHead };

        var moved = await f.CallAsync(job, InboxAutoOperation.Submit, Review(snapshot, [Comment(3, "🟡 Rename this.")]));
        Assert.Equal("recheck", moved.GetProperty("action").GetString());
        Assert.Equal(newHead, moved.GetProperty("headSha").GetString());

        var replies = 0;
        f.AutoGitHub.Conversation = () => InboxAutoReviewData.Conversation.Create(
        [
            InboxAutoReviewGitHubFake.CopilotComment("c1", "Consider a null check here."),
            InboxAutoReviewGitHubFake.CopilotComment($"reply-{++replies}", "Another reply.")
        ], []);
        var changed = await f.CallAsync(job, InboxAutoOperation.Submit,
            Review(moved.GetProperty("snapshotId").GetString()!, [Comment(3, "🟡 Rename this.")], headSha: newHead));
        Assert.Equal("recheck", changed.GetProperty("action").GetString());
        Assert.NotEmpty(changed.GetProperty("delta").EnumerateArray());

        var last = await f.CallAsync(job, InboxAutoOperation.Submit,
            Review(changed.GetProperty("snapshotId").GetString()!, [Comment(3, "🟡 Rename this.")], headSha: newHead));

        Assert.Equal("failed", last.GetProperty("action").GetString());
        Assert.Empty(f.AutoGitHub.Posts);
        var parked = f.Store.GetItem(item.Id);
        Assert.Equal(InboxItemState.ShouldAddress, parked.State);
        Assert.Contains("Drafts:", parked.Decision!.Summary);
    }

    [Fact]
    public async Task TurningPostingOffDraftsFindingsWithoutPosting()
    {
        await using var f = new InboxAutoReviewFixture();
        var (item, job, snapshot) = await f.StartReviewAsync();
        f.SetOptions(Options() with { Post = false });

        var result = await f.CallAsync(job, InboxAutoOperation.Submit, Review(snapshot, [Comment(3, "🔴 This throws on null input.")]));

        Assert.Equal("drafted", result.GetProperty("action").GetString());
        Assert.Empty(f.AutoGitHub.Posts);
        var drafted = f.Store.GetItem(item.Id);
        Assert.Equal(InboxItemState.ShouldAddress, drafted.State);
        var summary = drafted.Decision!.Summary;
        Assert.Contains("This throws on null input.", File.ReadAllText(summary[(summary.IndexOf("Drafts: ", StringComparison.Ordinal) + 8)..]));
    }

    [Fact]
    public async Task DisablingAutoReviewStopsInFlightReviewsAndReturnsPendingItems()
    {
        await using var f = new InboxAutoReviewFixture();
        var (item, job, snapshot) = await f.StartReviewAsync(42);
        var waiting = f.Track(AutoPr(43, signals: Request(43)));
        await f.PollAsync();
        Assert.Equal(InboxItemState.AutoPending, f.Store.GetItem(waiting.Id).State);
        f.SetOptions(Options() with { Enabled = false });

        var result = await f.CallAsync(job, InboxAutoOperation.Submit, Review(snapshot, [Comment(3, "🟡 Rename this.")]));
        await f.PollAsync();

        Assert.Equal("cancelled", result.GetProperty("action").GetString());
        Assert.Empty(f.AutoGitHub.Posts);
        Assert.Equal(InboxWorkerStatus.Cancelled, f.Store.GetEngagement(job.Id).Status);
        Assert.Equal(InboxItemState.NeedsTriage, f.Store.GetItem(item.Id).State);
        Assert.Equal(InboxItemState.NeedsTriage, f.Store.GetItem(waiting.Id).State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedPostIsSettledFromGitHubWithoutPostingAgain(bool onGitHub)
    {
        await using var f = new InboxAutoReviewFixture();
        var (item, job, _) = await f.StartReviewAsync();
        f.Store.UpdateAutoEngagement(job.Id, auto => auto with { PostState = InboxAutoPostState.Posting, DraftPath = "drafts.json" });
        if (onGitHub)
        {
            f.AutoGitHub.Existing = new(101, $"https://github.com/{Repository}/pull/42#pullrequestreview-101",
                InboxAutoReviewState.Marker(job.Id), "COMMENTED", InboxAutoReviewGitHubFake.Head, "reviewer");
        }
        f.Workers.Running.Clear();

        await f.PollAsync();

        Assert.Equal(1, f.AutoGitHub.Finds);
        Assert.Empty(f.AutoGitHub.Posts);
        Assert.Equal(onGitHub ? InboxWorkerStatus.WaitingExternal : InboxWorkerStatus.Failed, f.Store.GetEngagement(job.Id).Status);
        Assert.Equal(onGitHub ? InboxItemState.WaitingExternal : InboxItemState.ShouldAddress, f.Store.GetItem(item.Id).State);
    }

    [Fact]
    public async Task WorkerThatExitsWithoutSubmittingIsRetriedOnceThenHandedToTheUser()
    {
        await using var f = new InboxAutoReviewFixture();
        var item = f.Track(AutoPr(42, signals: Request(42)));
        await f.PollAsync();
        f.Workers.Running.Clear();
        await f.PollAsync();
        Assert.Equal(2, f.Workers.Starts.Count);
        Assert.Equal(InboxWorkerStatus.Failed, f.Store.GetEngagement(f.Workers.Starts[0].Id).Status);

        f.Workers.Running.Clear();
        await f.PollAsync();

        Assert.Equal(2, f.Workers.Starts.Count);
        var parked = f.Store.GetItem(item.Id);
        Assert.Equal(InboxItemState.ShouldAddress, parked.State);
        Assert.Contains("after 2 attempts", parked.Decision!.Summary);
    }

    [Fact]
    public async Task WorkerPastTheWallClockLimitIsStopped()
    {
        await using var f = new InboxAutoReviewFixture();
        var (_, job, _) = await f.StartReviewAsync();

        f.Clock.Advance(TimeSpan.FromMinutes(60));
        await f.PollAsync();

        Assert.Contains(job.Auto!.ProcessId!.Value, f.Workers.Stopped);
        var failed = f.Store.GetEngagement(job.Id);
        Assert.Equal(InboxWorkerStatus.Failed, failed.Status);
        Assert.Contains("60 minutes", failed.Summary);
    }

    [Fact]
    public async Task AutoWorkersCannotReportTheirOwnOutcome()
    {
        await using var f = new InboxAutoReviewFixture();
        var (_, job, _) = await f.StartReviewAsync();
        InboxWorkerReport Report(long sequence, InboxWorkerStatus status) => new()
        {
            EngagementId = job.Id,
            WorkerSessionId = job.WorkerSessionId,
            SignalGeneration = job.SignalGeneration,
            Sequence = sequence,
            Status = status,
            Summary = "Reviewed the pull request."
        };

        Assert.Equal(InboxWorkerStatus.Active, f.Coordinator.Report(Report(1, InboxWorkerStatus.Active)).Status);
        Assert.Throws<InvalidOperationException>(() => f.Coordinator.Report(Report(2, InboxWorkerStatus.Completed)));
        Assert.Equal(InboxWorkerStatus.Active, f.Store.GetEngagement(job.Id).Status);
    }

    [Fact]
    public void HeadlessWorkerRunsOpusAtMaxEffortHiddenWithTheGuardPlugin()
    {
        using var workspace = new InboxTestWorkspace();
        var engagement = InboxHandoffTests.Reserve(workspace, sessionsName: "sessions") with
        {
            Mode = InboxEngagementMode.Auto,
            Auto = new InboxAutoReviewState { Rule = "autopr", Post = true, Initial = true, HeadSha = InboxAutoReviewGitHubFake.Head, Attempt = 1 }
        };
        var plugin = Path.Combine(workspace.DirectoryPath, "guard");

        var start = HeadlessInboxWorkerLauncher.CreateStartInfo(engagement, Options() with { MaxAiCredits = 500 }, ["cop"], plugin, _ => true);

        var arguments = start.ArgumentList.ToList();
        Assert.True(start.CreateNoWindow);
        Assert.True(start.RedirectStandardInput && start.RedirectStandardOutput && start.RedirectStandardError);
        Assert.Equal("1", start.Environment["PR_COPILOT_INBOX_AUTO"]);
        Assert.True(arguments.IndexOf("--model") > arguments.IndexOf("cop"));
        Assert.Equal("claude-opus-5.5", arguments[arguments.IndexOf("--model") + 1]);
        Assert.Equal("max", arguments[arguments.IndexOf("--reasoning-effort") + 1]);
        Assert.Equal(plugin, arguments[arguments.IndexOf("--plugin-dir") + 1]);
        Assert.Equal("500", arguments[arguments.IndexOf("--max-ai-credits") + 1]);
        Assert.Equal(engagement.WorkerSessionId, arguments[arguments.IndexOf("--session-id") + 1]);
        Assert.Contains("--no-ask-user", arguments);
        Assert.Contains(engagement.EnvelopePath, arguments[arguments.IndexOf("-p") + 1]);
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal("cmd.exe", start.FileName);
            Assert.Equal(["/d", "/c", "cop"], arguments.Take(3));
            Assert.Throws<ArgumentException>(() => HeadlessInboxWorkerLauncher.CreateStartInfo(
                InboxHandoffTests.Reserve(workspace) with { Mode = engagement.Mode, Auto = engagement.Auto }, Options(), ["cop"], plugin, _ => true));
        }
    }

    [Fact]
    public void HeadlessWorkerUsesCliDefaultsWhenModelAndEffortAreNotConfigured()
    {
        using var workspace = new InboxTestWorkspace();
        var engagement = InboxHandoffTests.Reserve(workspace, sessionsName: "sessions") with
        {
            Mode = InboxEngagementMode.Auto,
            Auto = new InboxAutoReviewState { Rule = "autopr", Post = true, Initial = true, HeadSha = InboxAutoReviewGitHubFake.Head, Attempt = 1 }
        };
        var options = new InboxAutoReviewOptions();
        options.Validate();

        var start = HeadlessInboxWorkerLauncher.CreateStartInfo(engagement, options, ["copilot"], null, _ => false);

        Assert.DoesNotContain("--model", start.ArgumentList);
        Assert.DoesNotContain("--reasoning-effort", start.ArgumentList);
    }

    [Fact]
    public void DiffAnchorsAreNewFileLinesInsideOneHunk()
    {
        const string patch = "@@ -10,3 +20,4 @@ class A\n context\n-removed\n+added\n+added2\n context2\n@@ -40 +50,1 @@\n+tail";
        var hunks = InboxAutoReviewAnchors.RightLines(patch);
        Assert.Equal([20, 21, 22, 23], hunks[0].Order());
        Assert.Equal([50], hunks[1]);

        var errors = InboxAutoReviewAnchors.Validate(
        [
            new() { Path = "a.cs", Line = 22, Body = "🟡 In the diff." },
            new() { Path = "a.cs", Line = 50, StartLine = 21, Body = "🟡 Spans two hunks." },
            new() { Path = "b.cs", Line = 1, Body = "🟡 Unchanged file." }
        ], [new("a.cs", "modified", patch)]);

        Assert.Equal(2, errors.Count);
        Assert.Contains("same diff hunk", errors[0]);
        Assert.Contains("not changed", errors[1]);
    }

    [Theory]
    [InlineData("powershell", "gh pr comment 42 --body hi", true)]
    [InlineData("powershell", "gh api repos/a/b/pulls/42/reviews -X POST --input review.json", true)]
    [InlineData("powershell", "gh api graphql -f query='mutation { resolveReviewThread(input: {}) { clientMutationId } }'", true)]
    [InlineData("powershell", "git push origin HEAD", true)]
    [InlineData("powershell", "gh pr view 42 --json files", false)]
    [InlineData("powershell", "gh api graphql -f query='query { viewer { login } }'", false)]
    [InlineData("powershell", "gh api repos/a/b/pulls/42/files --paginate", false)]
    [InlineData("pr-copilot-gh_inbox_submit_auto_review", null, false)]
    [InlineData("pr-copilot-gh_inbox_engage", null, true)]
    [InlineData("github-mcp-server-get_file_contents", null, false)]
    [InlineData("github-mcp-server-create_pull_request_review", null, true)]
    [InlineData("powershell", "gh --repo a/b pr review 42 --comment -b hi", true)]
    [InlineData("powershell", "gh api repos/a/b/pulls/42/reviews --method=POST --input=review.json", true)]
    public void GuardHookBlocksGitHubWritesOnly(string tool, string? command, bool denied)
    {
        var shell = new[] { "pwsh", "pwsh.exe", "powershell.exe" }.FirstOrDefault(name =>
            (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
                .Any(directory => File.Exists(Path.Combine(directory, name))));
        if (shell == null)
            return;
        using var workspace = new InboxTestWorkspace();
        var script = Path.Combine(workspace.DirectoryPath, "guard.ps1");
        File.WriteAllText(script, InboxAutoGuardPlugin.Script);
        var start = new ProcessStartInfo(shell)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-File", script })
            start.ArgumentList.Add(argument);
        start.Environment["PR_COPILOT_INBOX_AUTO"] = "1";
        using var process = Process.Start(start)!;
        process.StandardInput.Write(JsonSerializer.Serialize(new { toolName = tool, toolArgs = command == null ? new object() : new { command } }));
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();

        Assert.Equal(denied, output.Contains("\"deny\"", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("posting-off")]
    [InlineData("draft")]
    [InlineData("author")]
    public async Task NothingIsPostedWhenEligibilityChangesDuringTheSubmission(string change)
    {
        await using var f = new InboxAutoReviewFixture();
        var (_, job, snapshot) = await f.StartReviewAsync();
        var conversation = f.AutoGitHub.Conversation;
        var basePull = f.AutoGitHub.Pull;
        // The change lands while the manager is still reading GitHub for this submission.
        f.AutoGitHub.Conversation = () =>
        {
            if (change == "disabled")
                f.SetOptions(Options() with { Enabled = false });
            if (change == "posting-off")
                f.SetOptions(Options() with { Post = false });
            if (change == "draft")
                f.AutoGitHub.Pull = n => basePull(n) with { IsDraft = true };
            if (change == "author")
                f.AutoGitHub.Pull = n => basePull(n) with { Author = new("azure-sdk-automation", "User") };
            return conversation();
        };

        var result = await f.CallAsync(job, InboxAutoOperation.Submit, Review(snapshot, [Comment(3, "🟡 Rename this.")]));

        Assert.Empty(f.AutoGitHub.Posts);
        Assert.NotEqual("posted", result.GetProperty("action").GetString());
    }

    [Fact]
    public async Task CoordinatorThatNeverStartedLeavesTheOwnersWorkersAlone()
    {
        await using var f = new InboxAutoReviewFixture();
        var (_, job, _) = await f.StartReviewAsync();
        // A session that loses the race for the manager lease disposes its coordinator without starting it.
        var loser = new InboxCoordinator(new InboxStore(f.Profile, f.GitHub.Account), f.GitHub, f.Launcher,
            f.Session, new InboxOptions(), f.Clock, f.AutoGitHub, f.Workers,
            new InboxAutoReviewSettings(new InboxAutoReviewOptions(), f.OptionsPath));

        await loser.DisposeAsync();

        Assert.Empty(f.Workers.Stopped);
        Assert.True(f.Store.GetEngagement(job.Id).IsUnfinished);
    }

    [Fact]
    public async Task StoppingTheManagerClosesTheAutoReviewPipeBeforeReleasingOwnership()
    {
        using var workspace = new InboxTestWorkspace();
        var client = new InboxCoordinatorGitHubFake();
        var profile = Path.Combine(workspace.DirectoryPath, "profile");
        var coordinator = new InboxCoordinator(new InboxStore(profile, client.Account), client, new InboxCoordinatorLauncherFake(),
            Path.Combine(workspace.DirectoryPath, "sessions", Guid.NewGuid().ToString()));
        await using var host = new InboxHost(coordinator);
        host.Start();
        await ConnectAutoPipeAsync(profile, 5000);

        Assert.True((await new InboxRpcClient(profile).SendAsync(
            new InboxRpcRequest { Operation = InboxRpcOperation.Stop }, CancellationToken.None)).Success);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!host.IsClosed)
            await Task.Delay(10, timeout.Token);

        await Assert.ThrowsAsync<TimeoutException>(() => ConnectAutoPipeAsync(profile, 500));
    }

    [Fact]
    public async Task WorkerReportsCannotEndAReviewThatIsBeingPosted()
    {
        await using var f = new InboxAutoReviewFixture();
        var (_, job, _) = await f.StartReviewAsync();
        f.Store.UpdateAutoEngagement(job.Id, auto => auto with { PostState = InboxAutoPostState.Posting, DraftPath = "drafts.json" });

        Assert.Throws<InvalidOperationException>(() => f.Coordinator.Report(new InboxWorkerReport
        {
            EngagementId = job.Id,
            WorkerSessionId = job.WorkerSessionId,
            SignalGeneration = job.SignalGeneration,
            Sequence = 1,
            Status = InboxWorkerStatus.Failed,
            Summary = "The submit call timed out."
        }));
        Assert.Throws<InvalidOperationException>(() => f.Coordinator.CancelEngagement(job.Id, true, "Stop this review."));

        Assert.True(f.Store.GetEngagement(job.Id).IsUnfinished);
    }

    [Fact]
    public async Task HumanReplyBeforeAReReviewGoesToTheManagerFirst()
    {
        await using var f = new InboxAutoReviewFixture();
        var (item, job, snapshot) = await f.StartReviewAsync();
        await f.CallAsync(job, InboxAutoOperation.Submit, Review(snapshot, [Comment(3, "🟡 Rename this.")]));
        var reviewedAt = f.Clock.GetUtcNow();
        f.AutoGitHub.Conversation = () => InboxAutoReviewData.Conversation.Create(
        [
            InboxAutoReviewGitHubFake.CopilotComment("c1", "Consider a null check here.") with
            {
                Id = "mine", Kind = "review", Author = "reviewer", AuthorType = "User", CreatedAt = reviewedAt, UpdatedAt = reviewedAt
            },
            InboxAutoReviewGitHubFake.CopilotComment("reply", "Why is this a problem? The default looks fine to me.") with
            {
                Author = "alice", AuthorType = "User", CreatedAt = reviewedAt.AddHours(1), UpdatedAt = reviewedAt.AddHours(1)
            }
        ], []);
        var rerequest = Request(42, "bob") with { Id = "rerequest-42", Kind = InboxSignalKind.ReReviewRequest };
        f.Store.UpsertEvidence(AutoPr(42, signals: [Request(42), rerequest]), f.Clock.GetUtcNow());

        await f.PollAsync();

        Assert.Equal(InboxItemState.AutoClarify, f.Store.GetItem(item.Id).State);
        Assert.Single(f.Workers.Starts);
        var packet = Assert.Single((await f.Coordinator.WaitForWorkAsync(null, CancellationToken.None, waitForChange: false)).Triage);
        Assert.Contains("alice", packet.AutoReview);
    }

    [Fact]
    public async Task PostedReviewNotYetRecordedAsCompleteIsSettledNotRetried()
    {
        await using var f = new InboxAutoReviewFixture();
        var (item, job, _) = await f.StartReviewAsync();
        f.Store.UpdateAutoEngagement(job.Id, auto => auto with
        {
            PostState = InboxAutoPostState.Posted,
            ReviewId = 101,
            ReviewUrl = $"https://github.com/{Repository}/pull/42#pullrequestreview-101"
        });
        f.Workers.Running.Clear();

        await f.PollAsync();

        Assert.Equal(InboxWorkerStatus.WaitingExternal, f.Store.GetEngagement(job.Id).Status);
        Assert.Equal(InboxItemState.WaitingExternal, f.Store.GetItem(item.Id).State);
        Assert.Single(f.Workers.Starts);
    }

    [Fact]
    public async Task ExhaustedRetriesReachTheUserEvenWhenTheDailyCapIsUsed()
    {
        await using var f = new InboxAutoReviewFixture();
        f.SetOptions(Options() with { MaxPerDay = 1, MaxAttemptsPerSignal = 1 });
        var item = f.Track(AutoPr(42, signals: Request(42)));
        await f.PollAsync();
        f.Workers.Running.Clear();

        await f.PollAsync();

        Assert.Equal(InboxItemState.ShouldAddress, f.Store.GetItem(item.Id).State);
    }

    [Fact]
    public async Task RenamedPullRequestReturnsToTriage()
    {
        await using var f = new InboxAutoReviewFixture();
        var basePull = f.AutoGitHub.Pull;
        f.AutoGitHub.Pull = n => basePull(n) with { Title = "Fix the generator template" };
        f.GitHub.Refresh = previous => previous with { Title = "Fix the generator template" };
        var item = f.Track(AutoPr(42, signals: Request(42)));

        await f.PollAsync();

        Assert.Empty(f.Workers.Starts);
        Assert.Contains((await f.Coordinator.WaitForWorkAsync(null, CancellationToken.None, waitForChange: false)).Triage,
            packet => packet.Id == item.Id);
    }

    [Fact]
    public async Task RecheckDeltaCarriesEveryNewEntry()
    {
        await using var f = new InboxAutoReviewFixture();
        var (_, job, snapshot) = await f.StartReviewAsync();
        f.AutoGitHub.Conversation = () => InboxAutoReviewData.Conversation.Create(
        [
            InboxAutoReviewGitHubFake.CopilotComment("c1", "Consider a null check here."),
            .. Enumerable.Range(1, 60).Select(i => InboxAutoReviewGitHubFake.CopilotComment($"new-{i}", $"Finding {i}."))
        ], []);

        var result = await f.CallAsync(job, InboxAutoOperation.Submit, Review(snapshot, [Comment(3, "🟡 Rename this.")]));

        Assert.Equal("recheck", result.GetProperty("action").GetString());
        Assert.Equal(60, result.GetProperty("delta").GetArrayLength());
    }

    [Fact]
    public async Task CatchUpTreatsUnreadReviewHistoryAsReviewed()
    {
        await using var f = new InboxAutoReviewFixture();
        await f.PollAsync();
        var enabledAt = f.Clock.GetUtcNow();
        var basePull = f.AutoGitHub.Pull;
        f.AutoGitHub.Pull = n => basePull(n) with { CreatedAt = enabledAt.AddDays(-3), ReviewsTruncated = true };
        var item = f.Track(AutoPr(42, signals: Request(42)));

        await f.PollAsync();

        Assert.NotNull(f.Store.GetItem(item.Id).Auto!.Skipped);
        Assert.Empty(f.Workers.Starts);
    }

    [Fact]
    public void BatchWorkerCommandPathWithSpacesIsRejectedClearly()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var workspace = new InboxTestWorkspace();
        var engagement = InboxHandoffTests.Reserve(workspace, sessionsName: "sessions") with
        {
            Mode = InboxEngagementMode.Auto,
            Auto = new InboxAutoReviewState { Rule = "autopr", Post = true, Initial = true, HeadSha = InboxAutoReviewGitHubFake.Head, Attempt = 1 }
        };

        var error = Assert.Throws<ArgumentException>(() => HeadlessInboxWorkerLauncher.CreateStartInfo(
            engagement, Options(), [@"C:\Program Files\tools\cop.cmd"], null, _ => true));

        Assert.Contains("space", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ManagerHearsOnceWhenAnAutoReviewStartsAndOnceWhenItEndsWithThePullRequestLink()
    {
        await using var f = new InboxAutoReviewFixture();
        var (item, job, snapshot) = await f.StartReviewAsync();

        var first = await f.Coordinator.WaitForWorkAsync(null, CancellationToken.None, waitForChange: false);
        var start = Assert.Single(first.Engagements);
        Assert.True(start.Auto);
        Assert.Equal($"{Repository}#42", start.Pull);
        Assert.Equal(item.Evidence.Url, start.Url);
        Assert.Equal(AutoTitle, start.Title);

        f.Coordinator.Report(new InboxWorkerReport
        {
            EngagementId = job.Id,
            WorkerSessionId = job.WorkerSessionId,
            SignalGeneration = job.SignalGeneration,
            Sequence = 1,
            Status = InboxWorkerStatus.Active,
            Summary = "Loaded the handoff."
        });
        var quiet = await f.Coordinator.WaitForWorkAsync(first.Revision, CancellationToken.None, waitForChange: false);
        Assert.Empty(quiet.Engagements);

        await f.CallAsync(job, InboxAutoOperation.Submit, Review(snapshot, [Comment(3, "🟡 Rename this.")]));
        var done = await f.Coordinator.WaitForWorkAsync(quiet.Revision, CancellationToken.None, waitForChange: false);

        var end = Assert.Single(done.Engagements);
        Assert.Equal(InboxWorkerStatus.WaitingExternal, end.Status);
        Assert.Equal(item.Evidence.Url, end.Url);
    }

    [Fact]
    public async Task StoppingTheManagerPausesReviewsAndTheNextManagerResumesTheSameWorkerSession()
    {
        await using var f = new InboxAutoReviewFixture();
        var (_, job, _) = await f.StartReviewAsync();
        f.Coordinator.Start();
        await f.Coordinator.StopAsync();

        Assert.Contains(job.Auto!.ProcessId!.Value, f.Workers.Stopped);
        var paused = f.Store.GetEngagement(job.Id);
        Assert.True(paused.IsUnfinished);
        Assert.True(paused.Auto!.Interrupted);

        await using var next = f.NewManager();
        await next.PollOnceAsync(CancellationToken.None);

        Assert.Equal(job.Id, Assert.Single(f.Workers.Resumed).Id);
        var resumed = f.Store.GetEngagement(job.Id);
        Assert.False(resumed.Auto!.Interrupted);
        Assert.Equal(1, resumed.Auto.Resumes);
        Assert.Contains(resumed.Auto.ProcessId!.Value, f.Workers.Running);
        Assert.Single(f.Store.ListEngagements());
    }

    [Fact]
    public async Task WorkerThatDiedWhileNoManagerWasRunningIsResumed()
    {
        await using var f = new InboxAutoReviewFixture();
        var (_, job, _) = await f.StartReviewAsync();
        f.Workers.Running.Clear();

        await using var next = f.NewManager();
        await next.PollOnceAsync(CancellationToken.None);

        Assert.Equal(job.Id, Assert.Single(f.Workers.Resumed).Id);
        Assert.True(f.Store.GetEngagement(job.Id).IsUnfinished);
    }

    [Fact]
    public async Task ResumesAreBoundedThenTheAttemptFails()
    {
        await using var f = new InboxAutoReviewFixture();
        var (_, job, _) = await f.StartReviewAsync();
        for (var i = 0; i < 4; i++)
        {
            f.Workers.Running.Clear();
            await using var next = f.NewManager();
            await next.PollOnceAsync(CancellationToken.None);
        }

        Assert.Equal(3, f.Workers.Resumed.Count);
        Assert.Equal(InboxWorkerStatus.Failed, f.Store.GetEngagement(job.Id).Status);
    }

    [Fact]
    public async Task InterruptedReviewIsReleasedWhenAutoReviewWasDisabledMeanwhile()
    {
        await using var f = new InboxAutoReviewFixture();
        var (item, job, _) = await f.StartReviewAsync();
        f.Workers.Running.Clear();
        f.SetOptions(Options() with { Enabled = false });

        await using var next = f.NewManager();
        await next.PollOnceAsync(CancellationToken.None);

        Assert.Empty(f.Workers.Resumed);
        Assert.Equal(InboxWorkerStatus.Cancelled, f.Store.GetEngagement(job.Id).Status);
        Assert.Equal(InboxItemState.NeedsTriage, f.Store.GetItem(item.Id).State);
    }

    [Fact]
    public void ResumedWorkerContinuesItsOwnSessionWithoutRenamingIt()
    {
        using var workspace = new InboxTestWorkspace();
        var engagement = InboxHandoffTests.Reserve(workspace, sessionsName: "sessions") with
        {
            Mode = InboxEngagementMode.Auto,
            Auto = new InboxAutoReviewState { Rule = "autopr", Post = true, Initial = true, HeadSha = InboxAutoReviewGitHubFake.Head, Attempt = 1 }
        };
        Directory.CreateDirectory(engagement.WorkerSessionFolder);
        File.WriteAllText(Path.Combine(engagement.WorkerSessionFolder, "events.jsonl"), "{}\n");

        var start = HeadlessInboxWorkerLauncher.CreateStartInfo(engagement, Options(), ["cop"], null, _ => true, resume: true);

        var arguments = start.ArgumentList.ToList();
        Assert.Equal(engagement.WorkerSessionId, arguments[arguments.IndexOf("--session-id") + 1]);
        Assert.DoesNotContain("--name", arguments);
        Assert.Equal("max", arguments[arguments.IndexOf("--reasoning-effort") + 1]);
        var prompt = arguments[arguments.IndexOf("-p") + 1];
        Assert.Contains("configured repository-access workflow", prompt);
        Assert.Contains("gh_inbox_auto_context", prompt);
    }

    private static async Task ConnectAutoPipeAsync(string profile, int timeoutMilliseconds)
    {
        using var pipe = new System.IO.Pipes.NamedPipeClientStream(".", InboxPaths.AutoPipeName(profile),
            System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous | System.IO.Pipes.PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(timeoutMilliseconds);
    }
}
