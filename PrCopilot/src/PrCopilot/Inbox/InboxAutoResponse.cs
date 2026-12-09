// Licensed under the MIT License.

namespace PrCopilot.Inbox;

/// <summary>The manager's reply to an auto review call; <see cref="Result"/> is the JSON the worker reads.</summary>
internal sealed record InboxAutoResponse
{
    public bool Success { get; init; }
    public string? Error { get; init; }
    public string? Result { get; init; }
}
