// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxGitHubGraphData
{
    public InboxGitHubViewer? Viewer { get; init; }
    public InboxGitHubRepository? Repository { get; init; }
    public List<InboxGitHubComment?>? Nodes { get; init; }
}
