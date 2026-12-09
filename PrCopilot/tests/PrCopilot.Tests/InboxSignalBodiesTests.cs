// Licensed under the MIT License.

using PrCopilot.Inbox;

namespace PrCopilot.Tests;

public class InboxSignalBodiesTests
{
    [Fact]
    public void KeepsOneBodyPerSharedRevisionAmongMentionSignals()
    {
        var body = new string('x', 100);
        var signals = new[]
        {
            Mention("mention:c1:typespec/openapi", body, InboxSignalKind.TeamMention),
            Mention("mention:c1:typespec/sse", body, InboxSignalKind.TeamMention),
            Mention("mention:c1:azure-tools/typespec-autorest", body, InboxSignalKind.TeamMention)
        };
        var result = InboxSignalBodies.Deduplicate(signals);
        Assert.Equal(3, result.Count);
        Assert.Single(result, s => s.Body == body);
        Assert.Equal(2, result.Count(s => s.Body == ""));
        // Deterministic: the alphabetically-first Id keeps the body.
        Assert.Equal(body, result.Single(s => s.Id == "mention:c1:azure-tools/typespec-autorest").Body);
    }

    [Fact]
    public void DoesNotDeduplicateAcrossDifferentRevisions()
    {
        var signals = new[]
        {
            Mention("mention:c1:a", "body-one", InboxSignalKind.PersonalMention, revision: "rev-1"),
            Mention("mention:c2:b", "body-two", InboxSignalKind.PersonalMention, revision: "rev-2")
        };
        var result = InboxSignalBodies.Deduplicate(signals);
        Assert.Equal(2, result.Count(s => s.Body.Length > 0));
    }

    [Fact]
    public void NeverDeduplicatesReviewRequestSignalsEvenWithAnIncidentalSharedRevision()
    {
        var shared = "same-revision";
        var signals = new[]
        {
            new InboxSignal
            {
                Id = "review-request:1", Revision = shared, Kind = InboxSignalKind.ReviewRequest,
                CreatedAt = DateTimeOffset.UnixEpoch, Url = "https://example.invalid", Body = "Review requested."
            },
            new InboxSignal
            {
                Id = "review-request:2", Revision = shared, Kind = InboxSignalKind.ReReviewRequest,
                CreatedAt = DateTimeOffset.UnixEpoch, Url = "https://example.invalid", Body = "Review requested."
            }
        };
        var result = InboxSignalBodies.Deduplicate(signals);
        Assert.All(result, s => Assert.Equal("Review requested.", s.Body));
    }

    [Fact]
    public void CapsAnOverlongSingleBodyRegardlessOfKind()
    {
        var oversized = new string('y', InboxSignalBodies.MaxBodyLength + 500);
        var result = InboxSignalBodies.Deduplicate([Mention("mention:c1:a", oversized, InboxSignalKind.PersonalMention)]);
        Assert.Equal(InboxSignalBodies.MaxBodyLength, Assert.Single(result).Body.Length);
    }

    [Fact]
    public void IsIdempotent()
    {
        var body = new string('z', 50);
        var signals = new[]
        {
            Mention("mention:c1:a", body, InboxSignalKind.TeamMention),
            Mention("mention:c1:b", body, InboxSignalKind.TeamMention)
        };
        var once = InboxSignalBodies.Deduplicate(signals);
        var twice = InboxSignalBodies.Deduplicate(once);
        Assert.Equal(InboxJson.Serialize(once), InboxJson.Serialize(twice));
    }

    private static InboxSignal Mention(string id, string body, InboxSignalKind kind, string revision = "shared-revision") => new()
    {
        Id = id,
        Revision = revision,
        Kind = kind,
        CreatedAt = DateTimeOffset.UnixEpoch,
        Url = "https://example.invalid",
        Body = body
    };
}
