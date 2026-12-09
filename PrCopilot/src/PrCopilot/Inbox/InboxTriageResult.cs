// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxTriageResult(string? ItemId, bool Success, long? Version, InboxItemState? State, string? Error);
