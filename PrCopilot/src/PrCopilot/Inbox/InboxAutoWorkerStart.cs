// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed record InboxAutoWorkerStart(int ProcessId, DateTimeOffset StartedAt, string LogPath);
