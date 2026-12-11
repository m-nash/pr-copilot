// Licensed under the MIT License.

using System.Text.RegularExpressions;

namespace PrCopilot.Inbox;

/// <summary>
/// Unattended GA-readiness reviews for pull requests that match a rule: an exact bot author, an anchored title pattern,
/// and a repository allowlist. The manager posts the only GitHub write, one COMMENT review per pass.
/// </summary>
internal sealed record InboxAutoReviewOptions
{
    private static readonly string[] Efforts = ["none", "minimal", "low", "medium", "high", "xhigh", "max"];

    public bool Enabled { get; init; }
    public bool Post { get; init; } = true;
    public int MaxConcurrent { get; init; } = 1;
    public int? MaxPerDay { get; init; }
    public int MaxAttemptsPerSignal { get; init; } = 2;
    public int MaxComments { get; init; } = 30;
    public int? MaxAiCredits { get; init; }
    public int WallClockMinutes { get; init; } = 60;
    public int AutomatedReviewWaitMinutes { get; init; } = 30;
    public int DiscoveryIntervalMinutes { get; init; } = 10;
    public string? Model { get; init; }
    public string? ReasoningEffort { get; init; }

    // Legacy location for autoReview rules. At runtime this holds every rule whose action is autoReview,
    // because InboxOptions.EffectiveAutoReview folds the top-level rules in.
    public List<InboxRule> Rules { get; init; } = [];
    public List<string> AutomatedReviewWorkflows { get; init; } = ["Copilot code review"];
    public List<string> AutomatedReviewers { get; init; } = ["copilot-pull-request-reviewer"];

    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxConcurrent, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxConcurrent, 4);
        if (MaxPerDay is < 1)
            throw new ArgumentOutOfRangeException(nameof(MaxPerDay), "autoReview.maxPerDay must be positive when set.");
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxAttemptsPerSignal, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxAttemptsPerSignal, 5);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxComments, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(MaxComments, 100);
        if (MaxAiCredits is < 1)
            throw new ArgumentOutOfRangeException(nameof(MaxAiCredits), "autoReview.maxAiCredits must be positive when set.");
        ArgumentOutOfRangeException.ThrowIfLessThan(WallClockMinutes, 5);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(WallClockMinutes, 480);
        ArgumentOutOfRangeException.ThrowIfNegative(AutomatedReviewWaitMinutes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(AutomatedReviewWaitMinutes, 480);
        ArgumentOutOfRangeException.ThrowIfLessThan(DiscoveryIntervalMinutes, 1);
        if (Model != null && (string.IsNullOrWhiteSpace(Model) || !Regex.IsMatch(Model, @"\A[A-Za-z0-9][A-Za-z0-9._-]*\z")))
            throw new ArgumentException("autoReview.model must be a model ID.");
        if (ReasoningEffort != null && !Efforts.Contains(ReasoningEffort, StringComparer.Ordinal))
            throw new ArgumentException($"autoReview.reasoningEffort must be one of {string.Join(", ", Efforts)}.");
        if (Rules is null || Rules.Any(rule => rule is null) || AutomatedReviewWorkflows is null || AutomatedReviewers is null ||
            AutomatedReviewWorkflows.Any(string.IsNullOrWhiteSpace) || AutomatedReviewers.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("autoReview rules, automatedReviewWorkflows, and automatedReviewers must be lists of nonempty entries.");
        foreach (var rule in Rules)
        {
            rule.Validate();
            if (rule.Action is not (null or InboxRule.AutoReviewAction))
                throw new ArgumentException($"Rule '{rule.Name}' under autoReview.rules can only have action {InboxRule.AutoReviewAction}.");
        }
    }

    public InboxRule? Match(InboxEvidence evidence) =>
        Enabled && evidence.IsPullRequest && evidence.State == "open"
            ? Rules.FirstOrDefault(rule => rule.Matches(evidence.Repository, evidence.Author, evidence.Title))
            : null;

    public bool IsAutomatedReviewer(string login) =>
        AutomatedReviewers.Any(reviewer => InboxRule.SameLogin(reviewer, login));

    public bool IsAutomatedWorkflow(string name) =>
        AutomatedReviewWorkflows.Any(workflow => string.Equals(workflow, name, StringComparison.OrdinalIgnoreCase));
}
