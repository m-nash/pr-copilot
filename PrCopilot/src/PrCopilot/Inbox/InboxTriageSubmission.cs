// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxTriageSubmission
{
    public required string ItemId { get; init; }
    public required long ExpectedVersion { get; init; }
    public required InboxTriageDecision Decision { get; init; }
}
