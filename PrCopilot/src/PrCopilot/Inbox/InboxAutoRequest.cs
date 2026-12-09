// Licensed under the MIT License.

namespace PrCopilot.Inbox;

/// <summary>A worker-to-manager auto review call on the dedicated auto review pipe.</summary>
internal sealed record InboxAutoRequest
{
    public int SchemaVersion { get; init; } = 1;
    public required InboxAutoOperation Operation { get; init; }
    public required string EngagementId { get; init; }
    public required string WorkerSessionId { get; init; }
    public required long SignalGeneration { get; init; }
    public string? ReviewJson { get; init; }
}

internal enum InboxAutoOperation
{
    Context,
    Submit
}
