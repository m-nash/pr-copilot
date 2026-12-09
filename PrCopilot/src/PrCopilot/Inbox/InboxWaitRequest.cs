// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxWaitRequest
{
    public int SchemaVersion { get; init; } = 1;
}
