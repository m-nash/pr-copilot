// Licensed under the MIT License.

using System.Text.Json;

namespace PrCopilot.Inbox;

/// <summary>
/// One exact Teams call the inbox handed the manager, written where a Work IQ write guard can find it, so the guard can let
/// that call through without prompting. The inbox removes it once the manager reports the call.
/// </summary>
internal sealed record InboxTeamsPreapproval
{
    public int SchemaVersion { get; init; } = 1;
    public required string Id { get; init; }
    /// <summary>The Work IQ operation: <c>do_action</c> or <c>create_entity</c>.</summary>
    public required string Operation { get; init; }
    public required string Path { get; init; }
    public required JsonElement Body { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
    public required string About { get; init; }
}
