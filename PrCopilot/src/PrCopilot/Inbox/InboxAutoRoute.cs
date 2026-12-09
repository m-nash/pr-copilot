// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxAutoRoute(InboxAutoReviewRule Rule, InboxItemState State, bool Initial);
