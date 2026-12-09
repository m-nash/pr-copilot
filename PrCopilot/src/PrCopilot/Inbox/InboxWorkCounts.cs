// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxWorkCounts(int Ready, int Triage, int AwaitingRefresh, int Watching, int Active, int History,
    int Auto = 0);
