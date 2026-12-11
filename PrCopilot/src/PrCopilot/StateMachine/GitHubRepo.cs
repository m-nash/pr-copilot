// Licensed under the MIT License.

using System.Text.RegularExpressions;

namespace PrCopilot.StateMachine;

/// <summary>
/// A repository on a specific GitHub host. Every gh call for a monitored PR runs against <see cref="Host"/>.
/// </summary>
public sealed record GitHubRepo(string Host, string Owner, string Name)
{
    public const string DefaultHost = "github.com";

    // These values come from the agent and end up in gh command lines, so they are limited to the characters
    // GitHub allows. That also keeps an option such as "--hostname" from being smuggled into a gh call.
    private static readonly Regex HostRegex = new(
        @"^(?=.{1,253}$)[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)+$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex OwnerRegex = new(
        @"^[A-Za-z0-9][A-Za-z0-9._-]{0,99}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex NameRegex = new(
        @"^(?!\.{1,2}$)[A-Za-z0-9._-]{1,100}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public bool IsDefaultHost => Host == DefaultHost;

    /// <summary>owner/name on github.com, host/owner/name on any other host.</summary>
    public string DisplayName => IsDefaultHost ? $"{Owner}/{Name}" : $"{Host}/{Owner}/{Name}";

    /// <summary>
    /// Identifies the repository in monitor IDs and file names; unchanged from earlier releases on github.com. Other hosts
    /// join the parts with '+', which no host, owner, or name can contain, so their slugs never match another repository's.
    /// </summary>
    public string Slug => IsDefaultHost ? $"{Owner}-{Name}" : $"{Host}+{Owner}+{Name}";

    /// <summary>
    /// Validates agent-supplied repository coordinates. A missing host means github.com.
    /// </summary>
    public static bool TryCreate(string? host, string? owner, string? name, out GitHubRepo repo, out string error)
    {
        repo = new GitHubRepo(DefaultHost, "", "");
        var normalizedHost = string.IsNullOrWhiteSpace(host) ? DefaultHost : host.Trim().ToLowerInvariant();
        if (!HostRegex.IsMatch(normalizedHost))
        {
            error = $"'{host}' is not a GitHub hostname. Pass only the host of the PR URL, such as github.com or msft.ghe.com.";
            return false;
        }

        if (owner == null || !OwnerRegex.IsMatch(owner))
        {
            error = $"'{owner}' is not a GitHub repository owner.";
            return false;
        }

        if (name == null || !NameRegex.IsMatch(name))
        {
            error = $"'{name}' is not a GitHub repository name.";
            return false;
        }

        repo = new GitHubRepo(normalizedHost, owner, name);
        error = "";
        return true;
    }
}
