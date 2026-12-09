// Licensed under the MIT License.

using System.ComponentModel;
using ModelContextProtocol.Server;
using PrCopilot.Inbox;
using PrCopilot.Services;

namespace PrCopilot.Tools;

[McpServerToolType]
public class InboxAutoReviewTools
{
    [McpServerTool(Name = "gh_inbox_auto_context"), Description("AUTO REVIEW worker call. Returns the pull request's whole conversation (every review, inline thread with replies, and issue comment, by any author) with the snapshotId and headSha that gh_inbox_submit_auto_review requires. Only for an AUTO REVIEW handoff envelope.")]
    public Task<string> AutoContext(string envelopePath, CancellationToken cancellationToken = default) =>
        CallAsync(envelopePath, InboxAutoOperation.Context, null, cancellationToken);

    [McpServerTool(Name = "gh_inbox_submit_auto_review"), Description("AUTO REVIEW worker call and the worker's only GitHub write. reviewJson is {snapshotId, headSha, coverage {complete, blockers}, comments [{path, line, startLine?, body}], generalFindings, summary}. The manager validates, dedupes, and posts one COMMENT review, or answers recheck, wait, or rejected for the worker to act on.")]
    public Task<string> SubmitAutoReview(string envelopePath, string reviewJson, CancellationToken cancellationToken = default) =>
        CallAsync(envelopePath, InboxAutoOperation.Submit, reviewJson, cancellationToken);

    [McpServerTool(Name = "gh_inbox_auto_release"), Description("Manager call for a triage packet that has autoReview: continue that item's automatic review at this exact version. Pass the user's answer to any question in the new signals as instructions. Only for packets with autoReview.")]
    public async Task<string> AutoRelease(string profileDirectory, string itemId, long expectedVersion, string? instructions = null,
        CancellationToken cancellationToken = default) =>
        InboxFlowTools.ItemReply(await InboxRuntime.SendAsync(profileDirectory, new InboxRpcRequest
        {
            Operation = InboxRpcOperation.AutoRelease,
            ItemId = itemId,
            ExpectedVersion = expectedVersion,
            Instructions = instructions
        }, cancellationToken));

    private static async Task<string> CallAsync(string envelopePath, InboxAutoOperation operation, string? reviewJson,
        CancellationToken cancellationToken)
    {
        var engagement = InboxHandoffFiles.ReadEnvelope(envelopePath).Engagement;
        if (engagement.Mode != InboxEngagementMode.Auto)
            return InboxJson.Serialize(new { action = "rejected", error = "This envelope is not an AUTO REVIEW engagement." });
        try
        {
            var response = await InboxAutoClient.SendAsync(engagement.ProfileDirectory, new InboxAutoRequest
            {
                Operation = operation,
                EngagementId = engagement.Id,
                WorkerSessionId = engagement.WorkerSessionId,
                SignalGeneration = engagement.SignalGeneration,
                ReviewJson = reviewJson
            }, cancellationToken);
            return response.Success && response.Result != null
                ? response.Result
                : InboxJson.Serialize(new { action = "error", error = response.Error ?? "The inbox manager returned no result." });
        }
        catch (Exception ex) when (ex is IOException or TimeoutException)
        {
            DebugLogger.Error("InboxAutoCall", ex);
            return InboxJson.Serialize(new
            {
                action = "manager_offline",
                error = ex.Message,
                message = "The inbox manager is not running. Report failed and stop; it will retry the review."
            });
        }
    }
}
