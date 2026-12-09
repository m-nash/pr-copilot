// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxPacketSignal(InboxSignalKind Kind, string Actor, string Target, DateTimeOffset CreatedAt,
    string Url, bool? AsCodeOwner, string? Body);
