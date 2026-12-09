// Licensed under the MIT License.

using PrCopilot.Inbox;

namespace PrCopilot.Tests;

public class InboxContractTests
{
    [Fact]
    public void DefaultConcurrencyIsEight() => Assert.Equal(8, new InboxOptions().TriageConcurrency);

    [Fact]
    public void RejectsUnknownProtocolFields()
    {
        Assert.Throws<System.Text.Json.JsonException>(() =>
            InboxJson.Deserialize<InboxOptions>("""{"triageConcurrency":8,"autoEngage":true}"""));
    }

    [Fact]
    public void RejectsIntegerEnumValues()
    {
        Assert.Throws<System.Text.Json.JsonException>(() =>
            InboxJson.Deserialize<InboxQueueCommand>("""{"itemId":"item","expectedVersion":1,"operation":6}"""));
    }

    [Fact]
    public void TriageRequiresReasons()
    {
        var decision = new InboxTriageDecision
        {
            Recommendation = InboxRecommendation.Watch,
            Summary = "Routine change",
            Reasons = []
        };
        Assert.Throws<ArgumentException>(decision.Validate);
    }

    [Fact]
    public void WorkerCannotReportLaunching()
    {
        var report = new InboxWorkerReport
        {
            EngagementId = Guid.NewGuid().ToString(),
            WorkerSessionId = Guid.NewGuid().ToString(),
            SignalGeneration = 1,
            Sequence = 1,
            Status = InboxWorkerStatus.Launching,
            Summary = "Not started"
        };
        Assert.Throws<ArgumentException>(report.Validate);
    }

    [Fact]
    public void SourceUpdateTimestampAloneDoesNotInvalidateTriage()
    {
        var evidence = Evidence();
        Assert.Equal(evidence.Fingerprint(), (evidence with { UpdatedAt = evidence.UpdatedAt.AddHours(1) }).Fingerprint());
    }

    internal static InboxEvidence Evidence(string id = "item") => new()
    {
        Id = id,
        Repository = "owner/repo",
        Number = 42,
        IsPullRequest = true,
        Author = "author",
        Title = "A pull request",
        Url = "https://github.com/owner/repo/pull/42",
        UpdatedAt = DateTimeOffset.Parse("2026-01-01T00:00:00Z")
    };
}
