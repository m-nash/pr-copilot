// Licensed under the MIT License.

using System.Text.Json;
using PrCopilot.StateMachine;

namespace PrCopilot.Tests;

[Collection("GitHub CLI")]
public class PrStatusFetcherTests : IDisposable
{
    private static readonly GitHubRepo Repository = new(GitHubRepo.DefaultHost, "owner", "repo");
    private readonly FakeGitHubCliFixture _gh = new();

    [Fact]
    public async Task FetchReviewsAsync_ReadsApprovalsBeyondFirstPage()
    {
        _gh.RespondToPages("repos/owner/repo/pulls/42/reviews",
            """[{"user":{"login":"early-reviewer"},"state":"APPROVED","commit_id":"old-sha","submitted_at":"2026-10-27T02:45:08Z"}]""",
            """[{"user":{"login":"late-reviewer"},"state":"APPROVED","commit_id":"head-sha","submitted_at":"2026-10-30T21:02:17Z"}]""");

        var result = await PrStatusFetcher.FetchReviewsAsync(Repository, 42, "head-sha");

        Assert.Equal("late-reviewer", Assert.Single(result.Approvals).Author);
        Assert.Equal("early-reviewer", Assert.Single(result.StaleApprovals).Author);
    }

    [Fact]
    public async Task FetchReviewsAsync_LaterCommentReviewKeepsApproval()
    {
        _gh.RespondToPages("repos/owner/repo/pulls/42/reviews", """
            [
              {"user":{"login":"approver"},"state":"APPROVED","commit_id":"head-sha","submitted_at":"2026-10-30T20:00:00Z"},
              {"user":{"login":"approver"},"state":"COMMENTED","commit_id":"head-sha","submitted_at":"2026-10-30T20:05:00Z"},
              {"user":{"login":"blocker"},"state":"APPROVED","commit_id":"head-sha","submitted_at":"2026-10-30T20:00:00Z"},
              {"user":{"login":"blocker"},"state":"CHANGES_REQUESTED","commit_id":"head-sha","submitted_at":"2026-10-30T20:10:00Z"},
              {"user":{"login":"blocker"},"state":"COMMENTED","commit_id":"head-sha","submitted_at":"2026-10-30T20:15:00Z"}
            ]
            """);

        var result = await PrStatusFetcher.FetchReviewsAsync(Repository, 42, "head-sha");

        var approval = Assert.Single(result.Approvals);
        Assert.Equal("approver", approval.Author);
        Assert.Equal(new DateTime(2026, 10, 30, 20, 0, 0, DateTimeKind.Utc), approval.SubmittedAt);
        Assert.Empty(result.StaleApprovals);
    }

    [Fact]
    public async Task FetchUnresolvedCommentsAsync_ReadsThreadsBeyondFirstPage()
    {
        _gh.RespondToPages("graphql",
            ReviewThreadPage("resolved-thread", isResolved: true, hasNextPage: true),
            ReviewThreadPage("open-thread", isResolved: false, hasNextPage: false));

        var comments = await PrStatusFetcher.FetchUnresolvedCommentsAsync(Repository, 42, "author");

        Assert.Equal("open-thread", Assert.Single(comments).Id);
    }

    [Fact]
    public async Task FetchUnresolvedCommentsAsync_ReadsAuthorAssociation()
    {
        _gh.RespondToPages("graphql", ReviewThreadPage("open-thread", isResolved: false, hasNextPage: false));

        var comment = Assert.Single(await PrStatusFetcher.FetchUnresolvedCommentsAsync(Repository, 42, "author"));

        Assert.Equal("MEMBER", comment.AuthorAssociation);
    }

    [Fact]
    public async Task FetchUnresolvedCommentsAsync_KeepsNonAsciiText()
    {
        _gh.RespondToPages("graphql", """
            {"data":{"repository":{"pullRequest":{"reviewThreads":{"pageInfo":{"hasNextPage":false,"endCursor":"c"},"nodes":[
              {"id":"thread-1","isResolved":false,"isOutdated":false,
               "comments":{"totalCount":1,"nodes":[{"databaseId":1,"author":{"login":"reviewer","__typename":"User"},"authorAssociation":"MEMBER","body":"Range changes take 7–9 seconds 🤖","url":"https://github.com/owner/repo/pull/42#discussion_r1","path":"src/File.cs","line":10}]},
               "lastReply":{"nodes":[{"author":{"login":"reviewer","__typename":"User"},"authorAssociation":"MEMBER","createdAt":"2026-12-10T00:00:00Z"}]}}
            ]}}}}}
            """);

        var comment = Assert.Single(await PrStatusFetcher.FetchUnresolvedCommentsAsync(Repository, 42, "author"));

        Assert.Equal("Range changes take 7–9 seconds 🤖", comment.Body);
    }

