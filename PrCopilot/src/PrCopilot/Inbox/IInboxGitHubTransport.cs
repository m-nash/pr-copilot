// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal interface IInboxGitHubTransport
{
    Task<InboxGitHubResponse> SendAsync(InboxGitHubRequest request, CancellationToken cancellationToken);
}
