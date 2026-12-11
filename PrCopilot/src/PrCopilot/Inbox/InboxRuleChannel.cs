// Licensed under the MIT License.

namespace PrCopilot.Inbox;

/// <summary>A Teams channel where people ask for reviews. The manager reads it, since only Copilot sessions can reach Teams.</summary>
internal sealed record InboxRuleChannel
{
    public required string TeamId { get; init; }
    public required string ChannelId { get; init; }
    public string? DisplayName { get; init; }
    public int IntervalMinutes { get; init; } = 30;
    /// <summary>Trusted inclusion criteria the manager applies before recording a channel's review requests.</summary>
    public string? RequestFilter { get; init; }

    // A method, not a property, so serializing a rule back into options.json never writes it.
    public string Label() => DisplayName ?? ChannelId;

    /// <summary>The Work IQ delta read of the channel's posts changed since a time: edits and reactions count as changes.</summary>
    public string DeltaPath(DateTimeOffset since) =>
        $"/teams/{TeamId}/channels/{ChannelId}/messages/delta?$filter=lastModifiedDateTime gt " +
        since.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);

    public void Validate(string rule)
    {
        if (!IsId(TeamId) || !IsId(ChannelId))
            throw new ArgumentException($"Rule '{rule}' needs the channel's teamId and channelId from Teams.");
        if (DisplayName != null && (string.IsNullOrWhiteSpace(DisplayName) || DisplayName.Any(char.IsControl)))
            throw new ArgumentException($"Rule '{rule}' has an invalid channel displayName.");
        if (IntervalMinutes is < 5 or > 1440)
            throw new ArgumentException($"Rule '{rule}' needs a channel intervalMinutes from 5 to 1440.");
        if (RequestFilter != null && (string.IsNullOrWhiteSpace(RequestFilter) || RequestFilter.Length > 2000))
            throw new ArgumentException($"Rule '{rule}' needs a nonempty channel requestFilter of at most 2000 characters.");
    }

    // Teams IDs such as 19:abc@thread.skype go into a path verbatim, so nothing that would end or extend it is allowed.
    private static bool IsId(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 200 &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or ':' or '@' or '.' or '_');
}
