// Licensed under the MIT License.

using System.Text.Json.Serialization;

namespace PrCopilot.Inbox;

internal sealed record InboxGitHubActor
{
    public string? Login { get; init; }
    public string? Type { get; init; }
    [JsonPropertyName("__typename")]
    public string? TypeName { get; init; }
    public bool IsBot => Type == "Bot" || TypeName == "Bot" ||
        Login?.EndsWith("[bot]", StringComparison.OrdinalIgnoreCase) == true;
}
