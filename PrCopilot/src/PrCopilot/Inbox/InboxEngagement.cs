// Licensed under the MIT License.

using System.Text.Json.Serialization;

namespace PrCopilot.Inbox;

internal sealed record InboxEngagement
{
    public int SchemaVersion { get; init; } = 1;
    public required string Id { get; init; }
    public required string ItemId { get; init; }
    public required string WorkerSessionId { get; init; }
    public required string ManagerSessionFolder { get; init; }
    public required string WorkerSessionFolder { get; init; }
    public required string HandoffPath { get; init; }
    public required string EnvelopePath { get; init; }
    public required string ResultDirectory { get; init; }
    public required string ProfileDirectory { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required long EvidenceVersion { get; init; }
    public required long SignalGeneration { get; init; }
    public InboxWorkerStatus Status { get; init; } = InboxWorkerStatus.Launching;
    public string? HandoffHash { get; init; }
    public long LastSequence { get; init; }
    public DateTimeOffset? LastReportAt { get; init; }
    public string? Summary { get; init; }
    public string? LaunchError { get; init; }
    public string? UserInstructions { get; init; }
    public List<string> Artifacts { get; init; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public InboxEngagementMode Mode { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public InboxAutoReviewState? Auto { get; init; }
    /// <summary>The rule that opened this interactive engagement without asking, such as a core review from a watched channel.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Origin { get; init; }

    // An unattended worker has nobody to resume it, so once it fails the manager owns the outcome.
    public bool IsUnfinished => Mode == InboxEngagementMode.Auto
        ? Status is InboxWorkerStatus.Launching or InboxWorkerStatus.Active
        : Status is InboxWorkerStatus.Launching or InboxWorkerStatus.Active or InboxWorkerStatus.AwaitingUser or InboxWorkerStatus.Failed;
}
