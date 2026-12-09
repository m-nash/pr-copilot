// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxGitHubMention(string Target, bool IsTeam, bool IsQuoted);
