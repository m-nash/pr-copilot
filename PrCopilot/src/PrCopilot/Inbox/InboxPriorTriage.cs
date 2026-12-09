// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxPriorTriage(DateTimeOffset DecidedAt, InboxRecommendation Recommendation, string Summary,
    List<string> Reasons, string? PersonalSignalException);
