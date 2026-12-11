// Licensed under the MIT License.

using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PrCopilot.Inbox;

internal sealed class InboxAutoReviewGitHub : IInboxAutoReviewGitHub
{
    internal delegate Task<InboxGitHubResponse> Sender(string host, string method, string path, string? body,
        CancellationToken cancellationToken);

    private const int MaxPages = 30;
    private static readonly string[] TokenVariables = ["GH_TOKEN", "GITHUB_TOKEN", "GH_ENTERPRISE_TOKEN", "GITHUB_ENTERPRISE_TOKEN", "GH_DEBUG"];
    private static readonly Regex Sha = new(@"\A[0-9a-f]{40}\z", RegexOptions.None, TimeSpan.FromSeconds(1));
    private readonly Sender _send;

    public InboxAutoReviewGitHub(Sender? send = null) => _send = send ?? GhAsync;

    private const string PullRequestQuery = """
        query AutoReviewPullRequest($owner: String!, $name: String!, $number: Int!) {
          viewer { login }
          repository(owner: $owner, name: $name) {
            pullRequest(number: $number) {
              number title state isDraft createdAt url headRefOid baseRefOid
              author { login __typename }
              reviewRequests(first: 100) {
                nodes {
                  requestedReviewer {
                    __typename
                    ... on User { login }
                    ... on Bot { login }
                    ... on Mannequin { login }
                    ... on Team { slug }
                  }
                }
              }
              reviews(first: 100, states: [APPROVED, CHANGES_REQUESTED, COMMENTED, DISMISSED]) { totalCount nodes { author { login __typename } } }
            }
          }
        }
        """;

    private const string DefaultBranchQuery = """
        query RuleDefaultBranch($owner: String!, $name: String!) {
          viewer { login }
          repository(owner: $owner, name: $name) { defaultBranchRef { target { oid } } }
        }
        """;

    private const string ReviewsQuery = """
        query AutoReviewReviews($owner: String!, $name: String!, $number: Int!, $after: String) {
          viewer { login }
          repository(owner: $owner, name: $name) {
            pullRequest(number: $number) {
              reviews(first: 100, after: $after) {
                nodes { id body state createdAt submittedAt updatedAt url author { login __typename } commit { oid } }
                pageInfo { hasNextPage endCursor }
              }
            }
          }
        }
        """;

    private const string ThreadsQuery = """
        query AutoReviewThreads($owner: String!, $name: String!, $number: Int!, $after: String) {
          viewer { login }
          repository(owner: $owner, name: $name) {
            pullRequest(number: $number) {
              reviewThreads(first: 50, after: $after) {
                nodes {
                  id isResolved isOutdated path line startLine originalLine originalStartLine
                  comments(first: 100) {
                    totalCount
                    nodes { id body createdAt updatedAt url author { login __typename } replyTo { id } }
                  }
                }
                pageInfo { hasNextPage endCursor }
              }
            }
          }
        }
        """;

    private const string CommentsQuery = """
        query AutoReviewComments($owner: String!, $name: String!, $number: Int!, $after: String) {
          viewer { login }
          repository(owner: $owner, name: $name) {
            pullRequest(number: $number) {
              comments(first: 100, after: $after) {
                nodes { id body createdAt updatedAt url author { login __typename } }
                pageInfo { hasNextPage endCursor }
              }
            }
          }
        }
        """;

