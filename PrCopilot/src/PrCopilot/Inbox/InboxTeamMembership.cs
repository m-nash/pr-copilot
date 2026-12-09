// Licensed under the MIT License.

namespace PrCopilot.Inbox;

/// <summary>
/// The authenticated user's teams, including parent teams joined through nesting. When
/// <see cref="IsKnown"/> is false, membership was unreadable or partial, so teams outside
/// <see cref="Teams"/> may still apply and must stay explicit uncertainty.
/// </summary>
internal sealed record InboxTeamMembership(IReadOnlySet<string> Teams, bool IsKnown, string? Problem = null)
{
    public static InboxTeamMembership Unread { get; } = new(new HashSet<string>(StringComparer.OrdinalIgnoreCase), false);

    public bool Contains(string team) => Teams.Contains(team);
}
