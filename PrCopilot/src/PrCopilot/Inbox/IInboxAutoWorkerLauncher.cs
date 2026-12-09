// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal interface IInboxAutoWorkerLauncher
{
    /// <summary>Starts an unattended worker and returns as soon as its process exists.</summary>
    InboxAutoWorkerStart Start(InboxEngagement engagement, InboxAutoReviewOptions options);

    /// <summary>Continues an interrupted worker's own session, so the review picks up where it stopped.</summary>
    InboxAutoWorkerStart Resume(InboxEngagement engagement, InboxAutoReviewOptions options);

    /// <summary>Whether the recorded process is still the worker; the start time guards against a reused process ID.</summary>
    bool IsRunning(int processId, DateTimeOffset startedAt);

    void Stop(int processId, DateTimeOffset startedAt);
}