    public async Task<InboxAutoReviewData.PullRequest> GetPullRequestAsync(InboxAccount account, string repository, int number,
        CancellationToken cancellationToken)
    {
        var data = await GraphAsync(account, PullRequestQuery, repository, number, paged: false, null, cancellationToken);
        var pull = Get(Get(data, "repository"), "pullRequest");
        if (pull.ValueKind != JsonValueKind.Object || Int(pull, "number") != number)
            throw new InboxGitHubException($"{repository}#{number} is not an accessible pull request.");
        return new InboxAutoReviewData.PullRequest
        {
            Viewer = Str(Get(data, "viewer"), "login")!,
            Number = number,
            Title = Str(pull, "title") ?? throw Incomplete("title"),
            State = Str(pull, "state") ?? throw Incomplete("state"),
            IsDraft = Get(pull, "isDraft").ValueKind == JsonValueKind.True,
            CreatedAt = Date(pull, "createdAt") ?? throw Incomplete("createdAt"),
            HeadSha = Str(pull, "headRefOid") ?? throw Incomplete("headRefOid"),
            BaseSha = Str(pull, "baseRefOid") ?? throw Incomplete("baseRefOid"),
            Url = Str(pull, "url") ?? throw Incomplete("url"),
            Author = Actor(Get(pull, "author")),
            PendingReviewers = Nodes(Get(pull, "reviewRequests")).Select(node => Get(node, "requestedReviewer"))
                .Where(reviewer => reviewer.ValueKind == JsonValueKind.Object)
                .Select(reviewer => new InboxAutoReviewData.Actor(Str(reviewer, "login") ?? Str(reviewer, "slug") ?? "",
                    Str(reviewer, "__typename") ?? ""))
                .ToList(),
            Reviewers = Nodes(Get(pull, "reviews")).Select(node => Actor(Get(node, "author"))).ToList(),
            ReviewsTruncated = Int(Get(pull, "reviews"), "totalCount") > Nodes(Get(pull, "reviews")).Count
        };
    }

    public async Task<IReadOnlyList<InboxAutoReviewData.WorkflowRun>> GetWorkflowRunsAsync(InboxAccount account,
        string repository, string headSha, CancellationToken cancellationToken)
    {
        InboxGitHubEndpoint.RepositoryParts(repository);
        if (!Sha.IsMatch(headSha))
            throw new ArgumentException("A 40-character commit SHA is required.", nameof(headSha));
        var response = await SendAsync(account.Host, "GET", $"/repos/{repository}/actions/runs?head_sha={headSha}&per_page=100",
            null, cancellationToken);
        using var document = Parse(response);
        return Get(document.RootElement, "workflow_runs").EnumerateArray()
            .Select(run => new InboxAutoReviewData.WorkflowRun(Str(run, "name") ?? "", Str(run, "status") ?? "",
                Str(run, "conclusion"), Str(run, "html_url") ?? ""))
            .ToList();
    }

    public async Task<IReadOnlyList<InboxAutoReviewData.SearchHit>> SearchOpenPullRequestsAsync(InboxAccount account,
        string repository, string author, CancellationToken cancellationToken)
    {
        InboxGitHubEndpoint.RepositoryParts(repository);
        var query = Uri.EscapeDataString($"repo:{repository} is:pr is:open author:app/{InboxRule.Normalize(author)}");
        List<InboxAutoReviewData.SearchHit> hits = [];
        // The search API returns at most 1000 results, ten pages of 100.
        for (var page = 1; page <= 10; page++)
        {
            var response = await SendAsync(account.Host, "GET",
                $"/search/issues?q={query}&per_page=100&page={page.ToString(CultureInfo.InvariantCulture)}", null, cancellationToken);
            using var document = Parse(response);
            var items = Get(document.RootElement, "items");
            if (items.ValueKind != JsonValueKind.Array)
                throw new InboxGitHubException("GitHub search returned no item list.");
            foreach (var item in items.EnumerateArray())
            {
                hits.Add(new InboxAutoReviewData.SearchHit(Int(item, "number") ?? throw Incomplete("number"),
                    Str(item, "title") ?? "", Str(Get(item, "user"), "login") ?? "", Get(item, "draft").ValueKind == JsonValueKind.True,
                    Date(item, "created_at") ?? throw Incomplete("created_at"), Str(item, "html_url") ?? ""));
            }
            if (items.GetArrayLength() < 100)
                break;
        }
        return hits;
    }

