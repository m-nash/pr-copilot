// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxNotificationPage
{
    public List<InboxNotification> Items { get; init; } = [];
    public string? NextPageUrl { get; init; }
    public string? LastModified { get; init; }
    public Dictionary<string, string> RateLimitHeaders { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public int PollIntervalSeconds { get; init; } = 60;
    public bool NotModified { get; init; }
}
