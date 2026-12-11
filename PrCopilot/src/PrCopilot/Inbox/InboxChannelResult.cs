// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxChannelResult(List<string> Recorded, List<InboxChannelSkip> Skipped);
