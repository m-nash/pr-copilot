// Licensed under the MIT License.

using PrCopilot.StateMachine;

namespace PrCopilot.Tests;

[Collection("GitHub CLI")]
public class GitHubCliTests : IDisposable
{
    private readonly FakeGitHubCliFixture _gh = new();

    [Theory]
    [InlineData("msft.ghe.com", false)]
    [InlineData("ghes.example.com", false)]
    [InlineData("github.com", true)]
    public void CreateStartInfo_UsesOnlyStoredCredentialsOutsideInjectedGitHubComToken(string host, bool stripTokenEnv)
    {
        SetInjectedEnvironment();

        var environment = GitHubCli.CreateStartInfo("api user", host, stripTokenEnv).Environment;

        Assert.Equal(host, environment["GH_HOST"]);
        Assert.DoesNotContain(GitHubCli.TokenVariables, environment.ContainsKey);
    }

    [Fact]
    public void CreateStartInfo_GitHubComKeepsInjectedTokens()
    {
        SetInjectedEnvironment();

        var environment = GitHubCli.CreateStartInfo("api user", GitHubRepo.DefaultHost).Environment;

        Assert.Equal(GitHubRepo.DefaultHost, environment["GH_HOST"]);
        Assert.All(GitHubCli.TokenVariables, name => Assert.Equal("fixture-token", environment[name]));
    }

    private void SetInjectedEnvironment()
    {
        foreach (var name in GitHubCli.TokenVariables)
            _gh.SetEnvironmentVariable(name, "fixture-token");
        _gh.SetEnvironmentVariable("GH_HOST", "inherited.example.com");
    }

    public void Dispose() => _gh.Dispose();
}
