// Licensed under the MIT License.

using PrCopilot.StateMachine;
using PrCopilot.Tools;

namespace PrCopilot.Tests;

public class GitHubRepoTests
{
    [Theory]
    [InlineData(null, "github.com", "owner/repo", "owner-repo")]
    [InlineData(" GitHub.com ", "github.com", "owner/repo", "owner-repo")]
    [InlineData("MSFT.ghe.com", "msft.ghe.com", "msft.ghe.com/owner/repo", "msft.ghe.com+owner+repo")]
    public void TryCreate_NormalizesHostAndKeepsGitHubComNamesUnchanged(string? host, string expectedHost, string displayName, string slug)
    {
        Assert.True(GitHubRepo.TryCreate(host, "owner", "repo", out var repo, out var error), error);

        Assert.Equal(expectedHost, repo.Host);
        Assert.Equal(displayName, repo.DisplayName);
        Assert.Equal(slug, repo.Slug);
    }

    [Theory]
    [InlineData("my-company.ghe.com", "devdiv", "tools", "github.com", "my", "company.ghe.com-devdiv-tools")]
    [InlineData("msft.ghe.com", "a-b", "c", "msft.ghe.com", "a", "b-c")]
    public void MonitorIdFor_DifferentRepositoriesGetDifferentIds(string host, string owner, string name, string otherHost, string otherOwner, string otherName)
    {
        Assert.NotEqual(
            MonitorFlowTools.MonitorIdFor(new GitHubRepo(otherHost, otherOwner, otherName), 42),
            MonitorFlowTools.MonitorIdFor(new GitHubRepo(host, owner, name), 42));
    }

    [Theory]
    [InlineData("msft.ghe.com --hostname evil.ghe.com", "owner", "repo")]
    [InlineData("https://msft.ghe.com", "owner", "repo")]
    [InlineData("msft.ghe.com/devdiv", "owner", "repo")]
    [InlineData("msft.ghe.com:8443", "owner", "repo")]
    [InlineData("github.com", "owner --hostname evil.ghe.com", "repo")]
    [InlineData("github.com", "-owner", "repo")]
    [InlineData("github.com", "owner", "repo -X DELETE")]
    [InlineData("github.com", "owner", "repo\"")]
    [InlineData("github.com", "owner", "..")]
    public void TryCreate_RejectsValuesThatCouldReachAnotherHostOrCommand(string host, string owner, string name)
    {
        Assert.False(GitHubRepo.TryCreate(host, owner, name, out _, out var error));
        Assert.NotEmpty(error);
    }
}
