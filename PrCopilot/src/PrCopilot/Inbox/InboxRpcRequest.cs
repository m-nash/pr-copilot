// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxRpcRequest
{
    public int SchemaVersion { get; init; } = 1;
    public required InboxRpcOperation Operation { get; init; }
    public InboxQuery? Query { get; init; }
    public string? ItemId { get; init; }
    public long ExpectedVersion { get; init; }
    public InboxQueueCommand? Command { get; init; }
    public InboxTriageDecision? Decision { get; init; }
    public string? EngagementId { get; init; }
    public InboxWorkerReport? Report { get; init; }
    public bool UserApproved { get; init; }
    public string? Instructions { get; init; }
}
