// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxStartResult(bool OwnsManager, string ProfileDirectory, InboxSnapshot Snapshot, string? ViewerError,
    string? Warning);
