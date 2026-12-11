// Licensed under the MIT License.

using PrCopilot.Inbox;

namespace PrCopilot.Tests;

internal sealed class InboxAutoReviewGitHubFake : IInboxAutoReviewGitHub
{
    public const string Head = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    public const string Patch = "@@ -1,2 +1,12 @@\n line1\n+line2\n+line3\n+line4\n+line5\n+line6\n+line7\n+line8\n+line9\n+line10\n+line11\n line12";

    public InboxAutoReviewGitHubFake(InboxTestClock clock)
    {
        Pull = number => new InboxAutoReviewData.PullRequest
        {
            Viewer = "reviewer",
            Number = number,
            Title = InboxAutoReviewFixture.AutoTitle,
            State = "OPEN",
            IsDraft = false,
            CreatedAt = clock.GetUtcNow(),
            HeadSha = Head,
            BaseSha = new string('b', 40),
            Url = $"https://github.com/{InboxAutoReviewFixture.Repository}/pull/{number}",
            Author = new("azure-sdk-automation", "Bot")
        };
    }

    public Func<int, InboxAutoReviewData.PullRequest> Pull { get; set; }
    public List<InboxAutoReviewData.WorkflowRun> Runs { get; set; } = [];
    public List<InboxAutoReviewData.SearchHit> Hits { get; set; } = [];
    public Func<InboxAutoReviewData.Conversation> Conversation { get; set; } = () => InboxAutoReviewData.Conversation.Create(
        [CopilotComment("c1", "Consider a null check here.")], []);
    public List<InboxAutoReviewData.ChangedFile> Files { get; set; } = [new("src/A.cs", "modified", Patch)];
    /// <summary>Per-pull-request files for rule checks; pull requests not listed get <see cref="Files"/>.</summary>
    public Dictionary<(string Repository, int Number), List<InboxAutoReviewData.ChangedFile>> FilesByPull { get; } = [];
    public Dictionary<string, string> DefaultHeads { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<(string Repository, string Commit, string Path), string> Blobs { get; } = [];
    public int FileReads { get; private set; }
    public List<InboxAutoReviewData.ReviewPost> Posts { get; } = [];
    public Exception? PostFailure { get; set; }
    public InboxAutoReviewData.PostedReview? Existing { get; set; }
    public int Finds { get; private set; }

    public static InboxAutoReviewData.Entry CopilotComment(string id, string body) => new()
    {
        Id = id,
        Kind = "review_comment",
        Author = "copilot-pull-request-reviewer",
        AuthorType = "Bot",
        Body = body,
        Url = $"https://github.com/{InboxAutoReviewFixture.Repository}/pull/42#discussion_r1",
        CreatedAt = DateTimeOffset.Parse("2026-01-01T10:00:00Z"),
        UpdatedAt = DateTimeOffset.Parse("2026-01-01T10:00:00Z"),
        ThreadId = "thread-" + id,
        Path = "src/A.cs",
        Line = 5,
        IsResolved = false,
        IsOutdated = false
    };

    public Task<InboxAutoReviewData.PullRequest> GetPullRequestAsync(InboxAccount account, string repository, int number,
        CancellationToken cancellationToken) => Task.FromResult(Pull(number));

    public Task<IReadOnlyList<InboxAutoReviewData.WorkflowRun>> GetWorkflowRunsAsync(InboxAccount account, string repository,
        string headSha, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<InboxAutoReviewData.WorkflowRun>>(Runs);

    public Task<IReadOnlyList<InboxAutoReviewData.SearchHit>> SearchOpenPullRequestsAsync(InboxAccount account, string repository,
        string author, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<InboxAutoReviewData.SearchHit>>(Hits);

    public Task<InboxAutoReviewData.Conversation> GetConversationAsync(InboxAccount account, string repository, int number,
        CancellationToken cancellationToken) => Task.FromResult(Conversation());

    public Task<IReadOnlyList<InboxAutoReviewData.ChangedFile>> GetFilesAsync(InboxAccount account, string repository, int number,
        CancellationToken cancellationToken)
    {
        FileReads++;
        return Task.FromResult<IReadOnlyList<InboxAutoReviewData.ChangedFile>>(
            FilesByPull.TryGetValue((repository, number), out var files) ? files : Files);
    }

    public Task<string> GetDefaultBranchHeadAsync(InboxAccount account, string repository, CancellationToken cancellationToken) =>
        Task.FromResult(DefaultHeads[repository]);

    public Task<IReadOnlyDictionary<string, string?>> GetBlobShasAsync(InboxAccount account, string repository, string commit,
        IReadOnlyCollection<string> paths, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyDictionary<string, string?>>(paths.ToDictionary(path => path,
            path => Blobs.TryGetValue((repository, commit, path), out var sha) ? sha : null, StringComparer.Ordinal));

    public Task<InboxAutoReviewData.PostedReview> PostReviewAsync(InboxAccount account, string repository, int number,
        InboxAutoReviewData.ReviewPost review, CancellationToken cancellationToken)
    {
        Posts.Add(review);
        if (PostFailure != null)
            return Task.FromException<InboxAutoReviewData.PostedReview>(PostFailure);
        return Task.FromResult(new InboxAutoReviewData.PostedReview(101,
            $"https://github.com/{repository}/pull/{number}#pullrequestreview-101", review.Body, "COMMENTED", review.CommitId, account.Login));
    }

    public Task<InboxAutoReviewData.PostedReview?> FindReviewAsync(InboxAccount account, string repository, int number, string marker,
        CancellationToken cancellationToken)
    {
        Finds++;
        return Task.FromResult(Existing);
    }

    public Task<IReadOnlyList<InboxAutoReviewData.PostedComment>> GetReviewCommentsAsync(InboxAccount account, string repository,
        int number, long reviewId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<InboxAutoReviewData.PostedComment>>(Posts.LastOrDefault()?.Comments
            .Select((c, i) => new InboxAutoReviewData.PostedComment(i + 1, reviewId, c.Path, c.Line, c.StartLine, c.Body, "https://example"))
            .ToList() ?? []);
}
