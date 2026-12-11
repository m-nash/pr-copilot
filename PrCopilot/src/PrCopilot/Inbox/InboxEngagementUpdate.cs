// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxEngagementUpdate(string EngagementId, string ItemId, InboxWorkerStatus Status, string? Summary,
    string? LaunchError, string? Pull = null, string? Url = null, string? Title = null, bool Auto = false, string? Origin = null);
