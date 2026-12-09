// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxSignal
{
    public required string Id { get; init; }
    public required string Revision { get; init; }
    public required InboxSignalKind Kind { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required string Url { get; init; }
    public string Actor { get; init; } = "";
    public string Target { get; init; } = "";
    public string Body { get; init; } = "";
    public bool? AsCodeOwner { get; init; }
    public bool IsActive { get; init; } = true;
    public long Generation { get; init; }

    public string Key => InboxJson.Hash($"{Id}\n{Revision}");
}
