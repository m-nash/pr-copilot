// Licensed under the MIT License.

using System.Text.Json.Serialization;

namespace PrCopilot.Inbox;

internal sealed record InboxGitHubReviewer
{
    [JsonPropertyName("__typename")]
    public string? TypeName { get; init; }
    public string? Login { get; init; }
    public string? Slug { get; init; }
    public InboxGitHubOrganization? Organization { get; init; }

    public string? Target => TypeName switch
    {
        "User" or "Bot" or "Mannequin" when !string.IsNullOrWhiteSpace(Login) => Login.ToLowerInvariant(),
        "Team" when !string.IsNullOrWhiteSpace(Slug) && !string.IsNullOrWhiteSpace(Organization?.Login) =>
            $"{Organization.Login}/{Slug}".ToLowerInvariant(),
        _ => null
    };
}
