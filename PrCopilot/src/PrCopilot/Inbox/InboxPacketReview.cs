// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxPacketReview(string Author, string State, DateTimeOffset SubmittedAt, bool OnCurrentHead, string Body);
