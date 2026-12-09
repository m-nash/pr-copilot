// Licensed under the MIT License.

namespace PrCopilot.Inbox;

/// <summary>
/// Bounded, decision-oriented view of an item for manager triage. <see cref="NewSignals"/> are the active
/// signals added since <see cref="PriorTriage"/>; earlier asks are summarized without their bodies.
/// </summary>
internal sealed record InboxTriagePacket
{
    public required string Id { get; init; }
    public required long Version { get; init; }
    public required string Repository { get; init; }
    public required int Number { get; init; }
    public required bool IsPullRequest { get; init; }
    public required string Title { get; init; }
    public required string Url { get; init; }
    public required string Author { get; init; }
    public required string SubjectState { get; init; }
    public required string Body { get; init; }
    public required bool WatchAllowed { get; init; }
    public required bool PersonalSignalExceptionRequired { get; init; }
    public List<string> Notes { get; init; } = [];
    public List<InboxPacketSignal> NewSignals { get; init; } = [];
    public List<InboxPacketSignal> EarlierSignals { get; init; } = [];
    public List<InboxPacketReview> Reviews { get; init; } = [];
    public InboxPriorTriage? PriorTriage { get; init; }
    /// <summary>Set when auto review owns the item and needs the manager to route new human text first.</summary>
    public string? AutoReview { get; init; }
}
