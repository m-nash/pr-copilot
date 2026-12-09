// Licensed under the MIT License.

using System.Collections.Concurrent;
using PrCopilot.Inbox;

namespace PrCopilot.Tests;

internal sealed class InboxCoordinatorGitHubFake : IInboxGitHubClient
{
    private int _active;
    private int _peak;
    private int _evidenceCalls;
    public InboxAccount Account { get; } = new("github.com", "42", "reviewer");
    public ConcurrentQueue<(DateTimeOffset? Since, string? Page, string? Modified)> Calls { get; } = new();
    public Func<DateTimeOffset?, string?, string?, InboxNotificationPage> Notifications { get; set; } =
        (_, _, _) => new InboxNotificationPage { NotModified = true };
    public Func<InboxNotification, CancellationToken, Task<InboxEvidence>> Evidence { get; set; } =
        (notification, _) => Task.FromResult(InboxCoordinatorFixture.Evidence(int.Parse(notification.ThreadId)));
    public int Peak => _peak;
    public int EvidenceCalls => _evidenceCalls;
    public ConcurrentQueue<string> Refreshed { get; } = new();

    public Task<InboxAccount> GetAccountAsync(string host, CancellationToken cancellationToken) => Task.FromResult(Account);

    public Task<InboxNotificationPage> GetNotificationsAsync(InboxAccount account, DateTimeOffset? since,
        string? pageUrl, string? lastModified, CancellationToken cancellationToken)
    {
        Calls.Enqueue((since, pageUrl, lastModified));
        return Task.FromResult(Notifications(since, pageUrl, lastModified));
    }

    public async Task<InboxEvidence> GetEvidenceAsync(InboxAccount account, InboxNotification notification, CancellationToken cancellationToken)
    {
        var active = Interlocked.Increment(ref _active);
        Interlocked.Increment(ref _evidenceCalls);
        int peak;
        do { peak = _peak; }
        while (active > peak && Interlocked.CompareExchange(ref _peak, active, peak) != peak);
        try { return await Evidence(notification, cancellationToken); }
        finally { Interlocked.Decrement(ref _active); }
    }

    public Func<InboxEvidence, InboxEvidence> Refresh { get; set; } = previous => previous;

    public Task<InboxEvidence> RefreshEvidenceAsync(InboxAccount account, InboxEvidence previous, CancellationToken cancellationToken)
    {
        Refreshed.Enqueue(previous.Id);
        return Task.FromResult(Refresh(previous));
    }

    public Func<string, int, InboxEvidence> PullRequestEvidence { get; set; } =
        (_, number) => InboxCoordinatorFixture.Evidence(number);

    public Task<InboxEvidence> GetPullRequestEvidenceAsync(InboxAccount account, string repository, int number,
        CancellationToken cancellationToken) => Task.FromResult(PullRequestEvidence(repository, number));
}