    public async Task<InboxAutoReviewData.Conversation> GetConversationAsync(InboxAccount account, string repository, int number,
        CancellationToken cancellationToken)
    {
        List<InboxAutoReviewData.Entry> entries = [];
        List<string> notes = [];
        foreach (var review in await GraphPagesAsync(account, ReviewsQuery, repository, number, "reviews", cancellationToken))
        {
            var state = Str(review, "state");
            if (state == "PENDING")
                continue;
            entries.Add(Entry(review, "review") with
            {
                CreatedAt = Date(review, "submittedAt") ?? Date(review, "createdAt") ?? throw Incomplete("submittedAt"),
                ReviewState = state,
                CommitSha = Str(Get(review, "commit"), "oid")
            });
        }
        foreach (var thread in await GraphPagesAsync(account, ThreadsQuery, repository, number, "reviewThreads", cancellationToken))
        {
            var comments = Get(thread, "comments");
            var nodes = Nodes(comments);
            if (Int(comments, "totalCount") > nodes.Count)
                notes.Add($"Thread {Str(thread, "id")} on {Str(thread, "path")} has more than {nodes.Count} comments; later replies are omitted.");
            foreach (var comment in nodes)
            {
                entries.Add(Entry(comment, "review_comment") with
                {
                    ThreadId = Str(thread, "id"),
                    Path = Str(thread, "path"),
                    Line = Int(thread, "line") ?? Int(thread, "originalLine"),
                    StartLine = Int(thread, "startLine") ?? Int(thread, "originalStartLine"),
                    IsResolved = Get(thread, "isResolved").ValueKind == JsonValueKind.True,
                    IsOutdated = Get(thread, "isOutdated").ValueKind == JsonValueKind.True,
                    ReplyTo = Str(Get(comment, "replyTo"), "id")
                });
            }
        }
        foreach (var comment in await GraphPagesAsync(account, CommentsQuery, repository, number, "comments", cancellationToken))
            entries.Add(Entry(comment, "issue_comment"));
        return InboxAutoReviewData.Conversation.Create(entries, notes);
    }

    public async Task<IReadOnlyList<InboxAutoReviewData.ChangedFile>> GetFilesAsync(InboxAccount account, string repository,
        int number, CancellationToken cancellationToken)
    {
        InboxGitHubEndpoint.RepositoryParts(repository);
        return (await RestPagesAsync(account.Host, $"/repos/{repository}/pulls/{Number(number)}/files?per_page=100", cancellationToken))
            .Select(file => new InboxAutoReviewData.ChangedFile(Str(file, "filename") ?? throw Incomplete("filename"),
                Str(file, "status") ?? "", Str(file, "patch"), Str(file, "sha"), Str(file, "previous_filename")))
            .ToList();
    }

    public async Task<string> GetDefaultBranchHeadAsync(InboxAccount account, string repository, CancellationToken cancellationToken)
    {
        var parts = InboxGitHubEndpoint.RepositoryParts(repository);
        var data = await GraphBodyAsync(account, JsonSerializer.Serialize(new
        {
            query = DefaultBranchQuery,
            variables = new { owner = parts[0], name = parts[1] }
        }), cancellationToken);
        var oid = Str(Get(Get(Get(data, "repository"), "defaultBranchRef"), "target"), "oid");
        return oid != null && Sha.IsMatch(oid) ? oid : throw Incomplete("defaultBranchRef");
    }

