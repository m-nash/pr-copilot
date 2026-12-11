// Licensed under the MIT License.

namespace PrCopilot.Inbox;

/// <summary>A review channel the manager should read now: its posts changed since <c>DeltaPath</c>'s time.</summary>
internal sealed record InboxChannelCheck(string Rule, string Channel, string DeltaPath, List<string> Repositories,
    string? RequestFilter = null);
