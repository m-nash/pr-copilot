// Licensed under the MIT License.

using System.Diagnostics;
using System.Text;

namespace PrCopilot.StateMachine;

/// <summary>
/// Builds the gh process for one GitHub host and keeps credentials scoped to that host.
/// </summary>
internal static class GitHubCli
{
    // gh sends GH_TOKEN/GITHUB_TOKEN to github.com and every *.ghe.com host, and the enterprise variables to any other
    // host. The Copilot CLI injects a github.com token into this server, so outside github.com gh must fall back to
    // the credentials it stored for that exact host (gh auth login --hostname).
    internal static readonly string[] TokenVariables = ["GH_TOKEN", "GITHUB_TOKEN", "GH_ENTERPRISE_TOKEN", "GITHUB_ENTERPRISE_TOKEN"];

    internal static ProcessStartInfo CreateStartInfo(string arguments, string host, bool stripTokenEnv = false)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "gh",
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // gh writes UTF-8, but .NET decodes redirected output with the console code page unless told otherwise.
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            RedirectStandardInput = true, // isolate child from parent's MCP stdin pipe
            UseShellExecute = false,
            CreateNoWindow = true
        };
        var environment = psi.Environment;
        environment["GH_PROMPT_DISABLED"] = "1";
        environment["GH_NO_UPDATE_NOTIFIER"] = "1";

        // GH_HOST routes every gh form used here (REST, GraphQL, --repo OWNER/REPO, search) without putting the host
        // on the command line, and overrides any GH_HOST inherited from the user's environment.
        environment["GH_HOST"] = host;

        if (stripTokenEnv || host != GitHubRepo.DefaultHost)
        {
            foreach (var name in TokenVariables)
                environment.Remove(name);
        }

        return psi;
    }
}
