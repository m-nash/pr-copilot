// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal enum InboxRpcOperation
{
    Snapshot,
    GetItem,
    GetEngagement,
    History,
    Command,
    Triage,
    Engage,
    ResumeWorker,
    CancelEngagement,
    Report,
    Refresh,
    Stop,
    AutoRelease
}
