// Licensed under the MIT License.

namespace PrCopilot.StateMachine;

public class ReviewResult
{
    public List<ReviewInfo> Approvals { get; set; } = [];
    public List<ReviewInfo> StaleApprovals { get; set; } = [];

    /// <summary>Reviewers whose latest verdict requests changes.</summary>
    public List<ReviewInfo> ChangesRequested { get; set; } = [];

    /// <summary>
    /// Users who have submitted a review on this PR (any state: approved, commented, etc.).
    /// CI/infrastructure bots are excluded (via IsCiBot filter), but copilot-pull-request-reviewer[bot] is retained.
    /// Used to determine whether copilot has already reviewed, so we don't re-request.
    /// </summary>
    public HashSet<string> AllReviewAuthors { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
