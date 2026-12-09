// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxWorkerReport
{
    public int SchemaVersion { get; init; } = 1;
    public required string EngagementId { get; init; }
    public required string WorkerSessionId { get; init; }
    public required long SignalGeneration { get; init; }
    public required long Sequence { get; init; }
    public required InboxWorkerStatus Status { get; init; }
    public required string Summary { get; init; }
    public List<string> Artifacts { get; init; } = [];

    public void Validate()
    {
        if (SchemaVersion != 1)
            throw new InvalidOperationException("Unsupported worker report version.");
        if (!Guid.TryParse(EngagementId, out _) || !Guid.TryParse(WorkerSessionId, out _))
            throw new ArgumentException("Engagement and worker session IDs must be UUIDs.");
        ArgumentOutOfRangeException.ThrowIfLessThan(Sequence, 1);
        ArgumentException.ThrowIfNullOrWhiteSpace(Summary);
        if (Status == InboxWorkerStatus.Launching)
            throw new ArgumentException("A worker cannot report a launch reservation.");
    }
}
