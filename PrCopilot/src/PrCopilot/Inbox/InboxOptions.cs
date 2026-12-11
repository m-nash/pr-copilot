// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxOptions
{
    public int TriageConcurrency { get; init; } = 8;
    public int PollIntervalSeconds { get; init; } = 60;
    public int LaunchAcknowledgmentSeconds { get; init; } = 120;
    public int ClosedMentionWindowDays { get; init; } = 30;
    public List<string> WorkerCommand { get; init; } = ["copilot"];
    public List<InboxRule> Rules { get; init; } = [];
    public InboxAutoReviewOptions AutoReview { get; init; } = new();

    public TimeSpan? ClosedMentionWindow => ClosedMentionWindowDays > 0 ? TimeSpan.FromDays(ClosedMentionWindowDays) : null;

    public InboxAutoReviewOptions EffectiveAutoReview() => AutoReview with
    {
        Rules = [.. Rules.Where(rule => rule.Action == InboxRule.AutoReviewAction), .. AutoReview.Rules]
    };

    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(TriageConcurrency, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(PollIntervalSeconds, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(LaunchAcknowledgmentSeconds, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(ClosedMentionWindowDays);
        if (WorkerCommand is not { Count: > 0 } || WorkerCommand.Any(string.IsNullOrWhiteSpace) ||
            WorkerCommand.Any(argument => argument.Contains(';') || argument.Any(char.IsControl)))
            throw new ArgumentException("workerCommand must be a nonempty command plus arguments without semicolons or control characters.");
        if (Rules is null || Rules.Any(rule => rule is null))
            throw new ArgumentException("rules must be a list of rule objects.");
        foreach (var rule in Rules)
        {
            rule.Validate();
            if (rule.Action == null)
                throw new ArgumentException($"Rule '{rule.Name}' needs an action, such as {InboxRule.AutoReviewAction}.");
        }
        if (AutoReview is null)
            throw new ArgumentException("autoReview must be an object when present.");
        AutoReview.Validate();
        var names = Rules.Concat(AutoReview.Rules).Select(rule => rule.Name).ToList();
        if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count)
            throw new ArgumentException("Rule names must be unique.");
        if (AutoReview.Enabled && EffectiveAutoReview().Rules.Count == 0)
            throw new ArgumentException($"autoReview.enabled requires at least one rule with action {InboxRule.AutoReviewAction}.");
    }
}
