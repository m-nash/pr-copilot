// Licensed under the MIT License.

using System.Text.Json;
using PrCopilot.Inbox;

namespace PrCopilot.Tests;

internal sealed class InboxAutoReviewFixture : IAsyncDisposable
{
    public const string AutoTitle = "[AutoPR Azure.Compute.Batch]-generated-from-SDK Generation - .NET-7045785";
    public const string Repository = "Azure/azure-sdk-for-net";
    private readonly InboxTestWorkspace _workspace = new();
    private int _stamp;

    public InboxAutoReviewFixture()
    {
        AutoGitHub = new InboxAutoReviewGitHubFake(Clock);
        var home = Path.Combine(_workspace.DirectoryPath, ".copilot");
        Profile = Path.Combine(home, "gh-inbox", "github.com", "42");
        Session = Path.Combine(home, "session-state", Guid.NewGuid().ToString());
        Directory.CreateDirectory(Session);
        Store = new InboxStore(Profile, GitHub.Account);
        OptionsPath = Path.Combine(Profile, "options.json");
        SetOptions(Options());
        Coordinator = new InboxCoordinator(Store, GitHub, Launcher, Session, new InboxOptions { PollIntervalSeconds = 60 }, Clock,
            AutoGitHub, Workers, new InboxAutoReviewSettings(new InboxAutoReviewOptions(), OptionsPath));
    }

    public string Profile { get; }
    public string Session { get; }

    public InboxTestClock Clock { get; } = new();
    public InboxCoordinatorGitHubFake GitHub { get; } = new();
    public InboxCoordinatorLauncherFake Launcher { get; } = new();
    public InboxAutoReviewGitHubFake AutoGitHub { get; }
    public InboxAutoWorkerLauncherFake Workers { get; } = new();
    public InboxStore Store { get; }
    public InboxCoordinator Coordinator { get; }
    public string OptionsPath { get; }

    public static InboxAutoReviewOptions Options() => new()
    {
        Enabled = true,
        Model = "claude-opus-5.5",
        ReasoningEffort = "max",
        AutomatedReviewWorkflows =
            ["Copilot code review", "Pull Request Re-Review", "Management Naming Review", "Azure .NET Provisioning SDK PR Review"],
        Rules =
        [
            new InboxRule
            {
                Name = "autopr",
                Authors = ["azure-sdk-automation"],
                TitlePattern = @"^\[AutoPR [^\]]+\]-generated-from-SDK Generation - \.NET",
                Repositories = [Repository]
            }
        ]
    };

    public void SetOptions(InboxAutoReviewOptions options) => SetRawOptions(new { autoReview = options });

    public void SetRawOptions(object options)
    {
        File.WriteAllText(OptionsPath, InboxJson.Serialize(options));
        File.SetLastWriteTimeUtc(OptionsPath, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMinutes(++_stamp));
    }

    public async Task PollAsync()
    {
        Clock.Advance(TimeSpan.FromMinutes(1));
        await Coordinator.PollOnceAsync(CancellationToken.None);
    }

    /// <summary>A manager started after this one stopped, sharing the same profile and fakes.</summary>
    public InboxCoordinator NewManager() => new(new InboxStore(Profile, GitHub.Account), GitHub, Launcher, Session,
        new InboxOptions { PollIntervalSeconds = 60 }, Clock, AutoGitHub, Workers,
        new InboxAutoReviewSettings(new InboxAutoReviewOptions(), OptionsPath));

    public static InboxEvidence AutoPr(int number, string author = "azure-sdk-automation", string title = AutoTitle,
        params InboxSignal[] signals) => InboxContractTests.Evidence($"node-{number}") with
        {
            Repository = Repository,
            Number = number,
            Url = $"https://github.com/{Repository}/pull/{number}",
            Author = author,
            Title = title,
            HeadSha = InboxAutoReviewGitHubFake.Head,
            Signals = signals.ToList()
        };

    public static InboxSignal Request(int number, string actor = "azure-sdk-automation") => new()
    {
        Id = $"request-{number}-{actor}",
        Revision = "1",
        Kind = InboxSignalKind.ReviewRequest,
        CreatedAt = DateTimeOffset.Parse("2026-01-01T11:00:00Z"),
        Actor = actor,
        Target = "reviewer",
        Url = $"https://github.com/{Repository}/pull/{number}"
    };

    public static InboxSignal Mention(int number, string actor, string body) => new()
    {
        Id = $"mention-{number}-{actor}",
        Revision = "1",
        Kind = InboxSignalKind.PersonalMention,
        CreatedAt = DateTimeOffset.Parse("2026-01-01T11:30:00Z"),
        Actor = actor,
        Target = "reviewer",
        Body = body,
        Url = $"https://github.com/{Repository}/pull/{number}#issuecomment-1"
    };

    public InboxItem Track(InboxEvidence evidence) => Store.UpsertEvidence(evidence, Clock.GetUtcNow())!;

    public InboxEngagement AutoJob(string itemId) =>
        Store.ListEngagements().Where(j => j.ItemId == itemId && j.Mode == InboxEngagementMode.Auto).MaxBy(j => j.CreatedAt)!;

    public async Task<JsonElement> CallAsync(InboxEngagement job, InboxAutoOperation operation, object? review = null)
    {
        var response = await Coordinator.AutoReviewAsync(new InboxAutoRequest
        {
            Operation = operation,
            EngagementId = job.Id,
            WorkerSessionId = job.WorkerSessionId,
            SignalGeneration = job.SignalGeneration,
            ReviewJson = review == null ? null : InboxJson.Serialize(review)
        }, CancellationToken.None);
        Assert.True(response.Success, response.Error);
        using var document = JsonDocument.Parse(response.Result!);
        return document.RootElement.Clone();
    }

    /// <summary>Tracks an AutoPR that requested the user, dispatches it, and reads its conversation as a worker would.</summary>
    public async Task<(InboxItem Item, InboxEngagement Job, string SnapshotId)> StartReviewAsync(int number = 42)
    {
        var item = Track(AutoPr(number, signals: Request(number)));
        await PollAsync();
        var job = AutoJob(item.Id);
        var context = await CallAsync(job, InboxAutoOperation.Context);
        return (item, Store.GetEngagement(job.Id), context.GetProperty("snapshotId").GetString()!);
    }

    public static object Review(string snapshotId, object[]? comments = null, string[]? findings = null,
        string headSha = InboxAutoReviewGitHubFake.Head, bool complete = true) => new
        {
            snapshotId,
            headSha,
            coverage = new { complete, blockers = complete ? Array.Empty<string>() : ["Could not build the project."] },
            comments = comments ?? [],
            generalFindings = findings ?? [],
            summary = "Reviewed the generated client."
        };

    public static object Comment(int line, string body, string path = "src/A.cs") => new { path, line, body };

    public async ValueTask DisposeAsync()
    {
        await Coordinator.DisposeAsync();
        _workspace.Dispose();
    }
}
