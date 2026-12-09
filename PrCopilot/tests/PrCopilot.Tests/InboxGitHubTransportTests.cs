// Licensed under the MIT License.

using System.Text.Json;
using PrCopilot.Inbox;

namespace PrCopilot.Tests;

public class InboxGitHubTransportTests
{
    [Fact]
    public void UsesSafeArgumentsAndKeyringForAllReads()
    {
        foreach (var request in new[]
        {
            InboxGitHubRequest.Get("github.com", InboxGitHubFixtures.NotificationPath),
            InboxGitHubRequest.Graph("enterprise.example", InboxGitHubQuery.Reviews, "owner/repo", 42, "a\";\n$(secret)\\x")
        })
        {
            var info = InboxGitHubCliTransport.CreateStartInfo(request);
            Assert.Equal("gh", info.FileName);
            Assert.False(info.UseShellExecute);
            Assert.True(info.RedirectStandardInput);
            Assert.True(info.RedirectStandardOutput);
            Assert.True(info.RedirectStandardError);
            Assert.Empty(info.Arguments);
            Assert.Equal(request.Path, info.ArgumentList[^1]);
            Assert.Equal("--", info.ArgumentList[^2]);
            Assert.Contains("--include", info.ArgumentList);
            Assert.Equal(request.Host, info.Environment["GH_HOST"]);
            foreach (var key in new[] { "GH_TOKEN", "GITHUB_TOKEN", "GH_ENTERPRISE_TOKEN", "GITHUB_ENTERPRISE_TOKEN", "GH_DEBUG" })
                Assert.False(info.Environment.ContainsKey(key));
            Assert.DoesNotContain(info.ArgumentList, argument => argument.Contains("secret", StringComparison.Ordinal));
            if (request.Query == null)
            {
                Assert.Contains("GET", info.ArgumentList);
                Assert.Null(request.StandardInput);
            }
            else
            {
                Assert.Contains("--input", info.ArgumentList);
                using var document = JsonDocument.Parse(request.StandardInput!);
                Assert.Equal("a\";\n$(secret)\\x", document.RootElement.GetProperty("variables").GetProperty("after").GetString());
                Assert.StartsWith("query ", document.RootElement.GetProperty("query").GetString());
                Assert.DoesNotContain("mutation", request.StandardInput!, StringComparison.Ordinal);
            }
        }
    }

    [Theory]
    [InlineData("https://github.com")]
    [InlineData("github.com:443")]
    [InlineData("github.com/evil")]
    [InlineData("user@github.com")]
    [InlineData("github.com\n--hostname evil")]
    [InlineData(" github.com")]
    public void RejectsUntrustedHosts(string host) =>
        Assert.Throws<ArgumentException>(() => InboxGitHubRequest.Get(host, "/user"));

    [Theory]
    [InlineData("https://example.invalid/notifications")]
    [InlineData("/graphql")]
    [InlineData("/notifications/threads/123")]
    [InlineData("/repos/owner/repo/pulls/42/requested_reviewers")]
    [InlineData("--hostname=example.invalid")]
    [InlineData("/user\n--header")]
    public void TransportOnlyExposesAllowlistedGetPaths(string path) =>
        Assert.Throws<ArgumentException>(() => InboxGitHubRequest.Get("github.com", path));

    [Theory]
    [InlineData("/repos/owner/repo/pulls/42/comments?per_page=100")]
    [InlineData("/repositories/555/pulls/42/comments?per_page=100&page=2")]
    public void AllowlistAcceptsBothCommentPaginationEndpointForms(string path) =>
        InboxGitHubRequest.Get("github.com", path);

    [Theory]
    [InlineData("https://example.invalid/repos/owner/repo/pulls/42")]
    [InlineData("http://api.github.com/repos/owner/repo/pulls/42")]
    [InlineData("https://api.github.com.evil.invalid/repos/owner/repo/pulls/42")]
    [InlineData("https://me@api.github.com/repos/owner/repo/pulls/42")]
    [InlineData("https://api.github.com/repos/owner/other/pulls/42")]
    [InlineData("https://api.github.com/repos/owner/repo/issues/42")]
    [InlineData("https://api.github.com/repos/owner/repo/pulls/42?redirect=evil")]
    [InlineData("https://api.github.com/repos/owner/repo/pulls/42#fragment")]
    [InlineData("https://api.github.com/repos/owner/repo/pulls/%34%32")]
    [InlineData("https://api.github.com/repos/owner/repo/unused/../pulls/42")]
    public async Task RejectsMaliciousSubjectBeforeAnyRequest(string url)
    {
        var transport = new InboxGitHubFakeTransport();
        await Assert.ThrowsAsync<InboxGitHubException>(() => new InboxGitHubClient(transport).GetEvidenceAsync(
            InboxGitHubFixtures.Account, InboxGitHubFixtures.Notification(apiUrl: url), CancellationToken.None));
        Assert.Empty(transport.Requests);
    }

