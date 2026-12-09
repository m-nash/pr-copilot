// Licensed under the MIT License.

using PrCopilot.Inbox;

namespace PrCopilot.Tests;

internal sealed class InboxCoordinatorFixture : IAsyncDisposable
{
    private readonly InboxTestWorkspace _workspace = new();
    public InboxTestClock Clock { get; } = new();
    public InboxCoordinatorGitHubFake GitHub { get; } = new();
    public InboxCoordinatorLauncherFake Launcher { get; } = new();
    public InboxStore Store { get; }
    public InboxCoordinator Coordinator { get; }

    public InboxCoordinatorFixture()
    {
        var home = Path.Combine(_workspace.DirectoryPath, ".copilot");
        var profile = Path.Combine(home, "gh-inbox", "github.com", "42");
        var session = Path.Combine(home, "session-state", Guid.NewGuid().ToString());
        Directory.CreateDirectory(session);
        Store = new InboxStore(profile, GitHub.Account);
        Coordinator = new InboxCoordinator(Store, GitHub, Launcher, session,
            new InboxOptions { PollIntervalSeconds = 60 }, Clock);
    }

    public InboxItem Ready(int number = 42)
    {
        var item = Store.UpsertEvidence(Evidence(number), Clock.GetUtcNow())!;
        return Store.RecordTriage(item.Id, item.Version, new InboxTriageDecision
        {
            Recommendation = InboxRecommendation.ShouldAddress,
            Summary = "A personal question needs an answer.",
            Reasons = ["A new personal mention from the author."],
            EvidenceUrls = [item.Evidence.Url],
            Confidence = 1
        }, Clock.GetUtcNow());
    }

    public static InboxEvidence Evidence(int number = 42)
    {
        var url = $"https://github.com/owner/repo/pull/{number}";
        return InboxContractTests.Evidence($"node-{number}") with
        {
            Number = number,
            Url = url,
            Signals =
            [
                new InboxSignal
                {
                    Id = $"comment-{number}", Revision = "1", Kind = InboxSignalKind.PersonalMention,
                    CreatedAt = DateTimeOffset.Parse("2026-01-01T11:00:00Z"),
                    Actor = "author", Target = "reviewer", Body = "@reviewer please take a look.",
                    Url = url + "#issuecomment-1"
                }
            ]
        };
    }

    public static InboxNotification Notification(int number) => new()
    {
        ThreadId = number.ToString(),
        Repository = "owner/repo",
        SubjectApiUrl = $"https://api.github.com/repos/owner/repo/pulls/{number}",
        SubjectType = "PullRequest",
        UpdatedAt = DateTimeOffset.Parse("2026-01-01T11:00:00Z"),
        Reason = "mention",
        Unread = false
    };

    public async ValueTask DisposeAsync()
    {
        await Coordinator.DisposeAsync();
        _workspace.Dispose();
    }
}
