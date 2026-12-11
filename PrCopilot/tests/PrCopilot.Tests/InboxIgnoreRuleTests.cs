// Licensed under the MIT License.

using PrCopilot.Inbox;
using static PrCopilot.Tests.InboxAutoReviewFixture;
using ChangedFile = PrCopilot.Inbox.InboxAutoReviewData.ChangedFile;

namespace PrCopilot.Tests;

public class InboxIgnoreRuleTests
{
    private const string Tools = "Azure/azure-sdk-tools";
    private const string SyncTitle = "Sync eng/common directory with azure-sdk-tools for PR 17873";

    private static InboxRule Rule(bool mirror = true) => new()
    {
        Name = "eng-common-sync",
        Action = InboxRule.IgnoreAction,
        Authors = ["azure-sdk-automation"],
        TitlePattern = @"^Sync eng/common directory with azure-sdk-tools (for PR (?<pr>\d+)|repository)$",
        Repositories = [Repository],
        MirrorOf = mirror ? new InboxMirror { Repository = Tools, Path = "eng/common" } : null
    };

    private static InboxAutoReviewFixture Fixture(bool mirror = true)
    {
        var f = new InboxAutoReviewFixture();
        f.SetRawOptions(new { rules = new[] { Rule(mirror) }, autoReview = Options() });
        return f;
    }

    private static ChangedFile File(string path, string sha, string status = "modified") => new(path, status, null, sha);

    [Fact]
    public void MirrorOfNeedsTheIgnoreActionAndAFolder()
    {
        Rule().Validate();
        Assert.Throws<ArgumentException>(() => (Rule() with { Action = InboxRule.AutoReviewAction }).Validate());
        Assert.Throws<ArgumentException>(() => (Rule() with { MirrorOf = new() { Repository = Tools, Path = "../eng" } }).Validate());
        Assert.Throws<ArgumentException>(() => (Rule() with { MirrorOf = new() { Repository = "tools", Path = "eng/common/" } }).Validate());
    }

    [Fact]
    public async Task IgnoreRuleRetiresMatchingPullRequestsWithoutTriage()
    {
        await using var f = Fixture(mirror: false);
        var requested = f.Track(AutoPr(42, title: SyncTitle, signals: Request(42)));
        var tracked = f.Track(AutoPr(43, title: SyncTitle, signals: Request(43) with { Kind = InboxSignalKind.Uncertain, Target = "azure/azure-sdk-eng" }));
        var watched = f.Store.RecordTriage(tracked.Id, tracked.Version, InboxStoreTests.Decision(InboxRecommendation.Watch), f.Clock.GetUtcNow());
        Assert.Equal(InboxItemState.Watching, watched.State);
        Assert.Empty((await f.Coordinator.WaitForWorkAsync(null, CancellationToken.None, waitForChange: false)).Triage);

        await f.PollAsync();

        foreach (var id in new[] { requested.Id, watched.Id })
        {
            var item = f.Store.GetItem(id);
            Assert.Equal(InboxItemState.Done, item.State);
            Assert.Equal("Ignored by rule 'eng-common-sync'.", item.Note);
            Assert.Equal(item.Generation, item.AcknowledgedGeneration);
        }
    }

    [Fact]
    public async Task APersonAskingTheUserOverridesAnIgnoreRule()
    {
        await using var f = Fixture(mirror: false);
        var item = f.Track(AutoPr(42, title: SyncTitle, signals: Request(42, actor: "alice")));

        await f.PollAsync();

        Assert.Equal(InboxItemState.NeedsTriage, f.Store.GetItem(item.Id).State);
        Assert.Contains((await f.Coordinator.WaitForWorkAsync(null, CancellationToken.None, waitForChange: false)).Triage,
            packet => packet.Id == item.Id);
    }

