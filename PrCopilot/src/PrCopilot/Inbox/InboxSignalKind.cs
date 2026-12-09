// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal enum InboxSignalKind
{
    PersonalMention,
    TeamMention,
    ReviewRequest,
    ReReviewRequest,
    FollowUp,
    Uncertain,
    AutoReview
}
