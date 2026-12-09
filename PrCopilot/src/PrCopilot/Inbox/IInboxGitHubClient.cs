// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal interface IInboxGitHubClient
{
    Task<InboxAccount> GetAccountAsync(string host, CancellationToken cancellationToken);

    Task<InboxNotificationPage> GetNotificationsAsync(
        InboxAccount account, DateTimeOffset? since, string? pageUrl, string? lastModified,
        CancellationToken cancellationToken);

    Task<InboxEvidence> GetEvidenceAsync(
        InboxAccount account, InboxNotification notification, CancellationToken cancellationToken);

    Task<InboxEvidence> RefreshEvidenceAsync(
        InboxAccount account, InboxEvidence previous, CancellationToken cancellationToken);

    /// <summary>Reads a pull request that never produced a notification, such as one found by auto review discovery.</summary>
    Task<InboxEvidence> GetPullRequestEvidenceAsync(
        InboxAccount account, string repository, int number, CancellationToken cancellationToken);
}
