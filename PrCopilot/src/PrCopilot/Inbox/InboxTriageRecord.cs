// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxTriageRecord(long Generation, InboxTriageDecision Decision, DateTimeOffset DecidedAt);
