// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal interface IInboxStore : IDisposable
{
    string ProfileDirectory { get; }
    InboxAccount Account { get; }
    IReadOnlyList<InboxItem> ListItems();
    InboxItem GetItem(string itemId);
    InboxItem? UpsertEvidence(InboxEvidence evidence, DateTimeOffset now, TimeSpan? closedMentionWindow = null);
    int CloseQuietClosedItems(DateTimeOffset now, TimeSpan closedMentionWindow);
    InboxItem RecordTriage(string itemId, long expectedVersion, InboxTriageDecision decision, DateTimeOffset now);
    InboxItem ApplyCommand(InboxQueueCommand command, DateTimeOffset now);
    InboxEngagement ReserveEngagement(InboxEngagement engagement, long expectedVersion, bool userApproved, DateTimeOffset now);
    InboxEngagement GetEngagement(string engagementId);
    IReadOnlyList<InboxEngagement> ListEngagements();
    void SaveHandoff(string engagementId, string hash);
    void RecordLaunchFailure(string engagementId, string error, DateTimeOffset now);
    InboxEngagement ApplyReport(InboxWorkerReport report, DateTimeOffset now);
    InboxItem ClaimAutoReview(string itemId, long expectedVersion, string rule, InboxItemState state, DateTimeOffset now);
    InboxItem ReleaseAutoReview(string itemId, long expectedVersion, string reason, DateTimeOffset now);
    InboxItem IgnoreByRule(string itemId, long expectedVersion, string rule, string note, DateTimeOffset now);
    InboxItem RecordRuleCheck(string itemId, long expectedVersion, InboxRuleCheck check, DateTimeOffset now);
    IReadOnlyDictionary<string, DateTimeOffset> ChannelChecks();
    IReadOnlyDictionary<string, DateTimeOffset> ChannelCoverage();
    void RecordChannelCheck(string rule, DateTimeOffset at, DateTimeOffset? coveredThrough);
    InboxItem DeclineChannelRequest(string itemId, long expectedVersion, string rule, string reason, DateTimeOffset now);
    IReadOnlyDictionary<string, InboxTeamsWriteState> TeamsWrites();
    void IssueTeamsWrites(IReadOnlyDictionary<string, InboxTeamsWriteState> issued, DateTimeOffset now);
    InboxTeamsWriteState? RecordTeamsWrite(string id, bool ok, string? error, DateTimeOffset now);
    InboxItem ReleaseAutoClarify(string itemId, long expectedVersion, string? instructions, DateTimeOffset now);
    InboxItem ClarifyAutoReview(string itemId, long expectedVersion, string replies, DateTimeOffset now);
    InboxItem SkipAutoReview(string itemId, long expectedVersion, string reason, DateTimeOffset now);
    InboxItem ParkAutoReview(string itemId, long expectedVersion, string reason, DateTimeOffset now);
    InboxEngagement UpdateAutoEngagement(string engagementId, Func<InboxAutoReviewState, InboxAutoReviewState> update);
    InboxEngagement CompleteAutoReview(string engagementId, InboxAutoOutcome outcome, string summary,
        IReadOnlyList<string>? artifacts, DateTimeOffset now);
    DateTimeOffset AutoReviewEnabledSince(DateTimeOffset now);
    IReadOnlyDictionary<string, string> AutoReviewSkips();
    void AddAutoReviewSkip(string pullRequest, string reason);
    void EnqueueNotification(InboxNotification notification);
    IReadOnlyList<InboxNotification> PendingNotifications(DateTimeOffset now, int limit);
    void CompleteNotification(InboxNotification notification);
    void FailNotification(InboxNotification notification, string error, DateTimeOffset retryAt);
    InboxPollState ReadPollState();
    void WritePollState(InboxPollState state);
    IReadOnlyList<InboxActionRecord> ListHistory(string? itemId = null, int limit = 100);
    InboxTriageRecord? LastTriage(string itemId);
    DateTimeOffset MarkEvidenceBuilder(int version, DateTimeOffset now);
}
