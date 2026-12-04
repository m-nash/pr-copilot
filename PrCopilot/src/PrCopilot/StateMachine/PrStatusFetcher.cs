// Licensed under the MIT License.

using System.Diagnostics;
using System.Text.Json;
using PrCopilot.Services;

namespace PrCopilot.StateMachine;

/// <summary>
/// Fetches PR status data via the gh CLI. All GitHub API interactions
/// go through this class — no LLM involvement in data fetching.
/// </summary>
public static class PrStatusFetcher
{
    // Check run names to filter out (pipeline internal steps)
    private static readonly HashSet<string> FilteredCheckNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Prepare",
        "Cleanup artifacts",
        "Upload results",
        "Agent",
        "Handle pull_request_target opened event with azure login"
    };

    // CI/infrastructure bots to filter from reviews and comments
    private static readonly HashSet<string> CiBots = new(StringComparer.OrdinalIgnoreCase)
    {
        "azure-sdk[bot]",
        "github-actions[bot]",
        "azure-pipelines[bot]",
        "codecov[bot]",
        "dependabot[bot]",
        "azure-sdk"
    };

    /// <summary>
    /// Fetches the authenticated GitHub user's login name.
    /// Uses the user's own gh CLI auth (keyring) by stripping any injected tokens
    /// from the Copilot CLI host, which would otherwise authenticate as "Copilot".
    /// </summary>
    public static async Task<string> FetchCurrentUserAsync()
    {
        var login = await RunGhAsync("api user --jq .login", stripTokenEnv: true);
        return login.Trim();
    }

    /// <summary>
    /// Fetches PR info: title, body, head SHA/branch, base branch, URL, author, and mergeable state.
    /// </summary>
    public static async Task<PrInfo> FetchPrInfoAsync(string owner, string repo, int prNumber)
    {
        var json = await RunGhAsync(
            $"api repos/{owner}/{repo}/pulls/{prNumber} --jq \"{{title: .title, body: .body, sha: .head.sha, head_branch: .head.ref, base_branch: .base.ref, url: .html_url, author: .user.login, mergeable: .mergeable, mergeable_state: .mergeable_state, state: .state, merged: .merged}}\"");

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        return new PrInfo
        {
            Title = root.GetProperty("title").GetString() ?? "",
            Body = root.TryGetProperty("body", out var body) ? body.GetString() ?? "" : "",
            HeadSha = root.GetProperty("sha").GetString() ?? "",
            HeadBranch = root.TryGetProperty("head_branch", out var hb) ? hb.GetString() ?? "" : "",
            BaseBranch = root.TryGetProperty("base_branch", out var bb) ? bb.GetString() ?? "" : "",
            Url = root.GetProperty("url").GetString() ?? "",
            Author = root.TryGetProperty("author", out var a) ? a.GetString() ?? "" : "",
            Mergeable = root.TryGetProperty("mergeable", out var m) && m.ValueKind == JsonValueKind.True,
            MergeableState = root.TryGetProperty("mergeable_state", out var ms) ? ms.GetString() ?? "" : "",
            IsMerged = root.TryGetProperty("merged", out var mg) && mg.ValueKind == JsonValueKind.True,
            State = root.TryGetProperty("state", out var st) ? st.GetString() ?? "" : ""
        };
    }

    /// <summary>
    /// Reads everything a poll needs about a PR without changing the monitor state. A merged PR returns only its info.
    /// Polls also resolve threads that need no further reply; re-checks before re-showing a prompt or merging pass
    /// <paramref name="cleanUpThreads"/> false, because they must not write to GitHub before the user answers.
    /// </summary>
    public static async Task<PrStatus> FetchStatusAsync(string owner, string repo, int prNumber, string prAuthor, string currentUser, bool cleanUpThreads = true)
    {
        var info = await FetchPrInfoAsync(owner, repo, prNumber);
        if (info.IsMerged)
            return new PrStatus { Info = info };

        var checks = await FetchCheckRunsAsync(owner, repo, info.HeadSha);
        var reviews = await FetchReviewsAsync(owner, repo, prNumber, info.HeadSha);
        var comments = cleanUpThreads
            ? await FetchAndCleanUnresolvedCommentsAsync(owner, repo, prNumber, prAuthor, currentUser, reviews.Approvals)
            : await FetchUnresolvedCommentsAsync(owner, repo, prNumber, prAuthor, currentUser);
        return new PrStatus
        {
            Info = info,
            Checks = checks,
            Reviews = reviews,
            NeedsAction = comments.Where(c => !c.IsWaitingForReply).ToList(),
            WaitingForReply = comments.Where(c => c.IsWaitingForReply).ToList()
        };
    }

    /// <summary>
    /// Fetches check runs with filtering, dedup, and legacy status merge.
    /// Matches the exact GitHub PR UI counts.
    /// </summary>
    public static async Task<CheckRunResult> FetchCheckRunsAsync(string owner, string repo, string headSha)
    {
        // Fetch every page of check runs (per_page=100 — API defaults to 30)
        var checkRunsJson = await RunGhAsync(
            $"api \"repos/{owner}/{repo}/commits/{headSha}/check-runs?per_page=100\" --paginate --slurp");

        using var checkDoc = JsonDocument.Parse(checkRunsJson);
        var checkRuns = checkDoc.RootElement.EnumerateArray()
            .SelectMany(page => page.GetProperty("check_runs").EnumerateArray());

        // Filter and dedup by name
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var counts = new CheckRunCounts();
        var failures = new List<FailedCheckInfo>();

        foreach (var cr in checkRuns)
        {
            var name = cr.GetProperty("name").GetString() ?? "";

            // Filter out pipeline internal steps
            if (FilteredCheckNames.Contains(name))
                continue;

            // Dedup by name (first occurrence wins — matches unique_by behavior)
            if (!seen.Add(name))
                continue;

            var status = cr.GetProperty("status").GetString() ?? "";
            var conclusion = cr.TryGetProperty("conclusion", out var c) && c.ValueKind == JsonValueKind.String
                ? c.GetString() ?? ""
                : "";

            ClassifyCheckRun(status, conclusion, counts);

            if (conclusion is "failure" or "timed_out")
            {
                var outputTitle = cr.TryGetProperty("output", out var output) &&
                                  output.TryGetProperty("title", out var t) &&
                                  t.ValueKind == JsonValueKind.String
                    ? t.GetString() ?? "" : "";
                var externalId = cr.TryGetProperty("external_id", out var eid) && eid.ValueKind == JsonValueKind.String
                    ? eid.GetString() : null;

                failures.Add(new FailedCheckInfo
                {
                    Name = name,
                    Conclusion = conclusion,
                    Reason = outputTitle,
                    Url = cr.TryGetProperty("details_url", out var u) ? u.GetString() ?? "" : "",
                    ExternalId = externalId,
                    CompletedAt = cr.TryGetProperty("completed_at", out var completed) && completed.ValueKind == JsonValueKind.String
                        ? DateTime.Parse(completed.GetString()!, null, System.Globalization.DateTimeStyles.RoundtripKind)
                        : null
                });
            }
        }

        counts.Total = seen.Count;

        // Fetch every page of legacy commit statuses (API defaults to 30 per page) and merge
        var legacyJson = await RunGhAsync(
            $"api \"repos/{owner}/{repo}/commits/{headSha}/status?per_page=100\" --paginate --slurp");

        using var legacyDoc = JsonDocument.Parse(legacyJson);
        var statuses = legacyDoc.RootElement.EnumerateArray()
            .SelectMany(page => page.GetProperty("statuses").EnumerateArray());

        int legacyPending = 0, legacySuccess = 0, legacyFailure = 0;
        foreach (var s in statuses)
        {
            var state = s.GetProperty("state").GetString() ?? "";
            switch (state)
            {
                case "pending": legacyPending++; break;
                case "success": legacySuccess++; break;
                case "failure" or "error": legacyFailure++; break;
            }
        }

        counts.Passed += legacySuccess;
        counts.Failed += legacyFailure;
        counts.Pending += legacyPending;
        counts.Total += legacyPending + legacySuccess + legacyFailure;

        return new CheckRunResult { Counts = counts, Failures = failures };
    }

    /// <summary>
    /// Fetches every page of reviews and classifies each reviewer's latest verdict as a current or stale approval.
    /// </summary>
    public static async Task<ReviewResult> FetchReviewsAsync(string owner, string repo, int prNumber, string headSha)
    {
        var json = await RunGhAsync(
            $"api \"repos/{owner}/{repo}/pulls/{prNumber}/reviews?per_page=100\" --paginate --slurp");

        using var doc = JsonDocument.Parse(json);
        var reviews = doc.RootElement.EnumerateArray().SelectMany(page => page.EnumerateArray());

        var allAuthors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var verdictByUser = new Dictionary<string, (string state, string commitId, DateTime submittedAt)>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in reviews)
        {
            var user = r.TryGetProperty("user", out var author) && author.ValueKind == JsonValueKind.Object &&
                       author.TryGetProperty("login", out var login)
                ? login.GetString() ?? ""
                : "";
            var state = r.GetProperty("state").GetString() ?? "";
            var commitId = r.GetProperty("commit_id").GetString() ?? "";
            var submittedAt = r.TryGetProperty("submitted_at", out var sa) && sa.ValueKind == JsonValueKind.String
                ? DateTime.Parse(sa.GetString()!, null, System.Globalization.DateTimeStyles.RoundtripKind)
                : DateTime.MinValue;

            // Skip CI bots (but NOT copilot-pull-request-reviewer[bot])
            if (IsCiBot(user))
                continue;

            allAuthors.Add(user);

            // Reviews are chronological. As on GitHub, comment-only reviews (including thread
            // replies) keep a reviewer's earlier verdict instead of replacing it.
            if (state is "APPROVED" or "CHANGES_REQUESTED" or "DISMISSED")
                verdictByUser[user] = (state, commitId, submittedAt);
        }

        var approvals = new List<ReviewInfo>();
        var staleApprovals = new List<ReviewInfo>();
        var changesRequested = new List<ReviewInfo>();

        foreach (var (user, (state, commitId, submittedAt)) in verdictByUser)
        {
            if (state == "CHANGES_REQUESTED")
                changesRequested.Add(new ReviewInfo { Author = user, State = state, SubmittedAt = submittedAt });
            if (state != "APPROVED")
                continue;

            var review = new ReviewInfo { Author = user, State = state, SubmittedAt = submittedAt };

            if (string.Equals(commitId, headSha, StringComparison.OrdinalIgnoreCase))
            {
                approvals.Add(review);
            }
            else
            {
                review.IsStale = true;
                staleApprovals.Add(review);
            }
        }

        return new ReviewResult { Approvals = approvals, StaleApprovals = staleApprovals, ChangesRequested = changesRequested, AllReviewAuthors = allAuthors };
    }

    /// <summary>
    /// Fetches unresolved review comment threads via GraphQL.
    /// Classifies threads as "needs action" vs "waiting for reply" based on last commenter.
    /// </summary>
    public static async Task<List<CommentInfo>> FetchUnresolvedCommentsAsync(string owner, string repo, int prNumber, string prAuthor = "", string currentUser = "")
    {
        // Use GraphQL to get review threads with resolution status
        // Fetch first comment (original) and last comment (to check who replied last).
        // gh --paginate follows reviewThreads pages through $endCursor and pageInfo.
        var query = $$"""
            query($endCursor: String) {
              repository(owner: \"{{owner}}\", name: \"{{repo}}\") {
                pullRequest(number: {{prNumber}}) {
                  reviewThreads(first: 100, after: $endCursor) {
                    pageInfo { hasNextPage endCursor }
                    nodes {
                      id
                      isResolved
                      isOutdated
                      comments(first: 1) {
                        totalCount
                        nodes {
                          databaseId
                          author { login __typename }
                          authorAssociation
                          body
                          url
                          path
                          line
                        }
                      }
                      lastReply: comments(last: 1) {
                        nodes {
                          author { login __typename }
                          authorAssociation
                          createdAt
                        }
                      }
                    }
                  }
                }
              }
            }
            """;

        var json = await RunGhAsync($"api graphql --paginate --slurp -f query=\"{query.Replace("\n", " ")}\"");

        using var doc = JsonDocument.Parse(json);
        var threads = doc.RootElement.EnumerateArray().SelectMany(page => page
            .GetProperty("data")
            .GetProperty("repository")
            .GetProperty("pullRequest")
            .GetProperty("reviewThreads")
            .GetProperty("nodes")
            .EnumerateArray());

        var comments = new List<CommentInfo>();
        foreach (var thread in threads)
        {
            var isResolved = thread.GetProperty("isResolved").GetBoolean();
            if (isResolved)
                continue;

            var firstComments = thread.GetProperty("comments");
            var nodes = firstComments.GetProperty("nodes");
            if (nodes.GetArrayLength() == 0)
                continue;

            var totalCount = firstComments.GetProperty("totalCount").GetInt32();
            var firstComment = nodes[0];
            var author = NormalizeBotLogin(firstComment.GetProperty("author"));

            // Skip CI bot comments (but NOT copilot-pull-request-reviewer[bot])
            if (IsCiBot(author))
                continue;

            // Determine if PR author is the last replier
            var lastReplyAuthor = "";
            var lastReplyAuthorAssociation = "";
            var isWaitingForReply = false;
            DateTime? lastReplyAt = null;
            if (thread.TryGetProperty("lastReply", out var lastReply))
            {
                var lastNodes = lastReply.GetProperty("nodes");
                if (lastNodes.GetArrayLength() > 0)
                {
                    lastReplyAuthor = NormalizeBotLogin(lastNodes[0].GetProperty("author"));
                    lastReplyAuthorAssociation = ReadAuthorAssociation(lastNodes[0]);
                    if (lastNodes[0].TryGetProperty("createdAt", out var ca) && ca.ValueKind == JsonValueKind.String)
                        lastReplyAt = DateTime.Parse(ca.GetString()!, null, System.Globalization.DateTimeStyles.RoundtripKind);

                    // If the PR author or the signed-in user replied last (totalCount > 1),
                    // the ball is in the reviewer's court
                    if (totalCount > 1 && (IsUser(lastReplyAuthor, prAuthor) || IsUser(lastReplyAuthor, currentUser)))
                    {
                        isWaitingForReply = true;
                    }
                }
            }

            comments.Add(new CommentInfo
            {
                Id = thread.GetProperty("id").GetString() ?? "",
                Author = author,
                AuthorAssociation = ReadAuthorAssociation(firstComment),
                Body = firstComment.GetProperty("body").GetString() ?? "",
                Url = firstComment.GetProperty("url").GetString() ?? "",
                RestCommentId = firstComment.TryGetProperty("databaseId", out var dbId) && dbId.ValueKind == JsonValueKind.Number
                    ? dbId.GetInt64() : null,
                FilePath = firstComment.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String
                    ? p.GetString() ?? "" : "",
                Line = firstComment.TryGetProperty("line", out var l) && l.ValueKind == JsonValueKind.Number
                    ? l.GetInt32() : null,
                IsResolved = false,
                IsWaitingForReply = isWaitingForReply,
                LastReplyAuthor = lastReplyAuthor,
                LastReplyAuthorAssociation = lastReplyAuthorAssociation,
                LastReplyAt = lastReplyAt,
                ReplyCount = totalCount - 1
            });
        }

        return comments;
    }

    /// <summary>
    /// Fetches unresolved comments and auto-resolves any bot reviewer threads where the PR author
    /// has already replied. Bots (e.g. copilot-pull-request-reviewer[bot]) won't respond to replies,
    /// so "waiting for reply" threads from bots are resolved proactively to prevent infinite loops.
    /// Also auto-resolves waiting-for-reply threads whose original author has approved the PR
    /// AFTER we replied — approval after our reply implies acceptance.
    /// </summary>
    public static async Task<List<CommentInfo>> FetchAndCleanUnresolvedCommentsAsync(
        string owner, string repo, int prNumber, string prAuthor = "", string currentUser = "", IReadOnlyList<ReviewInfo>? approvals = null)
    {
        var comments = await FetchUnresolvedCommentsAsync(owner, repo, prNumber, prAuthor, currentUser);

        var botWaiting = comments
            .Where(c => c.IsWaitingForReply && IsBotReviewer(c.Author))
            .ToList();

        foreach (var comment in botWaiting)
        {
            DebugLogger.Log("BotAutoResolve", $"Auto-resolving bot thread {comment.Id} (author: {comment.Author})");
            var resolved = await ResolveThreadAsync(comment.Id);
            if (resolved)
            {
                comments.Remove(comment);
                DebugLogger.Log("BotAutoResolve", $"Resolved bot thread {comment.Id}");
            }
            else
            {
                DebugLogger.Log("BotAutoResolve", $"Failed to resolve bot thread {comment.Id} — will retry next poll");
            }
        }

        // Auto-resolve waiting-for-reply threads from reviewers who approved AFTER we replied.
        // If the reviewer approved after seeing our reply, that's implicit acceptance.
        // If they approved before we replied, they haven't seen our response yet — don't auto-resolve.
        if (approvals != null && approvals.Count > 0)
        {
            var approvedWaiting = comments
                .Where(c => c.IsWaitingForReply && c.LastReplyAt.HasValue)
                .Select(c => (comment: c, approval: approvals.FirstOrDefault(
                    a => string.Equals(a.Author, c.Author, StringComparison.OrdinalIgnoreCase))))
                .Where(x => x.approval != null && x.comment.LastReplyAt!.Value <= x.approval.SubmittedAt)
                .Select(x => x.comment)
                .ToList();

            foreach (var comment in approvedWaiting)
            {
                DebugLogger.Log("ApprovalAutoResolve", $"Auto-resolving thread {comment.Id} (author: {comment.Author} approved after our reply)");
                var resolved = await ResolveThreadAsync(comment.Id);
                if (resolved)
                {
                    comments.Remove(comment);
                    DebugLogger.Log("ApprovalAutoResolve", $"Resolved thread {comment.Id}");
                }
                else
                {
                    DebugLogger.Log("ApprovalAutoResolve", $"Failed to resolve thread {comment.Id} — will retry next poll");
                }
            }
        }

        return comments;
    }

    /// <summary>
    /// Resolves a review thread via GraphQL mutation.
    /// Returns true if successfully resolved, false otherwise.
    /// Retries once on failure.
    /// </summary>
    public static async Task<bool> ResolveThreadAsync(string threadId)
    {
        var mutation = $"mutation {{ resolveReviewThread(input: {{threadId: \\\"{threadId}\\\"}}) {{ thread {{ isResolved }} }} }}";

        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var json = await RunGhAsync($"api graphql -f query=\"{mutation}\"");
                using var doc = JsonDocument.Parse(json);
                var isResolved = doc.RootElement
                    .GetProperty("data")
                    .GetProperty("resolveReviewThread")
                    .GetProperty("thread")
                    .GetProperty("isResolved")
                    .GetBoolean();

                if (isResolved)
                    return true;
            }
            catch
            {
                if (attempt == 1) return false;
                await Task.Delay(1000);
            }
        }

        return false;
    }

    /// <summary>
    /// Fetches the list of currently requested reviewers on a PR.
    /// Returns login names (e.g. ["reviewer1", "reviewer2"]).
    /// </summary>
    public static async Task<HashSet<string>?> FetchRequestedReviewersAsync(string owner, string repo, int prNumber)
    {
        try
        {
            var json = await RunGhAsync(
                $"api repos/{owner}/{repo}/pulls/{prNumber}/requested_reviewers --jq \"[.users[].login]\"");
            using var doc = JsonDocument.Parse(json);
            var reviewers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                var login = item.GetString();
                if (!string.IsNullOrEmpty(login))
                    reviewers.Add(login);
            }
            return reviewers;
        }
        catch (Exception ex)
        {
            DebugLogger.Log("FetchRequestedReviewers", $"Failed (non-critical): {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Fetches the hash of every commit on the PR (the API returns at most 250).
    /// Auto mode uses this to confirm a reported fix was actually pushed before resolving its thread.
    /// </summary>
    public static async Task<List<string>> FetchPrCommitHashesAsync(string owner, string repo, int prNumber)
    {
        var json = await RunGhAsync(
            $"api \"repos/{owner}/{repo}/pulls/{prNumber}/commits?per_page=100\" --paginate --slurp");

        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.EnumerateArray()
            .SelectMany(page => page.EnumerateArray())
            .Select(commit => commit.TryGetProperty("sha", out var sha) ? sha.GetString() ?? "" : "")
            .Where(sha => sha.Length > 0)
            .ToList();
    }

    /// <summary>
    /// Returns true if the issue exists and is an issue rather than a pull request.
    /// Auto mode uses this to confirm a follow-up issue before linking it in a reply.
    /// </summary>
    public static async Task<bool> IssueExistsAsync(string owner, string repo, int number)
    {
        try
        {
            var json = await RunGhAsync($"api repos/{owner}/{repo}/issues/{number}");
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            return root.TryGetProperty("number", out var n) && n.ValueKind == JsonValueKind.Number && n.GetInt32() == number &&
                !root.TryGetProperty("pull_request", out _);
        }
        catch (Exception ex)
        {
            DebugLogger.Log("IssueExists", $"{owner}/{repo}#{number} not confirmed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Checks whether the given branch requires all review conversations to be resolved before merging.
    /// Uses the repository rulesets API, which is accessible to anyone with read access.
    /// Returns false on API failure (permissions, older GH Enterprise, etc.).
    /// </summary>
    public static async Task<bool> FetchRequiresConversationResolutionAsync(string owner, string repo, string branch)
    {
        try
        {
            var json = await RunGhAsync($"api repos/{owner}/{repo}/rules/branches/{branch}");
            using var doc = JsonDocument.Parse(json);

            foreach (var rule in doc.RootElement.EnumerateArray())
            {
                if (rule.TryGetProperty("type", out var type) &&
                    type.GetString() == "pull_request" &&
                    rule.TryGetProperty("parameters", out var parameters) &&
                    parameters.TryGetProperty("required_review_thread_resolution", out var required) &&
                    required.ValueKind == JsonValueKind.True)
                {
                    DebugLogger.Log("BranchRules", $"Conversation resolution required for {owner}/{repo}:{branch}");
                    return true;
                }
            }

            return false;
        }
        catch (Exception ex)
        {
            DebugLogger.Log("BranchRules", $"Could not fetch rulesets for {owner}/{repo}:{branch}: {ex.Message} — defaulting to false");
            return false;
        }
    }

    /// <summary>
    /// Fetches all open PRs authored by or assigned to the given user.
    /// </summary>
    public static async Task<List<UserPrInfo>> FetchUserPrsAsync(string user)
    {
        var prs = new Dictionary<string, UserPrInfo>();

        // Fetch PRs authored by user
        try
        {
            var json = await RunGhAsync($"search prs --author={user} --state=open --json number,title,url,repository --limit 50");
            ParseSearchResults(json, prs);
        }
        catch (Exception ex) { DebugLogger.Error("FetchUserPrs", $"Failed to fetch authored PRs for {user}: {ex.Message}"); }

        // Fetch PRs assigned to user
        try
        {
            var json = await RunGhAsync($"search prs --assignee={user} --state=open --json number,title,url,repository --limit 50");
            ParseSearchResults(json, prs);
        }
        catch (Exception ex) { DebugLogger.Error("FetchUserPrs", $"Failed to fetch assigned PRs for {user}: {ex.Message}"); }

        return prs.Values.ToList();
    }

    /// <summary>
    /// Returns true if the given username is a CI/infrastructure bot that should be filtered.
    /// copilot-pull-request-reviewer[bot] is NOT a CI bot — treat it as human.
    /// </summary>
    public static bool IsCiBot(string username)
    {
        if (string.Equals(username, "copilot-pull-request-reviewer[bot]", StringComparison.OrdinalIgnoreCase))
            return false;

        return CiBots.Contains(username);
    }

    /// <summary>
    /// Returns true if the given username is a bot reviewer (e.g. copilot-pull-request-reviewer[bot]).
    /// Bot reviewers won't respond to replies, so "waiting for reply" threads from bots
    /// should be auto-resolved instead of waiting indefinitely.
    /// </summary>
    public static bool IsBotReviewer(string username)
    {
        return !string.IsNullOrEmpty(username) && username.EndsWith("[bot]", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Normalizes a GraphQL author login to include the [bot] suffix when the actor is a Bot.
    /// GraphQL returns bot logins without [bot] (e.g. "copilot-pull-request-reviewer"),
    /// while the REST API includes it (e.g. "copilot-pull-request-reviewer[bot]").
    /// This ensures consistent login format for IsBotReviewer/IsCiBot checks.
    /// </summary>
    internal static string NormalizeBotLogin(JsonElement authorElement)
    {
        // Guard against null/non-object author (e.g. deleted/ghost users)
        if (authorElement.ValueKind != JsonValueKind.Object)
            return "";

        if (!authorElement.TryGetProperty("login", out var loginProp))
            return "";

        var login = loginProp.GetString() ?? "";
        if (authorElement.TryGetProperty("__typename", out var tn) &&
            string.Equals(tn.GetString(), "Bot", StringComparison.OrdinalIgnoreCase) &&
            !login.EndsWith("[bot]", StringComparison.OrdinalIgnoreCase))
        {
            return login + "[bot]";
        }
        return login;
    }

    private static string ReadAuthorAssociation(JsonElement comment) =>
        comment.TryGetProperty("authorAssociation", out var association) && association.ValueKind == JsonValueKind.String
            ? association.GetString() ?? ""
            : "";

    private static bool IsUser(string login, string user) =>
        !string.IsNullOrEmpty(user) && string.Equals(login, user, StringComparison.OrdinalIgnoreCase);

    private static void ClassifyCheckRun(string status, string conclusion, CheckRunCounts counts)
    {
        if (status == "queued")
        {
            counts.Queued++;
        }
        else if (status == "in_progress")
        {
            counts.InProgress++;
        }
        else if (conclusion is "success" or "skipped" or "neutral")
        {
            counts.Passed++;
        }
        else if (conclusion is "failure" or "timed_out")
        {
            counts.Failed++;
        }
        else if (conclusion == "cancelled")
        {
            counts.Cancelled++;
        }
    }

    private static void ParseSearchResults(string json, Dictionary<string, UserPrInfo> prs)
    {
        using var doc = JsonDocument.Parse(json);
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            var url = item.GetProperty("url").GetString() ?? "";
            if (prs.ContainsKey(url)) continue;

            var repo = item.GetProperty("repository");
            var nameWithOwner = repo.GetProperty("nameWithOwner").GetString() ?? "";
            var parts = nameWithOwner.Split('/');
            if (parts.Length != 2) continue;

            prs[url] = new UserPrInfo
            {
                Owner = parts[0],
                Repo = parts[1],
                Number = item.GetProperty("number").GetInt32(),
                Title = item.GetProperty("title").GetString() ?? "",
                Url = url
            };
        }
    }

    private static async Task<string> RunGhAsync(string arguments, bool stripTokenEnv = false)
    {
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo
        {
            FileName = "gh",
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true, // isolate child from parent's MCP stdin pipe
            UseShellExecute = false,
            CreateNoWindow = true
        };
        process.StartInfo.Environment["GH_PROMPT_DISABLED"] = "1";
        process.StartInfo.Environment["GH_NO_UPDATE_NOTIFIER"] = "1";

        if (stripTokenEnv)
        {
            // The Copilot CLI host injects GITHUB_TOKEN (from GITHUB_COPILOT_GITHUB_TOKEN)
            // into MCP server child processes. This token authenticates as "Copilot" (the app),
            // not the actual user. Strip these so `gh` falls back to the user's keyring auth.
            var env = process.StartInfo.Environment;
            env.Remove("GITHUB_TOKEN");
            env.Remove("GH_TOKEN");
        }

        process.Start();
        process.StandardInput.Close(); // signal EOF so gh doesn't wait on stdin

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            var outputTask = process.StandardOutput.ReadToEndAsync(cts.Token);
            var errorTask = process.StandardError.ReadToEndAsync(cts.Token);
            await Task.WhenAll(outputTask, errorTask);
            await process.WaitForExitAsync(cts.Token);

            var output = outputTask.Result;
            var error = errorTask.Result;

            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException($"gh CLI failed (exit {process.ExitCode}): {error}");
            }

            return output.Trim();
        }
        catch (OperationCanceledException)
        {
            var label = arguments.Length > 60 ? arguments[..60] + "..." : arguments;
            DebugLogger.Error("RunGhAsync", $"TIMEOUT after 30s: gh {label} (pid {process.Id}, exited={process.HasExited})");
            try { process.Kill(); } catch { }
            throw new TimeoutException($"gh CLI timed out after 30s: gh {label}");
        }
    }
}
