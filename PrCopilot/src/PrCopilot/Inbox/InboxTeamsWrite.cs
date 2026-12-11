// Licensed under the MIT License.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace PrCopilot.Inbox;

/// <summary>
/// A Teams call the manager makes for the inbox exactly as given, such as 👀 on a review request the inbox took.
/// Only Copilot sessions can reach Teams, so the server composes the call and the manager makes it.
/// </summary>
internal sealed record InboxTeamsWrite
{
    public required string Id { get; init; }
    /// <summary><c>workiq-do_action</c> with <see cref="ActionUrl"/>, or <c>workiq-create_entity</c> with <see cref="ParentUrl"/>.</summary>
    public required string Tool { get; init; }
    public string? ActionUrl { get; init; }
    public string? ParentUrl { get; init; }
    public required JsonElement JsonBody { get; init; }
    public required string About { get; init; }
    /// <summary>The reply was handed out before without a result, so it may already be in the thread at <see cref="CheckUrl"/>.</summary>
    public bool CheckFirst { get; init; }
    public string? CheckUrl { get; init; }
    [JsonIgnore]
    public string ItemId { get; init; } = "";
    [JsonIgnore]
    public string SignalId { get; init; } = "";
    [JsonIgnore]
    public string Kind { get; init; } = "";
}
