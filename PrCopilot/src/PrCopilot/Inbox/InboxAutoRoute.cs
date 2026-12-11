// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxAutoRoute(InboxRule Rule, InboxItemState State, bool Initial);
