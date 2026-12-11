// Licensed under the MIT License.

using System.Text.Json.Serialization;

namespace PrCopilot.Inbox;

internal sealed record InboxItem
{
    public required string Id { get; init; }
    public required InboxEvidence Evidence { get; init; }
    public long Version { get; init; } = 1;
    public long Generation { get; init; }
    public long AcknowledgedGeneration { get; init; }
    public InboxItemState State { get; init; } = InboxItemState.NeedsTriage;
    public required DateTimeOffset FirstSeenAt { get; init; }
    public required DateTimeOffset LastSeenAt { get; init; }
    public List<InboxSignal> Signals { get; init; } = [];
    public InboxTriageDecision? Decision { get; init; }
    public int? PinOrder { get; init; }
    public DateTimeOffset? SnoozedUntil { get; init; }
    public string? ActiveEngagementId { get; init; }
    public string? LastError { get; init; }
    public string? Note { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public InboxItemAuto? Auto { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public InboxRuleCheck? RuleCheck { get; init; }
    /// <summary>The newest signal generation an engagement has taken, whether or not it acknowledged it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long EngagedGeneration { get; init; }

    public bool IsSnoozed(DateTimeOffset now) => SnoozedUntil > now;

    public IEnumerable<InboxSignal> PendingSignals =>
        Signals.Where(s => s.Generation > AcknowledgedGeneration && s.IsActive);
}
