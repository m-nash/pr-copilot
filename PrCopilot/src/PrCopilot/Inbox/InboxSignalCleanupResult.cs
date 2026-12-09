// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxSignalCleanupResult(string ItemId, int BeforeBytes, int AfterBytes);
