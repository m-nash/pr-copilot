// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxQuery
{
    public string View { get; init; } = "all";
    public string? Search { get; init; }
    public int Offset { get; init; }
    public int Limit { get; init; } = 100;

    public void Validate()
    {
        if (View is not ("all" or "ready" or "triage" or "active" or "watch" or "history" or "snoozed" or "auto"))
            throw new ArgumentException("View must be all, ready, triage, active, watch, history, snoozed, or auto.");
        ArgumentOutOfRangeException.ThrowIfNegative(Offset);
        ArgumentOutOfRangeException.ThrowIfLessThan(Limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Limit, 500);
    }

    public bool Includes(InboxItem item, DateTimeOffset now)
    {
        if (!string.IsNullOrWhiteSpace(Search) &&
            !$"{item.Id} {item.Evidence.Repository} #{item.Evidence.Number} {item.Evidence.Title} {item.Decision?.Summary}"
                .Contains(Search, StringComparison.OrdinalIgnoreCase))
            return false;

        return View switch
        {
            "ready" => item.State == InboxItemState.ShouldAddress && !item.IsSnoozed(now),
            "triage" => item.State == InboxItemState.NeedsTriage && !item.IsSnoozed(now),
            "active" => item.ActiveEngagementId != null,
            "watch" => item.State is InboxItemState.Watching or InboxItemState.WaitingExternal,
            "history" => item.State is InboxItemState.Done or InboxItemState.Dismissed,
            "snoozed" => item.IsSnoozed(now),
            "auto" => item.Auto != null && (item.State is InboxItemState.AutoPending or InboxItemState.AutoClarify ||
                item.ActiveEngagementId != null),
            _ => true
        };
    }
}
