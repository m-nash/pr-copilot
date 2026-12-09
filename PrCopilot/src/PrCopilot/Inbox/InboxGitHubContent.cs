// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxGitHubContent(
    string Id, string Body, string Url, InboxGitHubActor? Author, DateTimeOffset RevisionAt,
    IReadOnlyList<InboxGitHubMention> Mentions);
