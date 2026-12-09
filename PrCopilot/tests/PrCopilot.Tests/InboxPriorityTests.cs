// Licensed under the MIT License.

using PrCopilot.Inbox;

namespace PrCopilot.Tests;

public class InboxPriorityTests
{
    [Fact]
    public void PersonalMentionAndRereviewOutrankFirstRequest()
    {
        Assert.Equal(1, InboxPriority.Tier(Item(InboxSignalKind.PersonalMention)));
        Assert.Equal(1, InboxPriority.Tier(Item(InboxSignalKind.ReReviewRequest)));
        Assert.Equal(2, InboxPriority.Tier(Item(InboxSignalKind.ReviewRequest)));
    }

    [Fact]
    public void BroadTeamRequestIsNotAPersonalFirstReviewRequest()
    {
        var item = Item(InboxSignalKind.ReviewRequest, "owner/reviewers");
        Assert.Equal(3, InboxPriority.Tier(item));
    }

    [Fact]
    public void PinAndAgeOrderingDoNotResetOnGenericUpdates()
    {
        var older = Item(InboxSignalKind.PersonalMention);
        var newer = older with
        {
            Id = "newer",
            Signals = [older.Signals[0] with { CreatedAt = older.Signals[0].CreatedAt.AddHours(1) }]
        };
        var ordered = InboxPriority.Order([newer, older], DateTimeOffset.UtcNow);
        Assert.Equal(older.Id, ordered[0].Id);
        ordered = InboxPriority.Order([older, newer with { PinOrder = 0 }], DateTimeOffset.UtcNow);
        Assert.Equal("newer", ordered[0].Id);
    }

    [Fact]
    public void AcknowledgedPersonalMentionDoesNotKeepPromotingUnrelatedWork()
    {
        var item = Item(InboxSignalKind.PersonalMention) with { AcknowledgedGeneration = 1 };
        Assert.Equal(3, InboxPriority.Tier(item));
    }

    private static InboxItem Item(InboxSignalKind kind, string target = "reviewer")
    {
        var evidence = InboxCoordinatorFixture.Evidence();
        return new InboxItem
        {
            Id = evidence.Id, Evidence = evidence, Generation = 1,
            FirstSeenAt = evidence.UpdatedAt, LastSeenAt = evidence.UpdatedAt,
            Signals = [evidence.Signals[0] with { Kind = kind, AsCodeOwner = false, Target = target, Generation = 1 }]
        };
    }
}
