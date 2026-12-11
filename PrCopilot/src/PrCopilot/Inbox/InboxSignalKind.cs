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
    AutoReview,
    /// <summary>Someone asked for a review in a Teams channel a rule watches; synthetic, so evidence refreshes never deactivate it.</summary>
    ChannelRequest
}
