// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal enum InboxQueueOperation
{
    Pin,
    Unpin,
    Snooze,
    Unsnooze,
    Dismiss,
    Reopen,
    MarkDone,
    Retry
}
