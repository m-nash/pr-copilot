// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxActionRecord(long Id, string ItemId, string Action, string Detail, DateTimeOffset CreatedAt);