    [Fact]
    public async Task FetchUnresolvedCommentsAsync_KeepsGitHubActionsThreads()
    {
        // Workflow reviewers such as Azure/azure-sdk-for-net's pr-re-review post their threads as github-actions[bot].
        _gh.RespondToPages("graphql", ReviewThreadPage("re-review-thread", isResolved: false, hasNextPage: false,
            author: new { login = "github-actions", __typename = "Bot" }));

        var comment = Assert.Single(await PrStatusFetcher.FetchUnresolvedCommentsAsync(Repository, 42, "author"));

        Assert.Equal("github-actions[bot]", comment.Author);
    }

    [Fact]
    public async Task FetchUnresolvedCommentsAsync_GivesAutoModeTheWholeThread()
    {
        _gh.RespondToPages("graphql", """
            {"data":{"repository":{"pullRequest":{"reviewThreads":{"pageInfo":{"hasNextPage":false,"endCursor":"c"},"nodes":[
              {"id":"thread-1","isResolved":false,"isOutdated":false,
               "comments":{"totalCount":2,"nodes":[
                 {"databaseId":1,"author":{"login":"reviewer","__typename":"User"},"authorAssociation":"MEMBER","body":"Please add a guard","url":"https://github.com/owner/repo/pull/42#discussion_r1","path":"src/File.cs","line":10},
                 {"databaseId":2,"author":{"login":"teammate","__typename":"User"},"authorAssociation":"MEMBER","body":"Could you add a test too?","url":"https://github.com/owner/repo/pull/42#discussion_r2","path":"src/File.cs","line":10}]},
               "lastReply":{"nodes":[{"author":{"login":"teammate","__typename":"User"},"authorAssociation":"MEMBER","createdAt":"2026-12-10T00:00:00Z"}]}}
            ]}}}}}
            """);
        var state = new MonitorState
        {
            Host = "msft.ghe.com",
            Owner = "owner",
            Repo = "repo",
            PrNumber = 42,
            PrAuthor = "author",
            CurrentUser = "author",
            AutoMode = true,
            SessionFolder = Path.GetTempPath(),
            UnresolvedComments = await PrStatusFetcher.FetchUnresolvedCommentsAsync(new GitHubRepo("msft.ghe.com", "owner", "repo"), 42, "author", "author")
        };

        var action = MonitorTransitions.BuildTerminalAction(state, TerminalStateType.NewComment);

        Assert.Equal("auto_address_comments", action.Task);
        Assert.Contains("Could you add a test too?", JsonSerializer.Serialize(action.Context));
        Assert.Contains(_gh.ReadRequests(), r => r.Any(arg => arg.Contains("comments(first: 100)", StringComparison.Ordinal)));
        // The agent's shell may hold a github.com token that gh would send to the enterprise host.
        Assert.DoesNotContain("gh api", action.Instructions);
    }

    [Fact]
    public async Task FetchCheckRunsAsync_CountsFailedCheckRunBeyondFirstPage()
    {
        _gh.RespondToPages("repos/owner/repo/commits/head-sha/check-runs",
            """{"check_runs":[{"name":"build","status":"completed","conclusion":"success"}]}""",
            """{"check_runs":[{"name":"test","status":"completed","conclusion":"failure"}]}""");
        _gh.RespondToPages("repos/owner/repo/commits/head-sha/status", """{"statuses":[]}""");

        var result = await PrStatusFetcher.FetchCheckRunsAsync(Repository, "head-sha");

        Assert.Equal(1, result.Counts.Failed);
        Assert.Equal("test", Assert.Single(result.Failures).Name);
    }

    [Fact]
    public async Task FetchCheckRunsAsync_CountsFailedStatusBeyondFirstPage()
    {
        _gh.RespondToPages("repos/owner/repo/commits/head-sha/check-runs", """{"check_runs":[]}""");
        _gh.RespondToPages("repos/owner/repo/commits/head-sha/status",
            """{"statuses":[{"context":"license/cla","state":"success"}]}""",
            """{"statuses":[{"context":"legacy-ci","state":"failure"}]}""");

        var result = await PrStatusFetcher.FetchCheckRunsAsync(Repository, "head-sha");

        Assert.Equal(1, result.Counts.Failed);
    }

    private static string ReviewThreadPage(string threadId, bool isResolved, bool hasNextPage, object? author = null) => JsonSerializer.Serialize(new
    {
        data = new
        {
            repository = new
            {
                pullRequest = new
                {
                    reviewThreads = new
                    {
                        pageInfo = new { hasNextPage, endCursor = threadId },
                        nodes = new[]
                        {
                            new
                            {
                                id = threadId,
                                isResolved,
                                comments = new
                                {
                                    totalCount = 1,
                                    nodes = new[] { new { author = author ?? new { login = "reviewer" }, authorAssociation = "MEMBER", body = "Please fix", url = "https://github.com/owner/repo/pull/42" } }
                                }
                            }
                        }
                    }
                }
            }
        }
    });

    public void Dispose() => _gh.Dispose();
}
