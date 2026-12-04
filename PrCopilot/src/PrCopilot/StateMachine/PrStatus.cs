// Licensed under the MIT License.

namespace PrCopilot.StateMachine;

/// <summary>
/// Everything a poll reads about a PR, before it is applied to the monitor state.
/// </summary>
public class PrStatus
{
    public PrInfo Info { get; set; } = new();
    public CheckRunResult Checks { get; set; } = new();
    public ReviewResult Reviews { get; set; } = new();

    /// <summary>Unresolved threads that need a response from the PR author.</summary>
    public List<CommentInfo> NeedsAction { get; set; } = [];

    /// <summary>Unresolved threads the PR author replied to last.</summary>
    public List<CommentInfo> WaitingForReply { get; set; } = [];

    public bool HasMergeConflict => !Info.Mergeable && Info.MergeableState == "dirty";
}
