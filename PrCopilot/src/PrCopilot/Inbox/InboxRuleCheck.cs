// Licensed under the MIT License.

namespace PrCopilot.Inbox;

/// <summary>Why an ignore rule could not vouch for a pull request at a head commit, so the user sees it instead.</summary>
internal sealed record InboxRuleCheck
{
    public required string Rule { get; init; }
    public string? HeadSha { get; init; }
    public required string Failure { get; init; }
}