    [Fact]
    public async Task MirrorRuleRetiresAnExactCopyOfItsSourcePullRequest()
    {
        await using var f = Fixture();
        f.AutoGitHub.FilesByPull[(Repository, 42)] =
            [File("eng/common/a.yml", "sha-a"), File("eng/common/old.ps1", "sha-old", "removed")];
        // The source also changes a file outside the mirror and one whose copy here already matches.
        f.AutoGitHub.FilesByPull[(Tools, 17873)] =
            [File("eng/common/a.yml", "sha-a"), File("eng/common/old.ps1", "sha-old", "removed"), File("eng/common/c.md", "sha-c"),
                File("tools/Other.cs", "sha-x")];
        f.AutoGitHub.Blobs[(Repository, InboxAutoReviewGitHubFake.Head, "eng/common/c.md")] = "sha-c";
        var item = f.Track(AutoPr(42, title: SyncTitle, signals: Request(42)));

        await f.PollAsync();

        var ignored = f.Store.GetItem(item.Id);
        Assert.Equal(InboxItemState.Done, ignored.State);
        Assert.Equal($"Ignored by rule 'eng-common-sync': every changed file matches {Tools}#17873.", ignored.Note);
    }

    [Fact]
    public async Task MirrorMismatchGoesToTriageWithTheReasonUntilThePullRequestChanges()
    {
        await using var f = Fixture();
        f.AutoGitHub.FilesByPull[(Repository, 42)] = [File("eng/common/a.yml", "sha-ours")];
        f.AutoGitHub.FilesByPull[(Tools, 17873)] = [File("eng/common/a.yml", "sha-theirs")];
        var item = f.Track(AutoPr(42, title: SyncTitle, signals: Request(42)));

        await f.PollAsync();
        var reads = f.AutoGitHub.FileReads;
        await f.PollAsync();

        Assert.Equal(reads, f.AutoGitHub.FileReads);
        Assert.Equal(InboxItemState.NeedsTriage, f.Store.GetItem(item.Id).State);
        var packet = Assert.Single((await f.Coordinator.WaitForWorkAsync(null, CancellationToken.None, waitForChange: false)).Triage);
        Assert.Contains(packet.Notes, note => note.Contains($"eng/common/a.yml differs from {Tools}#17873", StringComparison.Ordinal));

        f.AutoGitHub.FilesByPull[(Repository, 42)] = [File("eng/common/a.yml", "sha-theirs")];
        f.Track(AutoPr(42, title: SyncTitle, signals: Request(42)) with { HeadSha = new string('c', 40) });
        await f.PollAsync();

        Assert.Equal(InboxItemState.Done, f.Store.GetItem(item.Id).State);
    }

    [Fact]
    public async Task MirrorRuleSendsChangesOutsideItsFolderToTriage()
    {
        await using var f = Fixture();
        f.AutoGitHub.FilesByPull[(Repository, 42)] = [File("eng/common/a.yml", "sha-a"), File("eng/Directory.Build.props", "sha-b")];
        f.AutoGitHub.FilesByPull[(Tools, 17873)] = [File("eng/common/a.yml", "sha-a")];
        var item = f.Track(AutoPr(42, title: SyncTitle, signals: Request(42)));

        await f.PollAsync();

        var flagged = f.Store.GetItem(item.Id);
        Assert.Equal(InboxItemState.NeedsTriage, flagged.State);
        Assert.Equal("it changes eng/Directory.Build.props, which is outside eng/common/.", flagged.RuleCheck!.Failure);
    }

    [Fact]
    public async Task MirrorRuleWithoutASourcePullRequestComparesTheDefaultBranch()
    {
        await using var f = Fixture();
        var main = new string('d', 40);
        f.AutoGitHub.DefaultHeads[Tools] = main;
        f.AutoGitHub.Blobs[(Tools, main, "eng/common/a.yml")] = "sha-a";
        f.AutoGitHub.FilesByPull[(Repository, 42)] = [File("eng/common/a.yml", "sha-a")];
        var item = f.Track(AutoPr(42, title: "Sync eng/common directory with azure-sdk-tools repository", signals: Request(42)));

        await f.PollAsync();

        Assert.Equal($"Ignored by rule 'eng-common-sync': every changed file matches the default branch of {Tools}.",
            f.Store.GetItem(item.Id).Note);
    }
}