    public async Task<IReadOnlyDictionary<string, string?>> GetBlobShasAsync(InboxAccount account, string repository, string commit,
        IReadOnlyCollection<string> paths, CancellationToken cancellationToken)
    {
        var parts = InboxGitHubEndpoint.RepositoryParts(repository);
        if (!Sha.IsMatch(commit))
            throw new ArgumentException("A full commit SHA is required.", nameof(commit));
        Dictionary<string, string?> blobs = new(StringComparer.Ordinal);
        foreach (var chunk in paths.Distinct(StringComparer.Ordinal).Chunk(50))
        {
            var declarations = string.Concat(chunk.Select((_, i) => $", $p{i}: String!"));
            var aliases = string.Concat(chunk.Select((_, i) => $" f{i}: object(expression: $p{i}) {{ ... on Blob {{ oid }} }}"));
            Dictionary<string, string> variables = new() { ["owner"] = parts[0], ["name"] = parts[1] };
            for (var i = 0; i < chunk.Length; i++)
                variables[$"p{i}"] = $"{commit}:{chunk[i]}";
            var data = await GraphBodyAsync(account, JsonSerializer.Serialize(new
            {
                query = $"query RuleBlobs($owner: String!, $name: String!{declarations}) {{ viewer {{ login }} " +
                    $"repository(owner: $owner, name: $name) {{{aliases} }} }}",
                variables
            }), cancellationToken);
            var found = Get(data, "repository");
            for (var i = 0; i < chunk.Length; i++)
                blobs[chunk[i]] = Str(Get(found, $"f{i}"), "oid");
        }
        return blobs;
    }

    public async Task<InboxAutoReviewData.PostedReview> PostReviewAsync(InboxAccount account, string repository, int number,
        InboxAutoReviewData.ReviewPost review, CancellationToken cancellationToken)
    {
        InboxGitHubEndpoint.RepositoryParts(repository);
        if (!Sha.IsMatch(review.CommitId))
            throw new ArgumentException("A 40-character commit SHA is required.", nameof(review));
        var body = JsonSerializer.Serialize(new
        {
            commit_id = review.CommitId,
            @event = "COMMENT",
            body = review.Body,
            comments = review.Comments.Select(comment => comment.StartLine is { } start && start < comment.Line
                ? (object)new
                {
                    path = comment.Path,
                    line = comment.Line,
                    side = "RIGHT",
                    start_line = start,
                    start_side = "RIGHT",
                    body = comment.Body
                }
                : new { path = comment.Path, line = comment.Line, side = "RIGHT", body = comment.Body })
        });
        var response = await SendAsync(account.Host, "POST", $"/repos/{repository}/pulls/{Number(number)}/reviews", body,
            cancellationToken);
        using var document = Parse(response);
        return PostedReview(document.RootElement);
    }

