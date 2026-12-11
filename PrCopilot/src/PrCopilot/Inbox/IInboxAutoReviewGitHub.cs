// Licensed under the MIT License.

namespace PrCopilot.Inbox;

/// <summary>
/// GitHub access for unattended work: auto review and rule checks. Unlike the read-only inbox client, it can post one
/// review, and only the manager's broker calls that after validating the worker's submission.
/// </summary>
internal interface IInboxAutoReviewGitHub
{
    Task<InboxAutoReviewData.PullRequest> GetPullRequestAsync(InboxAccount account, string repository, int number,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<InboxAutoReviewData.WorkflowRun>> GetWorkflowRunsAsync(InboxAccount account, string repository,
        string headSha, CancellationToken cancellationToken);

    Task<IReadOnlyList<InboxAutoReviewData.SearchHit>> SearchOpenPullRequestsAsync(InboxAccount account, string repository,
        string author, CancellationToken cancellationToken);

    Task<InboxAutoReviewData.Conversation> GetConversationAsync(InboxAccount account, string repository, int number,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<InboxAutoReviewData.ChangedFile>> GetFilesAsync(InboxAccount account, string repository, int number,
        CancellationToken cancellationToken);

    Task<string> GetDefaultBranchHeadAsync(InboxAccount account, string repository, CancellationToken cancellationToken);

    /// <summary>Each path's blob SHA at the commit, or null where the commit has no file at that path.</summary>
    Task<IReadOnlyDictionary<string, string?>> GetBlobShasAsync(InboxAccount account, string repository, string commit,
        IReadOnlyCollection<string> paths, CancellationToken cancellationToken);

    Task<InboxAutoReviewData.PostedReview> PostReviewAsync(InboxAccount account, string repository, int number,
        InboxAutoReviewData.ReviewPost review, CancellationToken cancellationToken);

    Task<InboxAutoReviewData.PostedReview?> FindReviewAsync(InboxAccount account, string repository, int number, string marker,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<InboxAutoReviewData.PostedComment>> GetReviewCommentsAsync(InboxAccount account, string repository,
        int number, long reviewId, CancellationToken cancellationToken);
}
