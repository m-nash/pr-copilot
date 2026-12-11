// Licensed under the MIT License.

namespace PrCopilot.Inbox;

/// <summary>The manager's result for one Teams call it was handed.</summary>
internal sealed record InboxTeamsWriteResult
{
    public required string Id { get; init; }
    public required bool Ok { get; init; }
    public string? Error { get; init; }
}
