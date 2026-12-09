// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxRpcResponse
{
    public bool Success { get; init; }
    public string? Error { get; init; }
    public InboxSnapshot? Snapshot { get; init; }
    public InboxItem? Item { get; init; }
    public InboxEngagement? Engagement { get; init; }
    public IReadOnlyList<InboxActionRecord>? History { get; init; }
}
