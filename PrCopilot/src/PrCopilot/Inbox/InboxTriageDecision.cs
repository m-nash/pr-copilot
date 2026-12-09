// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxTriageDecision
{
    public int SchemaVersion { get; init; } = 1;
    public required InboxRecommendation Recommendation { get; init; }
    public required string Summary { get; init; }
    public required List<string> Reasons { get; init; }
    public List<string> EvidenceUrls { get; init; } = [];
    public double Confidence { get; init; }
    public bool Urgent { get; init; }
    public string? PersonalSignalException { get; init; }

    public void Validate()
    {
        if (SchemaVersion != 1)
            throw new InvalidOperationException("Unsupported triage schema version.");
        ArgumentException.ThrowIfNullOrWhiteSpace(Summary);
        if (Reasons.Count == 0 || Reasons.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Triage requires nonempty evidence-backed reasons.");
        if (!double.IsFinite(Confidence) || Confidence is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(Confidence));
    }
}
