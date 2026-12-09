// Licensed under the MIT License.

using System.Text.Json;
using PrCopilot.Inbox;

namespace PrCopilot.Tests;

internal static class InboxGitHubFixtures
{
    public const string NotificationPath = "/notifications?all=true&participating=false&per_page=50";
    public const string ReviewCommentPath = "/repos/owner/repo/pulls/42/comments?per_page=100";
    public const string Url = "https://github.com/owner/repo/pull/42";
    public const string Head = "0123456789012345678901234567890123456789";
    public const string Modified = "Thu, 10 Sep 2026 20:00:00 GMT";
    public static InboxAccount Account { get; } = new("github.com", "42", "reviewer");
    public static DateTimeOffset Time(int minutes) => DateTimeOffset.Parse("2026-09-10T20:00:00Z").AddMinutes(minutes);

    public static Dictionary<string, object?> Actor(string login = "author", string type = "User") =>
        new() { ["login"] = login, ["__typename"] = type };

    public static Dictionary<string, object?> Subject(string body = "", bool pullRequest = true) => new()
    {
        ["__typename"] = pullRequest ? "PullRequest" : "Issue",
        ["id"] = "subject-node",
        ["number"] = 42,
        ["title"] = "A subject",
        ["body"] = body,
        ["url"] = pullRequest ? Url : Url.Replace("/pull/", "/issues/", StringComparison.Ordinal),
        ["state"] = "OPEN",
        ["createdAt"] = Time(0),
        ["updatedAt"] = Time(10),
        ["lastEditedAt"] = null,
        ["author"] = Actor(),
        ["editor"] = Actor(),
        ["headRefOid"] = pullRequest ? Head : null,
        ["merged"] = pullRequest ? false : null
    };

    public static InboxNotification Notification(string reason = "mention", string? apiUrl = null, bool pullRequest = true) => new()
    {
        ThreadId = "thread-1",
        Repository = "owner/repo",
        SubjectType = pullRequest ? "PullRequest" : "Issue",
        SubjectApiUrl = apiUrl ?? $"https://api.github.com/repos/owner/repo/{(pullRequest ? "pulls" : "issues")}/42",
        UpdatedAt = Time(10),
        Reason = reason,
        Unread = false
    };

    public static object NotificationRecord(bool unread = false, string reason = "mention", string id = "thread-1") => new
    {
        id,
        unread,
        reason,
        updated_at = Time(10),
        repository = new { full_name = "owner/repo" },
        subject = new { type = "PullRequest", url = Notification().SubjectApiUrl, latest_comment_url = "https://example.invalid/ignored" }
    };

    public static InboxGitHubResponse Json(object body, Dictionary<string, string>? headers = null, int status = 200) =>
        new(status, JsonSerializer.Serialize(body), headers);

    public static InboxGitHubResponse Graph(object subject, InboxAccount? account = null)
    {
        account ??= Account;
        return Json(new
        {
            data = new
            {
                viewer = new { databaseId = long.Parse(account.Id), login = account.Login },
                repository = new { nameWithOwner = "owner/repo", subject }
            }
        });
    }

    public static InboxGitHubResponse Page(InboxGitHubQuery query, object?[] nodes, bool next = false,
        string? cursor = "cursor-end", InboxAccount? account = null, string subjectId = "subject-node")
    {
        var field = query switch
        {
            InboxGitHubQuery.Comments => "comments",
            InboxGitHubQuery.Reviews => "reviews",
            InboxGitHubQuery.ReviewRequests => "reviewRequests",
            InboxGitHubQuery.Timeline => "timelineItems",
            _ => throw new ArgumentOutOfRangeException(nameof(query))
        };
        return Graph(new Dictionary<string, object?>
        {
            ["id"] = subjectId,
            [field] = new { nodes, pageInfo = new { hasNextPage = next, endCursor = cursor } }
        }, account);
    }

    public static Dictionary<string, object?> Comment(string id, string body = "@reviewer please help", string author = "author",
        int created = 1, int? edited = null) => new()
    {
        ["id"] = id,
        ["body"] = body,
        ["url"] = Url + "#issuecomment-" + id,
        ["createdAt"] = Time(created),
        ["updatedAt"] = Time(edited ?? created),
        ["lastEditedAt"] = edited == null ? null : Time(edited.Value),
        ["author"] = Actor(author),
        ["editor"] = edited == null ? null : Actor(author)
    };

    public static Dictionary<string, object?> Review(string id = "review-1", string author = "reviewer",
        int submitted = 2, string state = "COMMENTED", string body = "", int? edited = null, string actorType = "User") => new()
    {
        ["id"] = id,
        ["body"] = body,
        ["url"] = Url + "#pullrequestreview-" + id,
        ["createdAt"] = Time(submitted),
        ["updatedAt"] = Time(edited ?? submitted),
        ["lastEditedAt"] = edited == null ? null : Time(edited.Value),
        ["submittedAt"] = state is "PENDING" or "DRAFT" ? null : Time(submitted),
        ["state"] = state,
        ["author"] = Actor(author, actorType),
        ["editor"] = edited == null ? null : Actor(author, actorType),
        ["commit"] = new { oid = Head }
    };

    public static object UserReviewer(string login = "reviewer") => new { __typename = "User", login };
    public static object TeamReviewer(string slug = "review-team") =>
        new { __typename = "Team", slug, organization = new { login = "owner" } };
    public static object BotReviewer(string login = "copilot-pull-request-reviewer") => new { __typename = "Bot", login };

    public static object Request(string id = "current-request", bool? asCodeOwner = false, object? reviewer = null) =>
        new { id, asCodeOwner, requestedReviewer = reviewer ?? UserReviewer() };

    public static object Event(string id = "request-event", int created = 5, bool removed = false, object? reviewer = null) => new
    {
        __typename = removed ? "ReviewRequestRemovedEvent" : "ReviewRequestedEvent",
        id,
        createdAt = Time(created),
        actor = Actor(),
        requestedReviewer = reviewer ?? UserReviewer()
    };

    public static object RestComment(string id, string body = "@reviewer look at this", int edited = 3,
        string author = "author", bool isEdit = false) => new
    {
        node_id = id,
        body,
        html_url = Url + "#discussion_r" + id,
        created_at = Time(isEdit ? 1 : edited),
        updated_at = Time(edited),
        user = new { login = author, type = "User" }
    };

    public static InboxGitHubResponse ReviewCommentNodes(params Dictionary<string, object?>[] comments)
    {
        foreach (var comment in comments)
            comment["__typename"] = "PullRequestReviewComment";
        return Json(new { data = new { viewer = new { databaseId = 42, login = "reviewer" }, nodes = comments } });
    }
}
