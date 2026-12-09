// Licensed under the MIT License.

using PrCopilot.Inbox;

namespace PrCopilot.Tests;

public class InboxGitHubNotificationTests
{
    [Fact]
    public async Task IncludesReadNotificationsAndFollowsExactNextLink()
    {
        var transport = new InboxGitHubFakeTransport();
        var next = "https://api.github.com" + InboxGitHubFixtures.NotificationPath + "&page=2";
        transport.Enqueue(InboxGitHubFixtures.NotificationPath,
            InboxGitHubFixtures.Json(new[] { InboxGitHubFixtures.NotificationRecord(unread: false) },
                new()
                {
                    ["Link"] = $"<{next}>; rel=\"next\"",
                    ["X-Poll-Interval"] = "120",
                    ["X-RateLimit-Remaining"] = "42",
                    ["X-RateLimit-Resource"] = "core"
                }));
        transport.Enqueue(InboxGitHubFixtures.NotificationPath + "&page=2",
            InboxGitHubFixtures.Json(new[] { InboxGitHubFixtures.NotificationRecord(unread: true, id: "thread-2") }));
        var client = new InboxGitHubClient(transport);
        var first = await client.GetNotificationsAsync(InboxGitHubFixtures.Account, null, null, null, CancellationToken.None);
        var second = await client.GetNotificationsAsync(InboxGitHubFixtures.Account, null, first.NextPageUrl, null, CancellationToken.None);
        Assert.False(Assert.Single(first.Items).Unread);
        Assert.True(Assert.Single(second.Items).Unread);
        Assert.Equal("mention", first.Items[0].Reason);
        Assert.Equal(120, first.PollIntervalSeconds);
        Assert.Equal("42", first.RateLimitHeaders["X-RateLimit-Remaining"]);
        Assert.Equal("core", first.RateLimitHeaders["X-RateLimit-Resource"]);
        Assert.Equal(next, first.NextPageUrl);
        Assert.Null(second.NextPageUrl);
        Assert.All(transport.Requests.Where(request => request.Path.StartsWith("/notifications", StringComparison.Ordinal)), request =>
        {
            Assert.Contains("all=true", request.Path, StringComparison.Ordinal);
            Assert.Contains("participating=false", request.Path, StringComparison.Ordinal);
            Assert.Contains("per_page=50", request.Path, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task PersistsScopedValidatorAndHandles304HeadersAcrossClientRestart()
    {
        var transport = new InboxGitHubFakeTransport();
        transport.Enqueue(InboxGitHubFixtures.NotificationPath,
            InboxGitHubFixtures.Json(Array.Empty<object>(), new() { ["Last-Modified"] = InboxGitHubFixtures.Modified }),
            new InboxGitHubResponse(304, "", new Dictionary<string, string>
            {
                ["X-Poll-Interval"] = "180",
                ["X-RateLimit-Remaining"] = "9",
                ["X-RateLimit-Limit"] = "60",
                ["X-RateLimit-Resource"] = "core"
            }));
        var first = await new InboxGitHubClient(transport).GetNotificationsAsync(InboxGitHubFixtures.Account, null, null, null, CancellationToken.None);
        var restarted = new InboxGitHubClient(transport);
        var second = await restarted.GetNotificationsAsync(InboxGitHubFixtures.Account, null, null, first.LastModified, CancellationToken.None);
        Assert.True(second.NotModified);
        Assert.Empty(second.Items);
        Assert.Equal(first.LastModified, second.LastModified);
        Assert.Equal(180, second.PollIntervalSeconds);
        Assert.Equal("9", restarted.LastRateLimitHeaders["X-RateLimit-Remaining"]);
        Assert.Equal("9", second.RateLimitHeaders["X-RateLimit-Remaining"]);
        Assert.Equal("60", second.RateLimitHeaders["X-RateLimit-Limit"]);
        Assert.Equal(InboxGitHubFixtures.Modified, transport.Requests.Last().Headers["If-Modified-Since"]);
    }

    [Fact]
    public async Task ChangedDeltaWindowOrPageDoesNotReuseValidator()
    {
        var transport = new InboxGitHubFakeTransport();
        transport.Enqueue(InboxGitHubFixtures.NotificationPath,
            InboxGitHubFixtures.Json(Array.Empty<object>(), new() { ["Last-Modified"] = InboxGitHubFixtures.Modified }));
        var client = new InboxGitHubClient(transport);
        var page = await client.GetNotificationsAsync(InboxGitHubFixtures.Account, null, null, null, CancellationToken.None);
        await client.GetNotificationsAsync(InboxGitHubFixtures.Account, InboxGitHubFixtures.Time(0), null, page.LastModified, CancellationToken.None);
        Assert.Empty(transport.Requests.Last().Headers);
        await client.GetNotificationsAsync(InboxGitHubFixtures.Account, null,
            "https://api.github.com" + InboxGitHubFixtures.NotificationPath + "&page=2", page.LastModified, CancellationToken.None);
        Assert.Empty(transport.Requests.Last().Headers);
    }

    [Fact]
    public async Task ChangedKeyringAccountStopsBeforeReadingFeed()
    {
        var transport = new InboxGitHubFakeTransport { Account = InboxGitHubFixtures.Account with { Id = "99" } };
        await Assert.ThrowsAsync<InboxGitHubException>(() => new InboxGitHubClient(transport).GetNotificationsAsync(
            InboxGitHubFixtures.Account, null, null, null, CancellationToken.None));
        Assert.Equal("/user", Assert.Single(transport.Requests).Path);
    }

    [Theory]
    [InlineData("https://evil.invalid/notifications?all=true&participating=false&per_page=50&page=2")]
    [InlineData("https://api.github.com/notifications?all=false&participating=false&per_page=50&page=2")]
    [InlineData("https://api.github.com/notifications?all=true&participating=true&per_page=50&page=2")]
    [InlineData("https://api.github.com/notifications?all=true&participating=false&per_page=100&page=2")]
    [InlineData("https://api.github.com/notifications?all=true&participating=false&per_page=50&page=1")]
    [InlineData("https://api.github.com/notifications?all=true&participating=false&per_page=50&page=2&page=3")]
    public async Task RejectsHostFilterAndPaginationChanges(string next)
    {
        var transport = new InboxGitHubFakeTransport();
        transport.Enqueue(InboxGitHubFixtures.NotificationPath,
            InboxGitHubFixtures.Json(Array.Empty<object>(), new() { ["Link"] = $"<{next}>; rel=\"next\"" }));
        await Assert.ThrowsAsync<InboxGitHubException>(() => new InboxGitHubClient(transport).GetNotificationsAsync(
            InboxGitHubFixtures.Account, null, null, null, CancellationToken.None));
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(429)]
    [InlineData(500)]
    public async Task HttpFailuresAreNotEmptySuccess(int status)
    {
        var transport = new InboxGitHubFakeTransport();
        transport.Enqueue(InboxGitHubFixtures.NotificationPath, new InboxGitHubResponse(status, "{\"message\":\"failure\"}"));
        var error = await Assert.ThrowsAsync<InboxGitHubException>(() => new InboxGitHubClient(transport).GetNotificationsAsync(
            InboxGitHubFixtures.Account, null, null, null, CancellationToken.None));
        Assert.Equal(status, error.StatusCode);
        if (status == 429)
            Assert.NotNull(error.RetryAt);
    }

    [Fact]
    public async Task PrimaryRateLimitBlocksSubsequentRequestsUntilReset()
    {
        var clock = new InboxGitHubClock();
        var transport = new InboxGitHubFakeTransport();
        transport.Enqueue("/user", new InboxGitHubResponse(403, "{\"message\":\"API rate limit exceeded\"}", new Dictionary<string, string>
        {
            ["X-RateLimit-Limit"] = "60",
            ["X-RateLimit-Remaining"] = "0",
            ["X-RateLimit-Reset"] = clock.Now.AddMinutes(10).ToUnixTimeSeconds().ToString(),
            ["Retry-After"] = "120"
        }));
        var client = new InboxGitHubClient(transport, clock);
        var first = await Assert.ThrowsAsync<InboxGitHubException>(() => client.GetAccountAsync("github.com", CancellationToken.None));
        var second = await Assert.ThrowsAsync<InboxGitHubException>(() => client.GetAccountAsync("github.com", CancellationToken.None));
        Assert.Equal(clock.Now.AddMinutes(10), first.RetryAt);
        Assert.Equal(first.RetryAt, second.RetryAt);
        Assert.Equal("60", first.RateLimitHeaders["X-RateLimit-Limit"]);
        Assert.True(first.IsRateLimit);
        Assert.Single(transport.Requests);
    }

    [Fact]
    public async Task SecondaryRateLimitUsesRetryAfterHttpDate()
    {
        var clock = new InboxGitHubClock();
        var transport = new InboxGitHubFakeTransport();
        transport.Enqueue("/user", new InboxGitHubResponse(429, "{}", new Dictionary<string, string>
        {
            ["Retry-After"] = clock.Now.AddMinutes(2).ToString("r")
        }));
        var error = await Assert.ThrowsAsync<InboxGitHubException>(() =>
            new InboxGitHubClient(transport, clock).GetAccountAsync("github.com", CancellationToken.None));
        Assert.Equal(clock.Now.AddMinutes(2), error.RetryAt);
    }

    [Fact]
    public async Task ServiceRetryAfterAlsoPausesTheSharedRequestGate()
    {
        var clock = new InboxGitHubClock();
        var transport = new InboxGitHubFakeTransport();
        transport.Enqueue("/user", new InboxGitHubResponse(503, "{}", new Dictionary<string, string> { ["Retry-After"] = "120" }));
        var client = new InboxGitHubClient(transport, clock);
        var first = await Assert.ThrowsAsync<InboxGitHubException>(() => client.GetAccountAsync("github.com", CancellationToken.None));
        Assert.Equal(clock.Now.AddMinutes(2), first.RetryAt);
        var second = await Assert.ThrowsAsync<InboxGitHubException>(() => client.GetAccountAsync("github.com", CancellationToken.None));
        Assert.Equal(first.RetryAt, second.RetryAt);
        Assert.Single(transport.Requests);
    }

    [Theory]
    [InlineData("X-Poll-Interval", "0")]
    [InlineData("X-Poll-Interval", "bad")]
    [InlineData("X-RateLimit-Remaining", "-1")]
    [InlineData("X-RateLimit-Reset", "not-a-time")]
    [InlineData("Retry-After", "invalid")]
    [InlineData("Last-Modified", "anything\r\nAuthorization: injected")]
    public async Task RejectsMalformedControlHeaders(string header, string value)
    {
        var transport = new InboxGitHubFakeTransport();
        transport.Enqueue(InboxGitHubFixtures.NotificationPath,
            InboxGitHubFixtures.Json(Array.Empty<object>(), new() { [header] = value }));
        await Assert.ThrowsAsync<InboxGitHubException>(() => new InboxGitHubClient(transport).GetNotificationsAsync(
            InboxGitHubFixtures.Account, null, null, null, CancellationToken.None));
    }

    [Fact]
    public async Task Unsolicited304DoesNotHideErrors()
    {
        var transport = new InboxGitHubFakeTransport();
        transport.Enqueue(InboxGitHubFixtures.NotificationPath, new InboxGitHubResponse(304, ""));
        await Assert.ThrowsAsync<InboxGitHubException>(() => new InboxGitHubClient(transport).GetNotificationsAsync(
            InboxGitHubFixtures.Account, null, null, null, CancellationToken.None));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[null]")]
    [InlineData("[{\"subject\":{\"type\":\"PullRequest\"}}]")]
    [InlineData("{\"message\":\"incomplete\"")]
    public async Task IncompleteNotificationJsonIsAnExplicitFailure(string body)
    {
        var transport = new InboxGitHubFakeTransport();
        transport.Enqueue(InboxGitHubFixtures.NotificationPath, new InboxGitHubResponse(200, body));
        await Assert.ThrowsAsync<InboxGitHubException>(() => new InboxGitHubClient(transport).GetNotificationsAsync(
            InboxGitHubFixtures.Account, null, null, null, CancellationToken.None));
    }

    [Theory]
    [InlineData("git.example", "https://git.example/api/v3")]
    [InlineData("octocorp.ghe.com", "https://api.octocorp.ghe.com")]
    public async Task EnterpriseNotificationPagesKeepCorrectApiRoot(string host, string root)
    {
        var account = InboxGitHubFixtures.Account with { Host = host };
        var transport = new InboxGitHubFakeTransport { Account = account };
        var next = root + InboxGitHubFixtures.NotificationPath + "&page=2";
        transport.Enqueue(InboxGitHubFixtures.NotificationPath,
            InboxGitHubFixtures.Json(Array.Empty<object>(), new() { ["Link"] = $"<{next}>; rel=\"next\"" }));
        var client = new InboxGitHubClient(transport);
        var page = await client.GetNotificationsAsync(account, null, null, null, CancellationToken.None);
        Assert.Equal(next, page.NextPageUrl);
        await client.GetNotificationsAsync(account, null, page.NextPageUrl, null, CancellationToken.None);
        Assert.Equal(InboxGitHubFixtures.NotificationPath + "&page=2", transport.Requests.Last().Path);
        Assert.All(transport.Requests, request => Assert.Equal(host, request.Host));
    }
}
