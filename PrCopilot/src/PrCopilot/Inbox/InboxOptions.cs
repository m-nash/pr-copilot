// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxOptions
{
    public int TriageConcurrency { get; init; } = 8;
    public int PollIntervalSeconds { get; init; } = 60;
    public int LaunchAcknowledgmentSeconds { get; init; } = 120;
    public int ClosedMentionWindowDays { get; init; } = 30;
    public List<string> WorkerCommand { get; init; } = ["copilot"];
    public InboxAutoReviewOptions AutoReview { get; init; } = new();

    public TimeSpan? ClosedMentionWindow => ClosedMentionWindowDays > 0 ? TimeSpan.FromDays(ClosedMentionWindowDays) : null;

    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(TriageConcurrency, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(PollIntervalSeconds, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(LaunchAcknowledgmentSeconds, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(ClosedMentionWindowDays);
        if (WorkerCommand is not { Count: > 0 } || WorkerCommand.Any(string.IsNullOrWhiteSpace) ||
            WorkerCommand.Any(argument => argument.Contains(';') || argument.Any(char.IsControl)))
            throw new ArgumentException("workerCommand must be a nonempty command plus arguments without semicolons or control characters.");
        if (AutoReview is null)
            throw new ArgumentException("autoReview must be an object when present.");
        AutoReview.Validate();
    }
}
