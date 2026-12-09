// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxAttention(string Id, string Repository, int Number, string Title, string Url, string? Summary,
    bool Urgent, int PriorityTier, DateTimeOffset WaitingSince);
