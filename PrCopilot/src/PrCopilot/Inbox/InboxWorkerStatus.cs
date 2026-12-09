// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal enum InboxWorkerStatus
{
    Launching,
    Active,
    AwaitingUser,
    WaitingExternal,
    Completed,
    NoActionNeeded,
    Cancelled,
    Failed
}
