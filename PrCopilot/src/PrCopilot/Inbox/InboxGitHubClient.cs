// Licensed under the MIT License.

using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;

namespace PrCopilot.Inbox;

internal sealed class InboxGitHubClient : IInboxGitHubClient
{
    private static readonly JsonSerializerOptions RestJson = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private static readonly JsonSerializerOptions GraphJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly TimeSpan TeamMembershipLifetime = TimeSpan.FromHours(1);
    private readonly IInboxGitHubTransport _transport;
    private readonly TimeProvider _clock;
    private readonly int _maxPages;
    private readonly SemaphoreSlim _requests = new(1, 1);
    private readonly SemaphoreSlim _teamsGate = new(1, 1);
    private (string Host, DateTimeOffset ReadAt, InboxTeamMembership Membership)? _teams;
    private DateTimeOffset? _retryAt;
    private bool _retryIsRateLimit;
    private int? _retryStatusCode;
    private IReadOnlyDictionary<string, string> _rateLimitHeaders = new ReadOnlyDictionary<string, string>(new Dictionary<string, string>());

    public InboxGitHubClient(IInboxGitHubTransport? transport = null, TimeProvider? clock = null, int maxPages = 1000)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPages, 1);
        _transport = transport ?? new InboxGitHubCliTransport();
        _clock = clock ?? TimeProvider.System;
        _maxPages = maxPages;
    }

    public IReadOnlyDictionary<string, string> LastRateLimitHeaders => Volatile.Read(ref _rateLimitHeaders);

    public async Task<InboxAccount> GetAccountAsync(string host, CancellationToken cancellationToken)
    {
        host = InboxGitHubEndpoint.ValidateHost(host);
        var response = await SendAsync(InboxGitHubRequest.Get(host, "/user"), cancellationToken);
        var user = Deserialize<InboxGitHubViewer>(response.Body, RestJson);
        if (user.Id is null or <= 0 || string.IsNullOrWhiteSpace(user.Login) || user.Type != "User")
            throw new InboxGitHubException("gh did not identify an authenticated user account. Check the selected host's keyring login.");
        var account = new InboxAccount(host, user.Id.Value.ToString(CultureInfo.InvariantCulture), user.Login);
        InboxGitHubEndpoint.ValidateAccount(account);
        return account;
    }

    public async Task<InboxNotificationPage> GetNotificationsAsync(InboxAccount account, DateTimeOffset? since,
        string? pageUrl, string? lastModified, CancellationToken cancellationToken)
    {
        InboxGitHubEndpoint.ValidateAccount(account);
        var firstPath = "/notifications?all=true&participating=false&per_page=50";
        if (since != null)
            firstPath += "&since=" + Uri.EscapeDataString(since.Value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
        var path = firstPath;
        if (pageUrl != null)
        {
            path = InboxGitHubEndpoint.ApiPath(account.Host, pageUrl);
            InboxGitHubEndpoint.ValidatePage(firstPath, path);
        }
        VerifyAccount(account, await GetAccountAsync(account.Host, cancellationToken));
        var modified = InboxGitHubValidator.Header(account, path, lastModified);
        var response = await SendAsync(InboxGitHubRequest.Get(account.Host, path, modified), cancellationToken, allowNotModified: true);
        if (response.StatusCode == 304 && (modified == null || !string.IsNullOrWhiteSpace(response.Body)))
            throw new InboxGitHubException("GitHub returned an unsolicited or malformed 304 response.", 304);
        var pollInterval = IntegerHeader(response, "X-Poll-Interval") ?? 60;
        if (pollInterval < 1 || pollInterval > int.MaxValue)
            throw new InboxGitHubException("GitHub returned an invalid X-Poll-Interval header.");
        var next = InboxGitHubEndpoint.NextPage(response, account.Host, path);
        var httpDate = response.Header("Last-Modified") ?? (response.StatusCode == 304 ? modified : null);
        List<InboxNotification> items = [];
        if (response.StatusCode != 304)
        {
            var records = Deserialize<List<InboxGitHubNotificationRecord?>>(response.Body, RestJson);
            HashSet<string> ids = new(StringComparer.Ordinal);
            foreach (var record in records)
            {
                if (record?.Subject?.Type == null)
                    throw new InboxGitHubException("A notification is missing its subject type.");
                if (record.Subject.Type is not ("PullRequest" or "Issue"))
                    continue;
                if (string.IsNullOrWhiteSpace(record.Id) || !ids.Add(record.Id) ||
                    string.IsNullOrWhiteSpace(record.Repository?.FullName) || string.IsNullOrWhiteSpace(record.Subject.Url) ||
                    string.IsNullOrWhiteSpace(record.Reason) || record.UpdatedAt == null || record.Unread == null)
                    throw new InboxGitHubException("A notification page is incomplete or contains duplicate threads.");
                var notification = new InboxNotification
                {
                    ThreadId = record.Id,
                    Repository = record.Repository.FullName,
                    SubjectApiUrl = record.Subject.Url,
                    SubjectType = record.Subject.Type,
                    UpdatedAt = record.UpdatedAt.Value,
                    Reason = record.Reason,
                    Unread = record.Unread.Value
                };
                InboxGitHubEndpoint.SubjectNumber(account.Host, notification);
                items.Add(notification);
            }
        }
        return new InboxNotificationPage
        {
            Items = items,
            NextPageUrl = next == null ? null : InboxGitHubEndpoint.ApiRoot(account.Host) + next,
            LastModified = httpDate == null ? null : InboxGitHubValidator.Create(account, path, httpDate),
            RateLimitHeaders = RateHeaders(response),
            PollIntervalSeconds = (int)pollInterval,
            NotModified = response.StatusCode == 304
        };
    }

    public Task<InboxEvidence> GetEvidenceAsync(InboxAccount account, InboxNotification notification,
        CancellationToken cancellationToken)
    {
        InboxGitHubEndpoint.ValidateAccount(account);
        var number = InboxGitHubEndpoint.SubjectNumber(account.Host, notification);
        return ReadEvidenceAsync(account, notification.Repository, number, notification.SubjectType == "PullRequest",
            null, cancellationToken);
    }

    public Task<InboxEvidence> RefreshEvidenceAsync(InboxAccount account, InboxEvidence previous,
        CancellationToken cancellationToken)
    {
        InboxGitHubEndpoint.ValidateAccount(account);
        InboxGitHubEndpoint.RepositoryParts(previous.Repository);
        ArgumentOutOfRangeException.ThrowIfLessThan(previous.Number, 1);
        ArgumentException.ThrowIfNullOrWhiteSpace(previous.Id);
        InboxGitHubEndpoint.ValidateWebUrl(account.Host, previous.Url, previous.Repository, previous.Number, previous.IsPullRequest);
        return ReadEvidenceAsync(account, previous.Repository, previous.Number, previous.IsPullRequest, previous, cancellationToken);
    }

    public Task<InboxEvidence> GetPullRequestEvidenceAsync(InboxAccount account, string repository, int number,
        CancellationToken cancellationToken)
    {
        InboxGitHubEndpoint.ValidateAccount(account);
        InboxGitHubEndpoint.RepositoryParts(repository);
        ArgumentOutOfRangeException.ThrowIfLessThan(number, 1);
        return ReadEvidenceAsync(account, repository, number, true, null, cancellationToken);
    }

    private static T Deserialize<T>(string json, JsonSerializerOptions options)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, options)
                ?? throw new InboxGitHubException("GitHub returned null instead of the requested data.");
        }
        catch (JsonException ex)
        {
            throw new InboxGitHubException("GitHub returned malformed or incompatible JSON; the response is incomplete.", innerException: ex);
        }
    }

    private static void VerifyAccount(InboxAccount expected, InboxAccount actual)
    {
        if (!expected.Host.Equals(actual.Host, StringComparison.OrdinalIgnoreCase) || expected.Id != actual.Id ||
            !expected.Login.Equals(actual.Login, StringComparison.OrdinalIgnoreCase))
            throw new InboxGitHubException("The selected gh account changed. Restart the inbox with the intended host and user.");
    }

    private async Task<InboxEvidence> ReadEvidenceAsync(InboxAccount account, string repository, int number,
        bool isPullRequest, InboxEvidence? previous, CancellationToken cancellationToken)
    {
        var subject = await GraphAsync(account, InboxGitHubQuery.Subject, repository, number, null, cancellationToken);
        if (subject.TypeName != (isPullRequest ? "PullRequest" : "Issue") || subject.Number != number ||
            string.IsNullOrWhiteSpace(subject.Id) || subject.Title == null || subject.Body == null ||
            string.IsNullOrWhiteSpace(subject.Url) || subject.State is not ("OPEN" or "CLOSED" or "MERGED") ||
            subject.UpdatedAt == null || subject.CreatedAt == null ||
            (isPullRequest && (string.IsNullOrWhiteSpace(subject.HeadRefOid) || subject.Merged == null)))
            throw new InboxGitHubException("The subject metadata is incomplete or inconsistent with the notification.");
        if (previous != null && previous.Id != subject.Id)
            throw new InboxGitHubException("Refreshing the tracked item returned a different subject identity.");
        InboxGitHubEndpoint.ValidateWebUrl(account.Host, subject.Url, repository, number, isPullRequest);
        var evidence = new InboxEvidence
        {
            Id = subject.Id,
            Repository = repository,
            Number = number,
            IsPullRequest = isPullRequest,
            Author = subject.Author?.Login ?? "",
            Title = subject.Title,
            Body = subject.Body,
            Url = subject.Url,
            UpdatedAt = subject.UpdatedAt.Value,
            State = subject.Merged == true ? "merged" : subject.State.ToLowerInvariant(),
            HeadSha = subject.HeadRefOid
        };
        var builder = new InboxGitHubEvidenceBuilder(account, evidence, subject.CreatedAt.Value);
        builder.AddEditedContent(subject.Id, subject.Body, subject.Url, subject.Author, subject.Editor, subject.CreatedAt, subject.LastEditedAt);
        var comments = await GraphPagesAsync(account, InboxGitHubQuery.Comments, evidence,
            item => item.Comments, cancellationToken);
        foreach (var comment in comments)
            builder.AddEditedContent(comment.Id, comment.Body, comment.Url, comment.Author, comment.Editor, comment.CreatedAt, comment.LastEditedAt);

        List<InboxGitHubReview> reviews = [];
        List<InboxGitHubTimelineEvent> timeline = [];
        List<InboxGitHubReviewRequest> requests = [];
        if (isPullRequest)
        {
            reviews = await GraphPagesAsync(account, InboxGitHubQuery.Reviews, evidence, item => item.Reviews, cancellationToken);
            foreach (var review in reviews)
                builder.AddReview(review);
            timeline = await GraphPagesAsync(account, InboxGitHubQuery.Timeline, evidence, item => item.TimelineItems, cancellationToken);
            var reviewComments = await RestPagesAsync<InboxGitHubRestComment>(account.Host,
                $"/repos/{repository}/pulls/{number.ToString(CultureInfo.InvariantCulture)}/comments?per_page=100", cancellationToken);
            await AddReviewCommentsAsync(account, reviewComments, builder, cancellationToken);
            requests = await GraphPagesAsync(account, InboxGitHubQuery.ReviewRequests, evidence,
                item => item.ReviewRequests, cancellationToken);
        }
        var membership = InboxTeamMembership.Unread;
        if (builder.HasTeamMentions || timeline.Any(entry => entry.RequestedReviewer?.TypeName == "Team") ||
            requests.Any(request => request.RequestedReviewer?.TypeName == "Team"))
        {
            membership = await ReadTeamsAsync(account.Host, cancellationToken);
            if (membership.Problem != null)
                builder.Incomplete(membership.Problem);
        }
        return builder.Build(reviews, timeline, requests, membership, previous);
    }

    private async Task AddReviewCommentsAsync(InboxAccount account, IReadOnlyList<InboxGitHubRestComment> comments,
        InboxGitHubEvidenceBuilder builder, CancellationToken cancellationToken)
    {
        HashSet<string> seen = new(StringComparer.Ordinal);
        List<string> sourceIds = [];
        foreach (var comment in comments)
        {
            if (string.IsNullOrWhiteSpace(comment.NodeId) || !seen.Add(comment.NodeId) ||
                comment.CreatedAt == null || comment.UpdatedAt == null || comment.UpdatedAt < comment.CreatedAt)
                throw new InboxGitHubException("A review-comment page has missing timestamps or duplicate source IDs.");
            sourceIds.Add(comment.NodeId);
        }
        foreach (var ids in sourceIds.Chunk(100))
        {
            var response = await SendAsync(InboxGitHubRequest.ReviewCommentEdits(account.Host, ids), cancellationToken);
            var data = ReadGraphData(account, response);
            var expected = ids.ToHashSet(StringComparer.Ordinal);
            if (data.Nodes == null || data.Nodes.Count != ids.Length)
                throw new InboxGitHubException("GitHub returned incomplete review-comment data.");
            foreach (var comment in data.Nodes)
            {
                if (comment?.Id == null || comment.TypeName != "PullRequestReviewComment" || !expected.Remove(comment.Id))
                    throw new InboxGitHubException("A review comment is unavailable or has changed identity.");
                builder.AddEditedContent(comment.Id, comment.Body, comment.Url, comment.Author, comment.Editor,
                    comment.CreatedAt, comment.LastEditedAt);
            }
        }
    }

    private async Task<InboxGitHubSubject> GraphAsync(InboxAccount account, InboxGitHubQuery query,
        string repository, int number, string? after, CancellationToken cancellationToken)
    {
        var response = await SendAsync(InboxGitHubRequest.Graph(account.Host, query, repository, number, after), cancellationToken);
        var result = ReadGraphData(account, response);
        if (result.Repository?.Subject == null ||
            !string.Equals(result.Repository.NameWithOwner, repository, StringComparison.OrdinalIgnoreCase))
            throw new InboxGitHubException("The repository or subject is unavailable, inaccessible, or has changed identity.");
        return result.Repository.Subject;
    }

    private static InboxGitHubGraphData ReadGraphData(InboxAccount account, InboxGitHubResponse response)
    {
        using var document = Deserialize<JsonDocument>(response.Body, GraphJson);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new InboxGitHubException("GitHub GraphQL returned an invalid response envelope.");
        if (!document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            throw new InboxGitHubException("GitHub GraphQL did not return complete data.");
        var result = Deserialize<InboxGitHubGraphData>(data.GetRawText(), GraphJson);
        var viewer = result.Viewer;
        if (viewer?.DatabaseId == null || string.IsNullOrWhiteSpace(viewer.Login))
            throw new InboxGitHubException("GitHub GraphQL did not identify the authenticated account.");
        VerifyAccount(account, new(account.Host, viewer.DatabaseId.Value.ToString(CultureInfo.InvariantCulture), viewer.Login));
        return result;
    }

    private async Task<List<T>> GraphPagesAsync<T>(InboxAccount account, InboxGitHubQuery query,
        InboxEvidence evidence, Func<InboxGitHubSubject, InboxGitHubConnection<T>?> connection,
        CancellationToken cancellationToken) where T : class
    {
        List<T> results = [];
        HashSet<string> cursors = new(StringComparer.Ordinal);
        string? after = null;
        for (var page = 0; page < _maxPages; page++)
        {
            var subject = await GraphAsync(account, query, evidence.Repository, evidence.Number, after, cancellationToken);
            var data = connection(subject);
            if (subject.Id != evidence.Id || data?.Nodes == null || data.PageInfo?.HasNextPage == null ||
                data.Nodes.Any(node => node == null))
                throw new InboxGitHubException($"GitHub returned incomplete {query} pagination data.");
            foreach (var node in data.Nodes)
                results.Add(node!);
            var cursor = data.PageInfo.EndCursor;
            if ((data.Nodes.Count > 0 || data.PageInfo.HasNextPage.Value) && string.IsNullOrWhiteSpace(cursor))
                throw new InboxGitHubException($"GitHub omitted the {query} end cursor.");
            if (cursor != null && !cursors.Add(cursor))
                throw new InboxGitHubException($"GitHub repeated the {query} pagination cursor.");
            if (!data.PageInfo.HasNextPage.Value)
                return results;
            after = cursor;
        }
        throw new InboxGitHubException($"The {query} request exceeded the explicit {_maxPages}-page safety budget; evidence is incomplete.");
    }

    private async Task<List<T>> RestPagesAsync<T>(string host, string firstPath, CancellationToken cancellationToken,
        Action<InboxGitHubResponse>? inspect = null) where T : class
    {
        List<T> results = [];
        var path = firstPath;
        for (var page = 0; page < _maxPages; page++)
        {
            var response = await SendAsync(InboxGitHubRequest.Get(host, path), cancellationToken);
            inspect?.Invoke(response);
            var nodes = Deserialize<List<T?>>(response.Body, RestJson);
            if (nodes.Any(node => node == null))
                throw new InboxGitHubException("GitHub returned an incomplete REST collection.");
            foreach (var node in nodes)
                results.Add(node!);
            var next = InboxGitHubEndpoint.NextPage(response, host, path);
            if (next == null)
                return results;
            path = next;
        }
        throw new InboxGitHubException($"The REST request exceeded the explicit {_maxPages}-page safety budget; evidence is incomplete.");
    }

    private async Task<InboxTeamMembership> ReadTeamsAsync(string host, CancellationToken cancellationToken)
    {
        await _teamsGate.WaitAsync(cancellationToken);
        try
        {
            if (_teams is { } cached && cached.Host == host && _clock.GetUtcNow() - cached.ReadAt < TeamMembershipLifetime)
                return cached.Membership;
            HashSet<string> teams = new(StringComparer.OrdinalIgnoreCase);
            var partial = false;
            List<InboxGitHubTeam> memberships;
            try
            {
                memberships = await RestPagesAsync<InboxGitHubTeam>(host, "/user/teams?per_page=100", cancellationToken,
                    response => partial |= response.Header("X-GitHub-SSO") is { } sso &&
                        sso.Contains("partial-results", StringComparison.OrdinalIgnoreCase));
            }
            catch (InboxGitHubException ex) when (!ex.IsRateLimit && ex.StatusCode is 403 or 404)
            {
                return new(teams, false,
                    $"Team membership could not be read (HTTP {ex.StatusCode}); organization access must be verified before treating team signals as applicable.");
            }

            Queue<(string Organization, string Slug)> parents = new();
            foreach (var team in memberships)
            {
                if (string.IsNullOrWhiteSpace(team.Slug) || string.IsNullOrWhiteSpace(team.Organization?.Login))
                    throw new InboxGitHubException("GitHub returned an incomplete team membership.");
                teams.Add($"{team.Organization.Login}/{team.Slug}");
                if (!string.IsNullOrWhiteSpace(team.Parent?.Slug))
                    parents.Enqueue((team.Organization.Login, team.Parent.Slug));
            }
            // GitHub counts child-team members as members of every ancestor, but /user/teams lists direct teams only.
            while (parents.TryDequeue(out var parent))
            {
                if (!teams.Add($"{parent.Organization}/{parent.Slug}"))
                    continue;
                if (await ReadParentSlugAsync(host, parent.Organization, parent.Slug, cancellationToken) is { } grandparent)
                    parents.Enqueue((parent.Organization, grandparent));
            }

            var membership = partial
                ? new InboxTeamMembership(teams, false, "GitHub reports partial organization access; hidden team memberships cannot be verified.")
                : new InboxTeamMembership(teams, true);
            if (membership.IsKnown)
                _teams = (host, _clock.GetUtcNow(), membership);
            return membership;
        }
        finally
        {
            _teamsGate.Release();
        }
    }

    private async Task<string?> ReadParentSlugAsync(string host, string organization, string slug,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await SendAsync(InboxGitHubRequest.Get(host, $"/orgs/{organization}/teams/{slug}"), cancellationToken);
            var parent = Deserialize<InboxGitHubTeam>(response.Body, RestJson).Parent?.Slug;
            return string.IsNullOrWhiteSpace(parent) ? null : parent;
        }
        catch (Exception ex) when (ex is ArgumentException || ex is InboxGitHubException { IsRateLimit: false, StatusCode: 403 or 404 })
        {
            // An unreadable ancestor only stops the upward walk; the teams already found still apply.
            return null;
        }
    }

    private async Task<InboxGitHubResponse> SendAsync(InboxGitHubRequest request, CancellationToken cancellationToken,
        bool allowNotModified = false)
    {
        await _requests.WaitAsync(cancellationToken);
        try
        {
            var now = _clock.GetUtcNow();
            if (_retryAt > now)
                throw new InboxGitHubException("GitHub requested a retry delay; retry after the indicated time.",
                    _retryStatusCode, _retryAt, LastRateLimitHeaders, _retryIsRateLimit);
            var response = await _transport.SendAsync(request, cancellationToken);
            var headers = new ReadOnlyDictionary<string, string>(RateHeaders(response));
            Volatile.Write(ref _rateLimitHeaders, headers);
            var remaining = IntegerHeader(response, "X-RateLimit-Remaining");
            var reset = IntegerHeader(response, "X-RateLimit-Reset");
            DateTimeOffset? retry = null;
            if (response.Header("Retry-After") is { } retryHeader)
            {
                if (long.TryParse(retryHeader, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) &&
                    seconds >= 0 && seconds <= TimeSpan.MaxValue.TotalSeconds &&
                    seconds <= (DateTimeOffset.MaxValue - now).TotalSeconds)
                    retry = now.AddSeconds(seconds);
                else if (DateTimeOffset.TryParseExact(retryHeader, "r", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var date))
                    retry = date;
                else
                    throw new InboxGitHubException("GitHub returned an invalid Retry-After header.");
            }
            if (remaining == 0 && reset != null)
            {
                if (reset > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
                    throw new InboxGitHubException("GitHub returned an invalid rate-limit reset time.");
                var resetAt = DateTimeOffset.FromUnixTimeSeconds(reset.Value);
                if (retry == null || resetAt > retry)
                    retry = resetAt;
            }
            var graphErrors = false;
            var graphRateLimit = false;
            if (request.Query != null && response.StatusCode is >= 200 and < 300)
            {
                using var graph = Deserialize<JsonDocument>(response.Body, GraphJson);
                if (graph.RootElement.ValueKind != JsonValueKind.Object)
                    throw new InboxGitHubException("GitHub GraphQL returned an invalid response envelope.");
                if (graph.RootElement.TryGetProperty("errors", out var errors))
                {
                    graphErrors = errors.ValueKind != JsonValueKind.Array || errors.GetArrayLength() != 0;
                    graphRateLimit = errors.ValueKind == JsonValueKind.Array &&
                        errors.EnumerateArray().Any(IsGraphRateError);
                }
            }
            var rateLimited = graphRateLimit || response.StatusCode == 429 || (response.StatusCode == 403 &&
                (remaining == 0 || retry != null || response.Body.Contains("rate limit", StringComparison.OrdinalIgnoreCase) ||
                 response.Body.Contains("abuse detection", StringComparison.OrdinalIgnoreCase)));
            if (rateLimited && (retry == null || retry <= now))
                retry = now.AddMinutes(1);
            if (remaining == 0 && retry == null)
                retry = now.AddMinutes(1);
            if (rateLimited || remaining == 0 || retry > now)
            {
                _retryAt = retry;
                _retryStatusCode = response.StatusCode;
                _retryIsRateLimit = rateLimited || remaining == 0;
            }
            if (graphErrors)
                throw new InboxGitHubException("GitHub GraphQL reported errors; partial evidence has not been accepted.",
                    response.StatusCode, retry, headers, rateLimited);
            if (response.StatusCode is < 200 or >= 300 && !(allowNotModified && response.StatusCode == 304))
                throw new InboxGitHubException($"GitHub read failed with HTTP {response.StatusCode}" +
                    (rateLimited ? "; the rate limit must be respected." : "; authentication or repository access may need attention."),
                    response.StatusCode, retry, headers, rateLimited);
            return response;
        }
        finally
        {
            _requests.Release();
        }
    }

    private static long? IntegerHeader(InboxGitHubResponse response, string name)
    {
        var header = response.Header(name);
        if (header == null)
            return null;
        if (!long.TryParse(header, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value < 0)
            throw new InboxGitHubException($"GitHub returned an invalid {name} header.");
        return value;
    }

    private static Dictionary<string, string> RateHeaders(InboxGitHubResponse response) =>
        response.Headers.Where(header => header.Key.StartsWith("X-RateLimit-", StringComparison.OrdinalIgnoreCase) ||
            header.Key.Equals("Retry-After", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(header => header.Key, header => header.Value, StringComparer.OrdinalIgnoreCase);

    private static bool IsGraphRateError(JsonElement error)
    {
        if (error.ValueKind != JsonValueKind.Object)
            return false;
        return (error.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String &&
                type.GetString() == "RATE_LIMITED") ||
            (error.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String &&
                message.GetString()!.Contains("rate limit", StringComparison.OrdinalIgnoreCase));
    }
}