    [Theory]
    [InlineData("github.com", "https://api.github.com")]
    [InlineData("git.example", "https://git.example/api/v3")]
    [InlineData("octocorp.ghe.com", "https://api.octocorp.ghe.com")]
    public void PreservesEnterpriseApiRoots(string host, string root)
    {
        Assert.Equal(root, InboxGitHubEndpoint.ApiRoot(host));
        Assert.Equal("/notifications?all=true", InboxGitHubEndpoint.ApiPath(host, root + "/notifications?all=true"));
        if (host == "git.example")
            Assert.Throws<InboxGitHubException>(() => InboxGitHubEndpoint.ApiPath(host, "https://git.example/notifications"));
    }

    [Fact]
    public void ParsesErrorHeadersEvenWhenGhExitsUnsuccessfully()
    {
        var response = InboxGitHubCliTransport.ParseResponse(
            "HTTP/2.0 403 Forbidden\r\nRetry-After: 120\r\nX-RateLimit-Remaining: 0\r\n\r\n{\"message\":\"rate limit\"}", 1);
        Assert.Equal(403, response.StatusCode);
        Assert.Equal("120", response.Header("retry-after"));
        Assert.Equal("{\"message\":\"rate limit\"}", response.Body);
    }

    [Theory]
    [InlineData("gh: no keyring account; sensitive-error-text", 1)]
    [InlineData("HTTP/2.0 200 OK\n\n[]", 1)]
    [InlineData("HTTP/2.0 200 OK\nbroken header\n\n[]", 0)]
    public void CliFailuresNeverBecomeSuccessfulJson(string output, int exitCode)
    {
        var error = Assert.Throws<InboxGitHubException>(() => InboxGitHubCliTransport.ParseResponse(output, exitCode));
        Assert.DoesNotContain("sensitive-error-text", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(304, "Not Modified")]
    [InlineData(403, "Forbidden")]
    [InlineData(301, "Moved Permanently")]
    public void NonSuccessStatusesParseDespiteGhsExpectedNonZeroExitCode(int statusCode, string reason)
    {
        // `gh api` always exits non-zero for any non-2xx status, including the routine 304
        // Not Modified responses our conditional notification polling relies on — that exit
        // code is not evidence of a truncated/incomplete response.
        var response = InboxGitHubCliTransport.ParseResponse(
            $"HTTP/2.0 {statusCode} {reason}\r\nETag: \"abc\"\r\n\r\n", 1);
        Assert.Equal(statusCode, response.StatusCode);
        Assert.Equal("\"abc\"", response.Header("etag"));
    }

    [Fact]
    public async Task CancellationWhileWaitingForRequestGateDoesNotSendAnotherRequest()
    {
        var transport = new InboxGitHubFakeTransport();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.OnSend = async (request, cancellationToken) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
            return transport.Respond(request);
        };
        var client = new InboxGitHubClient(transport);
        var first = client.GetAccountAsync("github.com", CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var cancelled = new CancellationTokenSource();
        var second = client.GetAccountAsync("github.com", cancelled.Token);
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        Assert.Single(transport.Requests);
        release.SetResult();
        Assert.Equal(InboxGitHubFixtures.Account, await first);
        Assert.Equal(InboxGitHubFixtures.Account, await client.GetAccountAsync("github.com", CancellationToken.None));
    }

    [Fact]
    public async Task AlreadyCancelledCallDoesNotReachTransport()
    {
        var transport = new InboxGitHubFakeTransport();
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new InboxGitHubClient(transport).GetAccountAsync("github.com", cancelled.Token));
        Assert.Empty(transport.Requests);
    }
}