    public async Task<InboxAutoReviewData.PostedReview?> FindReviewAsync(InboxAccount account, string repository, int number,
        string marker, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(marker);
        InboxGitHubEndpoint.RepositoryParts(repository);
        return (await RestPagesAsync(account.Host, $"/repos/{repository}/pulls/{Number(number)}/reviews?per_page=100", cancellationToken))
            .Select(PostedReview)
            .LastOrDefault(review => review.Body.Contains(marker, StringComparison.Ordinal) &&
                string.Equals(review.Author, account.Login, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<IReadOnlyList<InboxAutoReviewData.PostedComment>> GetReviewCommentsAsync(InboxAccount account,
        string repository, int number, long reviewId, CancellationToken cancellationToken)
    {
        InboxGitHubEndpoint.RepositoryParts(repository);
        // The per-review comments endpoint omits line fields, so filter the pull request's comments by review instead.
        return (await RestPagesAsync(account.Host, $"/repos/{repository}/pulls/{Number(number)}/comments?per_page=100", cancellationToken))
            .Where(comment => Long(comment, "pull_request_review_id") == reviewId)
            .Select(comment => new InboxAutoReviewData.PostedComment(Long(comment, "id") ?? 0, reviewId, Str(comment, "path") ?? "",
                Int(comment, "line"), Int(comment, "start_line"), Str(comment, "body") ?? "", Str(comment, "html_url") ?? ""))
            .ToList();
    }

    private async Task<JsonElement> GraphAsync(InboxAccount account, string query, string repository, int number, bool paged,
        string? after, CancellationToken cancellationToken)
    {
        var parts = InboxGitHubEndpoint.RepositoryParts(repository);
        ArgumentOutOfRangeException.ThrowIfLessThan(number, 1);
        // GitHub rejects variables an operation does not declare.
        var body = paged
            ? JsonSerializer.Serialize(new { query, variables = new { owner = parts[0], name = parts[1], number, after } })
            : JsonSerializer.Serialize(new { query, variables = new { owner = parts[0], name = parts[1], number } });
        return await GraphBodyAsync(account, body, cancellationToken);
    }

    private async Task<JsonElement> GraphBodyAsync(InboxAccount account, string body, CancellationToken cancellationToken)
    {
        var response = await SendAsync(account.Host, "POST", "graphql", body, cancellationToken);
        using var document = Parse(response);
        var root = document.RootElement;
        if (Get(root, "errors") is { ValueKind: JsonValueKind.Array } errors && errors.GetArrayLength() > 0)
            throw new InboxGitHubException($"GitHub GraphQL reported errors: {Clip(errors.GetRawText(), 500)}");
        var data = Get(root, "data");
        if (data.ValueKind != JsonValueKind.Object)
            throw new InboxGitHubException("GitHub GraphQL returned no data.");
        if (!string.Equals(Str(Get(data, "viewer"), "login"), account.Login, StringComparison.OrdinalIgnoreCase))
            throw new InboxGitHubException("The selected gh account changed. Restart the inbox with the intended host and user.");
        return data.Clone();
    }

    private async Task<List<JsonElement>> GraphPagesAsync(InboxAccount account, string query, string repository, int number,
        string connection, CancellationToken cancellationToken)
    {
        List<JsonElement> nodes = [];
        string? after = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var data = await GraphAsync(account, query, repository, number, paged: true, after, cancellationToken);
            var list = Get(Get(Get(data, "repository"), "pullRequest"), connection);
            if (list.ValueKind != JsonValueKind.Object)
                throw new InboxGitHubException($"GitHub returned no {connection} for {repository}#{number}.");
            nodes.AddRange(Nodes(list));
            var info = Get(list, "pageInfo");
            if (Get(info, "hasNextPage").ValueKind != JsonValueKind.True)
                return nodes;
            after = Str(info, "endCursor") ?? throw Incomplete("endCursor");
        }
        throw new InboxGitHubException($"The {connection} listing exceeded {MaxPages} pages.");
    }

    private async Task<List<JsonElement>> RestPagesAsync(string host, string firstPath, CancellationToken cancellationToken)
    {
        List<JsonElement> results = [];
        var path = firstPath;
        for (var page = 0; page < MaxPages; page++)
        {
            var response = await SendAsync(host, "GET", path, null, cancellationToken);
            using (var document = Parse(response))
            {
                if (document.RootElement.ValueKind != JsonValueKind.Array)
                    throw new InboxGitHubException("GitHub returned an incomplete REST collection.");
                results.AddRange(document.RootElement.EnumerateArray().Select(element => element.Clone()));
            }
            var next = InboxGitHubEndpoint.NextPage(response, host, path);
            if (next == null)
                return results;
            path = next;
        }
        throw new InboxGitHubException($"The REST listing exceeded {MaxPages} pages.");
    }

    private async Task<InboxGitHubResponse> SendAsync(string host, string method, string path, string? body,
        CancellationToken cancellationToken)
    {
        var response = await _send(host, method, path, body, cancellationToken);
        if (response.StatusCode is < 200 or >= 300)
            throw new InboxGitHubException($"GitHub {method} {path.Split('?')[0]} failed with HTTP {response.StatusCode}: " +
                Clip(response.Body, 500), response.StatusCode, isRateLimit: response.StatusCode == 429 ||
                (response.StatusCode == 403 && response.Body.Contains("rate limit", StringComparison.OrdinalIgnoreCase)));
        return response;
    }

    private static async Task<InboxGitHubResponse> GhAsync(string host, string method, string path, string? body,
        CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo("gh")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in new[]
        {
            "api", "--hostname", host, "--method", method, "--include",
            "--header", "Accept: application/vnd.github+json", "--header", "X-GitHub-Api-Version: 2022-11-28"
        })
            start.ArgumentList.Add(argument);
        if (body != null)
        {
            start.ArgumentList.Add("--input");
            start.ArgumentList.Add("-");
        }
        start.ArgumentList.Add("--");
        start.ArgumentList.Add(path);
        // Copilot's injected tokens identify its app, not the user's gh keyring account the review must be posted as.
        foreach (var key in start.Environment.Keys.Where(key => TokenVariables.Contains(key, StringComparer.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(key);
        start.Environment["GH_HOST"] = host;
        start.Environment["GH_PROMPT_DISABLED"] = "1";
        start.Environment["GH_NO_UPDATE_NOTIFIER"] = "1";
        start.Environment["GH_PAGER"] = "";
        start.Environment["NO_COLOR"] = "1";

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        using var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start())
                throw new InboxGitHubException("Unable to start the GitHub CLI.");
        }
        catch (Win32Exception ex)
        {
            throw new InboxGitHubException("Unable to start gh. Install and authenticate the GitHub CLI.", innerException: ex);
        }
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
            var error = process.StandardError.ReadToEndAsync(deadline.Token);
            if (body != null)
                await process.StandardInput.WriteAsync(body.AsMemory(), deadline.Token);
            process.StandardInput.Close();
            await Task.WhenAll(output, error, process.WaitForExitAsync(deadline.Token));
            return InboxGitHubCliTransport.ParseResponse(await output, process.ExitCode);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InboxGitHubException($"GitHub {method} {path.Split('?')[0]} timed out.");
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    private static InboxAutoReviewData.Entry Entry(JsonElement node, string kind)
    {
        var author = Actor(Get(node, "author"));
        var created = Date(node, "createdAt") ?? throw Incomplete("createdAt");
        return new InboxAutoReviewData.Entry
        {
            Id = Str(node, "id") ?? throw Incomplete("id"),
            Kind = kind,
            Author = author.Login,
            AuthorType = author.Type,
            Body = Str(node, "body") ?? "",
            Url = Str(node, "url") ?? "",
            CreatedAt = created,
            UpdatedAt = Date(node, "updatedAt") ?? created
        };
    }

    private static InboxAutoReviewData.PostedReview PostedReview(JsonElement review) => new(
        Long(review, "id") ?? throw Incomplete("id"), Str(review, "html_url") ?? "", Str(review, "body") ?? "",
        Str(review, "state") ?? "", Str(review, "commit_id"), Str(Get(review, "user"), "login"));

    private static InboxAutoReviewData.Actor Actor(JsonElement actor) =>
        new(Str(actor, "login") ?? "", Str(actor, "__typename") ?? Str(actor, "type") ?? "");

    private static List<JsonElement> Nodes(JsonElement connection) =>
        Get(connection, "nodes") is { ValueKind: JsonValueKind.Array } nodes
            ? nodes.EnumerateArray().Where(node => node.ValueKind == JsonValueKind.Object).Select(node => node.Clone()).ToList()
            : [];

    private static JsonDocument Parse(InboxGitHubResponse response)
    {
        try { return JsonDocument.Parse(response.Body); }
        catch (JsonException ex) { throw new InboxGitHubException("GitHub returned malformed JSON.", innerException: ex); }
    }

    private static JsonElement Get(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    private static string? Str(JsonElement element, string name) =>
        Get(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static int? Int(JsonElement element, string name) =>
        Get(element, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) ? number : null;

    private static long? Long(JsonElement element, string name) =>
        Get(element, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var number) ? number : null;

    private static DateTimeOffset? Date(JsonElement element, string name) =>
        Str(element, name) is { } text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
            ? date : null;

    private static string Number(int number) => number.ToString(CultureInfo.InvariantCulture);

    private static string Clip(string text, int length) => text.Length <= length ? text : text[..length] + "…";

    private static InboxGitHubException Incomplete(string field) => new($"GitHub omitted the {field} field.");
}
