// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal enum InboxItemState
{
    NeedsTriage,
    ShouldAddress,
    Watching,
    Launching,
    Active,
    AwaitingUser,
    WaitingExternal,
    Done,
    Dismissed,
    AutoPending,
    AutoClarify
}
