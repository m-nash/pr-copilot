// Licensed under the MIT License.

namespace PrCopilot.Inbox;

/// <summary>One channel post, as the manager read it, and the pull requests it asks to have reviewed.</summary>
internal sealed record InboxChannelRequest
{
    public required string MessageId { get; init; }
    public required string MessageUrl { get; init; }
    public required DateTimeOffset PostedAt { get; init; }
    public required string Requester { get; init; }
    public List<string> PullRequests { get; init; } = [];
    public string Excerpt { get; init; } = "";

    public void Validate()
    {
        if (!IsMessageId(MessageId))
            throw new ArgumentException("Each channel request needs the post's messageId.");
        if (!Uri.TryCreate(MessageUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0)
            throw new ArgumentException("Each channel request needs the post's https webUrl as messageUrl.");
        if (string.IsNullOrWhiteSpace(Requester) || Requester.Any(char.IsControl))
            throw new ArgumentException("Each channel request needs the requester's display name.");
        if (PullRequests is null || PullRequests.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("pullRequests must be a list of pull request links.");
    }

    // The ID becomes part of the Teams paths the inbox replies on, so it can't carry separators.
    public static bool IsMessageId(string? id) =>
        id is { Length: > 0 and <= 200 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');
}
