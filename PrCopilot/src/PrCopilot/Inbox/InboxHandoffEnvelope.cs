// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxHandoffEnvelope
{
    public int SchemaVersion { get; init; } = 1;
    public required InboxEngagement Engagement { get; init; }
    public required InboxItem Item { get; init; }
    public required InboxAccount Account { get; init; }
    public IReadOnlyList<InboxEngagement> History { get; init; } = [];
}
