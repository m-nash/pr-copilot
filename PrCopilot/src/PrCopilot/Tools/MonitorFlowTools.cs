// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using PrCopilot.Services;
using PrCopilot.StateMachine;
using PrCopilot.Viewer;

namespace PrCopilot.Tools;

/// <summary>
/// MCP tools for the PR monitor state machine.
/// 3 tools: pr_monitor_start, pr_monitor_next_step, pr_monitor_stop.
/// The agent calls pr_monitor_next_step in a loop — it blocks during polling
/// and returns instantly during active flows.
/// </summary>
[McpServerToolType]
public class MonitorFlowTools
{
    private static readonly ConcurrentDictionary<string, MonitorSession> _sessions = new();
    private static readonly ConcurrentDictionary<string, Lazy<Task<string>>> _initializations = new(StringComparer.Ordinal);
    private static readonly HashSet<string> _multiMonitorIds = new();
    private static readonly object _multiMonitorLock = new();
    private static readonly object _membershipLock = new();
    private static TaskCompletionSource _membershipChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static Task GetMembershipChangeTask()
    {
        lock (_membershipLock)
            return _membershipChanged.Task;
    }

    private static void NotifyMembershipChanged()
    {
        TaskCompletionSource changed;
        lock (_membershipLock)
        {
            changed = _membershipChanged;
            _membershipChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        changed.TrySetResult();
    }

    private static bool MembershipMatches(IReadOnlyDictionary<string, MonitorSession> sessions) =>
        sessions.Count == _sessions.Count &&
        sessions.All(pair => _sessions.TryGetValue(pair.Key, out var current) && ReferenceEquals(pair.Value, current));

    private static string RefreshSessionsAction() =>
        SerializeAction(new MonitorAction { Action = "refresh_sessions" });

    private static string ShortSha(string? sha) =>
        string.IsNullOrEmpty(sha) ? "(none)" : sha.Length <= 7 ? sha : sha[..7];
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    /// <summary>
    /// Serialize a MonitorAction to JSON.
    /// </summary>
    private static string SerializeAction(MonitorAction action)
    {
        return JsonSerializer.Serialize(action, _jsonOptions);
    }

    /// <summary>
    /// Attempt to handle an execute action server-side via sampling.
    /// If successful, sets state.SamplingCompletionEvent so the caller can feed
    /// the result back to the state machine. Returns false if the task is not
    /// sampling-eligible, or if sampling yields no usable explanation or reply,
    /// so the agent performs the task instead.
    /// </summary>
    private static async Task<bool> TryHandleViaSamplingAsync(
        McpServer server,
        MonitorState state,
        MonitorAction action,
        CancellationToken cancellationToken)
    {
        switch (action.Task)
        {
            case "explain_comment":
                {
                    var comment = action.Context as CommentInfo
                        ?? throw new InvalidOperationException("explain_comment action missing CommentInfo context");

                    // Retry once on parse failure (matches compose_reply behavior)
                    var explanation = await SamplingHelper.ExplainCommentAsync(server, comment, state, cancellationToken);
                    if (explanation == null)
                    {
                        var retryMaxTokens = SamplingHelper.StructuredResponseMaxTokens * 2;
                        DebugLogger.Log("Sampling", $"First explain attempt returned null — retrying with {retryMaxTokens} tokens");
                        explanation = await SamplingHelper.ExplainCommentAsync(server, comment, state, retryMaxTokens, cancellationToken);
                    }
                    if (explanation == null)
                    {
                        DebugLogger.Log("Sampling", "Explain failed after 2 attempts — returning explain_comment to the agent");
                        return false;
                    }

                    // Prefer the structured recommendation; fall back to the full explanation text if needed
                    if (!string.IsNullOrWhiteSpace(explanation.Recommendation))
                    {
                        state.LastRecommendation = explanation.Recommendation;
                    }
                    else if (!string.IsNullOrWhiteSpace(explanation.Explanation))
                    {
                        DebugLogger.Log("Sampling", "Explanation missing Recommendation; falling back to Explanation text");
                        state.LastRecommendation = explanation.Explanation;
                    }
                    else
                    {
                        DebugLogger.Log("Sampling", "Explanation and Recommendation are both empty — returning explain_comment to the agent");
                        return false;
                    }

                    state.SamplingCompletionEvent = "task_complete";
                    DebugLogger.Log("Sampling", $"Comment explained: type={explanation.RecommendationType}, rec={state.LastRecommendation.Truncate(100)}");
                    return true;
                }

            case "compose_reply":
                {
                    var comment = action.Context as CommentInfo
                        ?? throw new InvalidOperationException("compose_reply action missing CommentInfo context");

                    var completionEvent = state.PendingCompletionEvent ?? "comment_replied";
                    state.PendingCompletionEvent = null;

                    // Retry once on parse failure
                    var reply = await SamplingHelper.ComposeReplyAsync(server, comment, state, completionEvent, cancellationToken);
                    if (string.IsNullOrWhiteSpace(reply?.ReplyText))
                    {
                        var retryMaxTokens = SamplingHelper.StructuredResponseMaxTokens * 2;
                        DebugLogger.Log("Sampling", $"First compose attempt returned null/empty — retrying with {retryMaxTokens} tokens");
                        reply = await SamplingHelper.ComposeReplyAsync(server, comment, state, completionEvent, retryMaxTokens, cancellationToken);
                    }
                    if (string.IsNullOrWhiteSpace(reply?.ReplyText))
                    {
                        DebugLogger.Log("Sampling", "Compose failed after 2 attempts — returning compose_reply to the agent");
                        return false;
                    }

                    state.PendingReplyText = reply.ReplyText;
                    state.SamplingCompletionEvent = completionEvent;
                    DebugLogger.Log("Sampling", $"Reply composed: {reply.ReplyText.Truncate(100)}");
                    return true;
                }

            default:
                return false;
        }
    }

    /// <summary>
    /// Attempt to classify freeform text via sampling. If the text maps to a choice,
    /// returns the mapped choice value. If it's a custom instruction or sampling fails,
    /// returns null (caller should fall back to agent interpretation via BuildFreeformInterpretAction).
    /// </summary>
    private static async Task<string?> TryClassifyFreeformViaSamplingAsync(
        McpServer server,
        ElicitChoiceResult result,
        CancellationToken cancellationToken)
    {
        var classification = await SamplingHelper.ClassifyFreeformAsync(
            server,
            result.Value,
            result.OriginalQuestion ?? "",
            result.OriginalChoices,
            cancellationToken);

        return classification?.MapsToChoice;
    }

    /// <summary>
    /// Build an execute action for freeform text interpretation by the agent.
    /// Used when sampling classification returns null for a custom instruction, or when
    /// sampling classification fails (e.g., invalid JSON, exceptions) and the caller falls
    /// back to agent interpretation of the user's freeform text.
    /// </summary>
    private static MonitorAction BuildFreeformInterpretAction(ElicitChoiceResult result, MonitorState state, string? monitorId = null)
    {
        var choicesContext = result.OriginalChoices != null
            ? string.Join(", ", result.OriginalChoices.Select(c =>
            {
                var mapped = MonitorTransitions.ChoiceValueMap.TryGetValue(c, out var v) ? v : c;
                return $"'{c}' → {mapped}";
            }))
            : "none";

        var pathBInstructions = BuildFreeformPathBInstructions(state);

        return state.RememberAction(new MonitorAction
        {
            Action = "execute",
            MonitorId = monitorId,
            Task = "interpret_freeform",
            Instructions = $"The user typed: \"{result.Value}\". " +
                $"The original question was: \"{result.OriginalQuestion}\". " +
                $"The available choices were: [{choicesContext}]. " +
                "**Path A — clean choice match:** If the text cleanly maps to ONE of the available choices with NO extra instructions, " +
                "tell the user 'I'm interpreting this as [choice display text]' and call pr_monitor_next_step " +
                "with event='user_chose' and choice=<mapped_value>. " +
                pathBInstructions
        });
    }

    /// <summary>
    /// Build flow-specific Path B instructions for freeform interpretation.
    /// CI failure flow uses push_completed; comment flow uses comment_addressed.
    /// </summary>
    private static string BuildFreeformPathBInstructions(MonitorState state)
    {
        // CI failure flow — no comment context, use push_completed for code changes
        if (state.CiFailureFlow != CiFailureFlowState.None)
        {
            var ciContext = state.FailedChecks.Count > 0
                ? $" Failed checks: {string.Join(", ", state.FailedChecks.Select(f => f.Name))}."
                : "";
            return "**Path B — custom instruction:** If the text is a custom instruction that doesn't map to a single choice " +
                "(or has extra instructions beyond the choice), execute the user's request directly. " +
                "If the instruction involves code changes: STOP and present your changes to the user for review before committing — " +
                "honor the user's custom instructions for git workflow. Only commit/push after the user approves. " +
                "Then call pr_monitor_next_step with event='push_completed'." +
                ciContext +
                " If the instruction does NOT involve code changes, execute it and call pr_monitor_next_step with event='task_complete'. " +
                "If your analysis leads to a different or updated recommendation, include it via " +
                "data='{\"recommendation\": \"your updated recommendation\"}' so the next prompt reflects the updated analysis.";
        }

        // Comment flow — use comment_addressed for code changes, include comment context
        if (state.CommentFlow != CommentFlowState.None)
        {
            var commentContext = "";
            if (state.CurrentCommentIndex < state.UnresolvedComments.Count)
            {
                var c = state.UnresolvedComments[state.CurrentCommentIndex];
                commentContext = $" Active comment from {c.Author} on {c.FilePath}:{c.Line}: \"{c.Body}\". URL: {c.Url}.";
            }

            return "**Path B — custom instruction:** If the text is a custom instruction that doesn't map to a single choice " +
                "(or has extra instructions beyond the choice), execute the user's request directly. " +
                "If the instruction involves code changes: STOP and present your changes to the user for review before committing — " +
                "honor the user's custom instructions for git workflow. Only commit/push after the user approves. " +
                "After pushing, draft the reply text describing what was changed and link the commit " +
                $"(use `git rev-parse HEAD` to get the SHA, then format as {state.Owner}/{state.Repo}@SHA). " +
                "Do NOT post the reply yourself — pass it via data='{\"reply_text\": \"your reply\"}' in pr_monitor_next_step. " +
                "The server will post it to the correct review thread. " +
                "Then call pr_monitor_next_step with event='comment_addressed' and data containing reply_text." +
                commentContext +
                MonitorTransitions.CopilotFooter(state) +
                " If the instruction does NOT involve code changes: " +
                "If the instruction is to reply to the comment without changing code (e.g., clarification or pushback), " +
                "draft the reply text and pass it via data='{\"reply_text\": \"your reply\"}' in pr_monitor_next_step — " +
                "the server will post it. Then call pr_monitor_next_step with event='comment_replied' and data containing reply_text. " +
                "If the instruction is some other non-reply task (analysis, questions, etc.), execute it and call pr_monitor_next_step with event='task_complete'.";
        }

        if (state.LastTerminalState == TerminalStateType.MergeConflict && state.ActiveWaitingComment == null)
        {
            return "**Path B — custom instruction:** Execute the user's request. If it involves resolving this conflict, " +
                MonitorTransitions.BuildMergeTargetBranchInstructions(state) +
                " If it is an analysis-only request, do not change code; call pr_monitor_next_step with event='task_complete'.";
        }

        // No active flow — generic fallback
        return "**Path B — custom instruction:** If the text is a custom instruction that doesn't map to a single choice " +
            "(or has extra instructions beyond the choice), execute the user's request directly. " +
            "Then call pr_monitor_next_step with event='task_complete'.";
    }

    /// <summary>
    /// Write STOPPED lines to all active session logs so viewers close gracefully.
    /// Called from IHostApplicationLifetime.ApplicationStopping.
    /// </summary>
    public static void NotifyShutdown()
    {
        foreach (var kvp in _sessions)
        {
            try
            {
                var line = $"STOPPED|{DateTime.Now:hh:mm tt}|Server shutting down";
                File.AppendAllText(kvp.Value.State.LogFile, line + Environment.NewLine);
            }
            catch { }
            try
            {
                kvp.Value.StopPermanently();
                kvp.Value.Dispose();
            }
            catch { }
        }

        _sessions.Clear();
        NotifyMembershipChanged();
    }

    /// <summary>
    /// Auto-request a review from Copilot if available and not already requested/reviewed.
    /// Returns true if a review was successfully requested, false otherwise.
    /// Failures are non-critical (copilot may not be available for the repo).
    /// </summary>
    private static async Task<bool> TryRequestCopilotReviewAsync(MonitorState state, ReviewResult reviewResult)
    {
        // The bot's login varies by GitHub API context:
        //   Request reviewer API: "copilot-pull-request-reviewer[bot]"
        //   requested_reviewers response: "Copilot" (login field)
        //   REST /pulls/{n}/reviews: "copilot-pull-request-reviewer[bot]"
        // The no-[bot] alias is defensive — AllReviewAuthors comes from REST reviews,
        // but other code paths use GraphQL which may strip the [bot] suffix.
        const string copilotRequestName = "copilot-pull-request-reviewer[bot]";
        string[] copilotAliases = ["Copilot", "copilot-pull-request-reviewer[bot]", "copilot-pull-request-reviewer"];

        try
        {
            // Check if copilot has already submitted a review (any state)
            if (copilotAliases.Any(alias => reviewResult.AllReviewAuthors.Contains(alias)))
            {
                DebugLogger.Log("CopilotReview", "Copilot has already reviewed this PR — skipping request");
                return false;
            }

            // Check if copilot is already in the requested reviewers list
            var requestedReviewers = await PrStatusFetcher.FetchRequestedReviewersAsync(
                state.Repository, state.PrNumber);
            if (requestedReviewers == null)
            {
                DebugLogger.Log("CopilotReview", "Could not fetch requested reviewers (API failure) — skipping to avoid redundant requests");
                return false;
            }
            if (copilotAliases.Any(alias => requestedReviewers.Contains(alias)))
            {
                DebugLogger.Log("CopilotReview", "Copilot already in requested reviewers — skipping");
                return false;
            }

            // Request using the bot's full login name
            var (success, output) = await GitHubCliExecutor.RequestReviewAsync(
                state.Repository, state.PrNumber, copilotRequestName);

            if (!success)
            {
                DebugLogger.Log("CopilotReview", $"Copilot review request API failed: {output}");
                return false;
            }

            // GitHub API returns 200 even when a reviewer isn't valid for the repo —
            // it silently drops invalid names. Verify copilot was actually added.
            var postRequestReviewers = await PrStatusFetcher.FetchRequestedReviewersAsync(
                state.Repository, state.PrNumber);
            if (postRequestReviewers != null && copilotAliases.Any(alias => postRequestReviewers.Contains(alias)))
            {
                DebugLogger.Log("CopilotReview", "Copilot review requested and verified successfully");
                return true;
            }

            DebugLogger.Log("CopilotReview", "Copilot review request returned 200 but reviewer was not added — copilot likely not available for this repo");
            return false;
        }
        catch (Exception ex)
        {
            DebugLogger.Log("CopilotReview", $"Failed to request copilot review (non-critical): {ex}");
            return false;
        }
    }

    private const string ModeDescription =
        "'auto' handles comments, CI failures, merge conflicts, and merging without prompting, under the user's standing approval; " +
        "'interactive' prompts for each decision. Omit to keep the current mode; new monitors start interactive.";

    private static bool TryParseMode(string? mode, out bool? autoMode)
    {
        switch (mode?.Trim().ToLowerInvariant())
        {
            case null or "":
                autoMode = null;
                return true;
            case "auto":
                autoMode = true;
                return true;
            case "interactive":
                autoMode = false;
                return true;
            default:
                autoMode = null;
                return false;
        }
    }

    private static string InvalidModeResponse(string? mode) => JsonSerializer.Serialize(new
    {
        action = "error",
        message = $"Unknown mode '{mode}'. Use 'auto' or 'interactive', or omit mode to keep the current one."
    }, _jsonOptions);

    /// <summary>
    /// Apply the caller's mode after the shared initialization, so every concurrent start gets the mode it asked for,
    /// and report the resulting mode.
    /// </summary>
    private static string ApplyMode(string monitorId, bool? autoMode, string startResult)
    {
        if (!_sessions.TryGetValue(monitorId, out var session))
            return startResult;

        var state = session.State;
        if (autoMode is { } auto && state.AutoMode != auto)
        {
            state.AutoMode = auto;
            // A prompt that is already waiting is handed to auto mode when the agent reconnects.
            state.AutoModeSwitchPending = auto && state.PendingAction?.Action == "ask_user";
            DebugLogger.Log("PrMonitorStart", $"{monitorId}: switched to {(auto ? "auto" : "interactive")} mode");
        }

        if (JsonNode.Parse(startResult) is not JsonObject response)
            return startResult;
        response["mode"] = state.AutoMode ? "auto" : "interactive";
        return response.ToJsonString(_jsonOptions);
    }

    [McpServerTool(Name = "pr_monitor_start"), Description("Initialize PR monitoring. Fetches PR data, sets up log file, returns monitor_id. Call pr_monitor_next_step next.")]
    public async Task<string> PrMonitorStart(
        [Description("GitHub repository owner")] string owner,
        [Description("GitHub repository name")] string repo,
        [Description("Pull request number")] int prNumber,
        [Description("Session folder path for log/trigger/debug files")] string sessionFolder,
        [Description(ModeDescription)] string? mode = null,
        [Description("Hostname from the PR URL, such as msft.ghe.com. Omit for github.com.")] string? host = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryParseMode(mode, out var autoMode))
            return InvalidModeResponse(mode);
        if (!GitHubRepo.TryCreate(host, owner, repo, out var repository, out var repositoryError))
            return JsonSerializer.Serialize(new { action = "error", message = repositoryError }, _jsonOptions);

        var monitorId = MonitorIdFor(repository, prNumber);
        var initialization = _initializations.GetOrAdd(monitorId, key => new Lazy<Task<string>>(() =>
        {
            var task = InitializeAsync();
            // Canceled callers must not leave a shared initialization fault unobserved.
            _ = task.ContinueWith(completed => _ = completed.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return task;
        }));
        var result = await initialization.Value.WaitAsync(cancellationToken);
        return ApplyMode(monitorId, autoMode, result);

        async Task<string> InitializeAsync()
        {
            try
            {
                return await InitializeMonitorAsync(repository, prNumber, sessionFolder, CancellationToken.None);
            }
            finally
            {
                // Waiters must leave the claim in place until its owner finishes.
                _initializations.TryRemove(monitorId, out _);
            }
        }
    }

    internal static string MonitorIdFor(GitHubRepo repository, int prNumber) => $"pr-{repository.Slug}-{prNumber}";

    private async Task<string> InitializeMonitorAsync(
        GitHubRepo repository,
        int prNumber,
        string sessionFolder,
        CancellationToken cancellationToken)
    {
        var monitorId = MonitorIdFor(repository, prNumber);
        DebugLogger.Log("PrMonitorStart", $"Called: repository={repository.DisplayName}, pr={prNumber}");

        // If there's already an active session for this PR, reuse it.
        // This handles the Esc → resume case: the old poll loop is still alive,
        // so we just return the existing state without disrupting the viewer or log.
        while (_sessions.TryGetValue(monitorId, out var existing))
        {
            if (existing.IsStopped || existing.State.CurrentState == MonitorStateId.Stopped)
            {
                if (_sessions.TryRemove(new KeyValuePair<string, MonitorSession>(monitorId, existing)))
                {
                    NotifyMembershipChanged();
                    DebugLogger.Log("PrMonitorStart", $"Discarding stopped session for {monitorId}");
                    existing.StopPermanently();
                    existing.Dispose();
                }
                continue;
            }

            DebugLogger.Log("PrMonitorStart", $"Reusing existing session for {monitorId}");
            var s = existing.State;
            return JsonSerializer.Serialize(new
            {
                monitor_id = monitorId,
                pr_title = s.PrTitle,
                pr_url = s.PrUrl,
                checks = s.Checks,
                approvals = s.Approvals.Select(a => a.Author).ToList(),
                stale_approvals = s.StaleApprovals.Select(a => a.Author).ToList(),
                unresolved_comments = s.UnresolvedComments.Count,
                waiting_for_reply_comments = s.WaitingForReplyComments.Count,
                merge_conflict = s.HasMergeConflict,
                copilot_review_requested = false,
                message = $"Resuming existing monitor for PR #{prNumber}. Call pr_monitor_next_step with event='ready' to reconnect to pending work before polling."
            }, _jsonOptions);
        }

        cancellationToken.ThrowIfCancellationRequested();

        // Fetch all PR data
        var prInfo = await PrStatusFetcher.FetchPrInfoAsync(repository, prNumber);

        // Get the current authenticated GitHub user
        var currentUser = "";
        try
        {
            currentUser = await PrStatusFetcher.FetchCurrentUserAsync(repository.Host);
        }
        catch
        {
            currentUser = prInfo.Author; // fallback to PR author if gh fails
        }

        var checkResult = await PrStatusFetcher.FetchCheckRunsAsync(repository, prInfo.HeadSha);

        var reviewResult = await PrStatusFetcher.FetchReviewsAsync(repository, prNumber, prInfo.HeadSha);
        var allComments = await PrStatusFetcher.FetchAndCleanUnresolvedCommentsAsync(repository, prNumber, prInfo.Author, currentUser, reviewResult.Approvals);

        // Fetch branch protection conversation requirement (cached for session lifetime)
        var requiresConversationResolution = false;
        if (!string.IsNullOrEmpty(prInfo.BaseBranch))
        {
            requiresConversationResolution = await PrStatusFetcher.FetchRequiresConversationResolutionAsync(repository, prInfo.BaseBranch);
        }

        DebugLogger.Log("PrMonitorStart", $"Fetched: {checkResult.Counts.Total} checks ({checkResult.Counts.Failed} failed), {reviewResult.Approvals.Count} approvals, {allComments.Count} comments, conversationResolution={requiresConversationResolution}");

        // Build state
        var state = new MonitorState
        {
            Host = repository.Host,
            Owner = repository.Owner,
            Repo = repository.Name,
            PrNumber = prNumber,
            PrTitle = prInfo.Title,
            PrBody = prInfo.Body,
            PrUrl = prInfo.Url,
            PrAuthor = prInfo.Author,
            CurrentUser = currentUser,
            HeadSha = prInfo.HeadSha,
            HeadBranch = prInfo.HeadBranch,
            BaseBranch = prInfo.BaseBranch,
            SessionFolder = sessionFolder,
            CurrentState = MonitorStateId.Idle,
            Checks = checkResult.Counts,
            FailedChecks = checkResult.Failures,
            Approvals = reviewResult.Approvals,
            StaleApprovals = reviewResult.StaleApprovals,
            ChangesRequested = reviewResult.ChangesRequested,
            HasMergeConflict = !prInfo.Mergeable && prInfo.MergeableState == "dirty",
            UnresolvedComments = allComments.Where(c => !c.IsWaitingForReply).ToList(),
            WaitingForReplyComments = allComments.Where(c => c.IsWaitingForReply).ToList(),
            RequiresConversationResolution = requiresConversationResolution,
            LastPollTime = DateTime.UtcNow
        };

        // Initialize log file with enriched first line
        var logDir = Path.GetDirectoryName(state.LogFile);
        if (logDir != null && !Directory.Exists(logDir))
            Directory.CreateDirectory(logDir);

        // Initialize debug logger with PR-scoped path
        DebugLogger.Init(state.DebugLogFile);

        var headerLine = $"#{prNumber} - {prInfo.Title} | {prInfo.Url}";
        await File.WriteAllTextAsync(state.LogFile, headerLine + Environment.NewLine, cancellationToken);

        // Write initial STATUS line
        var statusLine = BuildStatusLine(state);
        await File.AppendAllTextAsync(state.LogFile, statusLine + Environment.NewLine, cancellationToken);

        // Store session
        var session = new MonitorSession
        {
            State = state
        };
        session.StartTriggerWatcher(state.TriggerFile);
        _sessions[monitorId] = session;
        NotifyMembershipChanged();

        // Write server PID file so the viewer can detect if the server dies ungracefully
        var serverPidFile = state.LogFile + ".server.pid";
        try
        {
            await File.WriteAllTextAsync(serverPidFile, Environment.ProcessId.ToString(), cancellationToken);
        }
        catch (Exception ex)
        {
            DebugLogger.Log("PrMonitorStart", $"Failed to write server PID file to '{serverPidFile}': {ex}");
            try
            {
                File.WriteAllText(serverPidFile, Environment.ProcessId.ToString());
            }
            catch (Exception fallbackEx)
            {
                DebugLogger.Log("PrMonitorStart", $"Fallback sync write of server PID file also failed: {fallbackEx}");
            }
        }

        // Launch viewer if not already running
        LaunchViewerIfNeeded(state);
        DebugLogger.Log("PrMonitorStart", $"Session stored, viewer checked, returning monitor_id={monitorId}");

        // Auto-request copilot review if not already requested/reviewed on this PR
        var copilotRequested = await TryRequestCopilotReviewAsync(state, reviewResult);

        return JsonSerializer.Serialize(new
        {
            monitor_id = monitorId,
            pr_title = prInfo.Title,
            pr_url = prInfo.Url,
            checks = checkResult.Counts,
            approvals = reviewResult.Approvals.Select(a => a.Author).ToList(),
            stale_approvals = reviewResult.StaleApprovals.Select(a => a.Author).ToList(),
            unresolved_comments = state.UnresolvedComments.Count,
            waiting_for_reply_comments = state.WaitingForReplyComments.Count,
            merge_conflict = state.HasMergeConflict,
            copilot_review_requested = copilotRequested,
            message = $"Monitoring initialized for PR #{prNumber}. Call pr_monitor_next_step with event='ready' to begin."
        }, _jsonOptions);
    }

    [McpServerTool(Name = "pr_monitor_start_all"), Description("Initialize monitoring for all open PRs authored by or assigned to the current user. Fetches user's PRs, sets up sessions, returns monitor IDs. Call pr_monitor_next_step with monitorId='all' next.")]
    public async Task<string> PrMonitorStartAll(
        [Description("Session folder path for log/trigger/debug files")] string sessionFolder,
        [Description("GitHub username. If not provided, auto-detected from gh CLI auth.")] string? githubUser = null,
        [Description(ModeDescription)] string? mode = null,
        CancellationToken cancellationToken = default)
    {
        DebugLogger.Log("PrMonitorStartAll", $"Called: user={githubUser ?? "(auto-detect)"}, sessionFolder={sessionFolder}, mode={mode ?? "(keep)"}");
        if (!TryParseMode(mode, out _))
            return InvalidModeResponse(mode);

        // Auto-detect user if not provided
        if (string.IsNullOrEmpty(githubUser))
        {
            try
            {
                githubUser = await PrStatusFetcher.FetchCurrentUserAsync(GitHubRepo.DefaultHost);
                DebugLogger.Log("PrMonitorStartAll", $"Auto-detected user: {githubUser}");
            }
            catch (Exception ex)
            {
                DebugLogger.Error("PrMonitorStartAll", ex);
                return JsonSerializer.Serialize(new
                {
                    action = "error",
                    message = "Could not detect your GitHub username. Please ask the user for their GitHub username and pass it as the githubUser parameter."
                }, _jsonOptions);
            }
        }

        // Fetch all open PRs
        var prs = await PrStatusFetcher.FetchUserPrsAsync(githubUser);
        if (prs.Count == 0)
        {
            return JsonSerializer.Serialize(new
            {
                action = "stop",
                message = $"No open PRs found for user '{githubUser}'."
            }, _jsonOptions);
        }

        DebugLogger.Log("PrMonitorStartAll", $"Found {prs.Count} open PRs for {githubUser}");

        // Initialize each PR by calling PrMonitorStart
        var results = new List<object>();
        var monitorIds = new List<string>();
        var failures = new List<object>();
        foreach (var pr in prs)
        {
            try
            {
                var start = JsonNode.Parse(await PrMonitorStart(pr.Owner, pr.Repo, pr.Number, sessionFolder, mode, cancellationToken: cancellationToken));
                if (start?["action"]?.GetValue<string>() == "error")
                {
                    failures.Add(new { repo = $"{pr.Owner}/{pr.Repo}", pr_number = pr.Number, error = start["message"]?.GetValue<string>() });
                    continue;
                }

                var monitorId = MonitorIdFor(new GitHubRepo(GitHubRepo.DefaultHost, pr.Owner, pr.Repo), pr.Number);
                monitorIds.Add(monitorId);
                results.Add(new
                {
                    monitor_id = monitorId,
                    repo = $"{pr.Owner}/{pr.Repo}",
                    pr_number = pr.Number,
                    title = pr.Title,
                    url = pr.Url
                });
                DebugLogger.Log("PrMonitorStartAll", $"Initialized {monitorId}: {pr.Title}");
            }
            catch (Exception ex)
            {
                DebugLogger.Error("PrMonitorStartAll", ex);
                failures.Add(new { repo = $"{pr.Owner}/{pr.Repo}", pr_number = pr.Number, error = ex.Message });
            }
        }

        if (results.Count == 0)
        {
            return JsonSerializer.Serialize(new
            {
                action = "stop",
                message = "Failed to initialize monitoring for any PRs.",
                failures
            }, _jsonOptions);
        }

        lock (_multiMonitorLock)
        {
            foreach (var id in monitorIds)
                _multiMonitorIds.Add(id);
        }

        return JsonSerializer.Serialize(new
        {
            monitor_ids = monitorIds,
            prs = results,
            failures = failures.Count > 0 ? failures : null,
            message = $"Monitoring initialized for {results.Count} PR(s). Call pr_monitor_next_step with monitorId='all' and event='ready' to begin."
        }, _jsonOptions);
    }

    [McpServerTool(Name = "pr_monitor_next_step"), Description("The one tool the agent calls in a loop. Reports the result of the last action and gets the next instruction. May block for minutes/hours when in polling mode (zero tokens burned), or return instantly during active flows.")]
    public async Task<string> PrMonitorNextStep(
        [Description("Monitor ID from pr_monitor_start")] string monitorId,
        [Description("Event: ready (start/reconnect without completing pending work), user_chose, comment_addressed, comment_replied, comments_processed (auto mode), investigation_complete, push_completed, task_complete, needs_user (auto mode)")] string @event,
        [Description("User's choice (for user_chose events)")] string? choice = null,
        [Description("Event data as JSON string (findings, suggested_fix, etc.)")] string? data = null,
        McpServer server = null!,
        RequestContext<CallToolRequestParams> context = null!,
        CancellationToken cancellationToken = default)
    {
        if (monitorId == "all" && @event != "ready")
        {
            return SerializeAction(new MonitorAction
            {
                Action = "stop",
                Message = "When using monitorId='all', only event='ready' is supported. Use the specific PR monitorId for other events."
            });
        }
        while (true)
        {
            var membershipChanged = GetMembershipChangeTask();
            var result = await PrMonitorNextStepOwnedAsync(monitorId, @event, choice, data, server, context,
                membershipChanged, cancellationToken);
            if (monitorId != "all")
                return result;
            using var response = JsonDocument.Parse(result);
            if (response.RootElement.GetProperty("action").GetString() != "refresh_sessions")
                return result;
            DebugLogger.Log("NextStep", "Session membership changed; reacquiring multi-PR ownership");
        }
    }

    private async Task<string> PrMonitorNextStepOwnedAsync(
        string monitorId, string @event, string? choice, string? data, McpServer server,
        RequestContext<CallToolRequestParams> context, Task membershipChanged, CancellationToken cancellationToken)
    {
        KeyValuePair<string, MonitorSession>[] owned = monitorId == "all"
            ? _sessions.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray()
            : _sessions.TryGetValue(monitorId, out var session)
                ? [new(monitorId, session)]
                : [];
        var sessions = owned.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        using var waitingHeartbeat = new HeartbeatManager();
        if (server != null)
        {
            var progressToken = context?.Params?.ProgressToken;
            if (monitorId == "all")
                waitingHeartbeat.StartForMultiPr(server,
                    () => sessions.Values.Count(member => !member.StopToken.IsCancellationRequested &&
                        member.State.CurrentState != MonitorStateId.Stopped), progressToken);
            else if (owned.Length > 0)
                waitingHeartbeat.StartForPr(server, owned[0].Value.State, progressToken);
        }
        var executionToken = cancellationToken;
        try
        {
            var result = await RunOwnedAsync(0, cancellationToken);
            executionToken.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException)
        {
            return SerializeAction(new MonitorAction { Action = "stop", Message = "Monitoring call cancelled or replaced." });
        }

        async Task<string> RunOwnedAsync(int index, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (index == owned.Length)
            {
                executionToken = token;
                waitingHeartbeat.Stop();
                if (monitorId == "all" && (membershipChanged.IsCompleted || !MembershipMatches(sessions)))
                    return RefreshSessionsAction();
                return await PrMonitorNextStepCoreAsync(monitorId, @event, choice, data, server!, context!, sessions,
                    membershipChanged, token);
            }
            var member = owned[index].Value;
            if (monitorId == "all" && member.StopToken.IsCancellationRequested)
                return await RunOwnedAsync(index + 1, token);
            try
            {
                return await member.RunStepAsync(async (stepToken, reconnect) =>
                {
                    if (reconnect && monitorId != "all")
                    {
                        @event = "ready";
                        choice = null;
                        data = null;
                    }
                    return await RunOwnedAsync(index + 1, stepToken);
                }, token, cancelOnStop: monitorId != "all");
            }
            catch (OperationCanceledException) when (monitorId == "all" &&
                member.StopToken.IsCancellationRequested && !token.IsCancellationRequested)
            {
                return await RunOwnedAsync(index + 1, token);
            }
        }
    }

    private async Task<string> PrMonitorNextStepCoreAsync(
        string monitorId, string @event, string? choice, string? data, McpServer server,
        RequestContext<CallToolRequestParams> context, IReadOnlyDictionary<string, MonitorSession> sessions,
        Task membershipChanged, CancellationToken cancellationToken)
    {
        // Debug: log what the client actually sent us
        var progressToken = context?.Params?.ProgressToken;
        DebugLogger.Log("NextStep", $"ProgressToken from client: {(progressToken.HasValue ? progressToken.Value.ToString() : "NONE")}");
        if (context?.Params?.Meta != null)
        {
            DebugLogger.Log("NextStep", $"Meta keys: {string.Join(", ", context.Params.Meta.Select(kv => kv.Key))}");
        }
        else
        {
            DebugLogger.Log("NextStep", "Meta: null (client sent no _meta)");
        }

        // Handle multi-PR monitoring: monitorId="all" enters combined poll loop
        if (monitorId == "all")
        {
            if (sessions.Count == 0)
            {
                lock (_multiMonitorLock) { _multiMonitorIds.Clear(); }
                return SerializeAction(new MonitorAction
                {
                    Action = "stop",
                    Message = "No active sessions to monitor. Call pr_monitor_start_all first."
                });
            }

            DebugLogger.Log("NextStep", $"Entering multi-PR poll loop ({sessions.Count} sessions)");

            // Start heartbeat for multi-PR mode
            var heartbeatSession = sessions.Values.FirstOrDefault();
            if (heartbeatSession == null)
            {
                lock (_multiMonitorLock) { _multiMonitorIds.Clear(); }
                return SerializeAction(new MonitorAction
                {
                    Action = "stop",
                    Message = "No active sessions to monitor."
                });
            }
            // Start a standalone heartbeat for multi-PR mode that doesn't depend on any particular session.
            using var multiPrHeartbeat = new HeartbeatManager();
            if (server != null)
                multiPrHeartbeat.StartForMultiPr(server,
                    () => sessions.Values.Count(member => !member.StopToken.IsCancellationRequested &&
                        member.State.CurrentState != MonitorStateId.Stopped), progressToken);

            try
            {
                // Write RESUMING line to all session logs
                foreach (var (_, s) in sessions)
                {
                    var resumingAction = new MonitorAction { Action = "polling", Message = "Resuming monitoring..." };
                    await WriteLogEntryAsync(s.State, resumingAction);
                }

                while (true)
                {
                    var action = await PollAllUntilTerminalStateAsync(sessions, membershipChanged, cancellationToken);
                    if (action.Action != "merged" && (membershipChanged.IsCompleted || !MembershipMatches(sessions)))
                        return RefreshSessionsAction();
                    if (action.Action != "merged" && action.MonitorId != null &&
                        sessions.TryGetValue(action.MonitorId, out var stoppedMember) && stoppedMember.StopToken.IsCancellationRequested)
                        continue;

                    // Auto-mode PRs produce server-side actions directly from polling; run them here like the single-PR loop does.
                    if (action.Action is "auto_execute" or "polling" && action.MonitorId != null &&
                        sessions.TryGetValue(action.MonitorId, out var autoMember))
                    {
                        try
                        {
                            action = await RunMemberAutoActionsAsync(action.MonitorId, autoMember, action, cancellationToken);
                        }
                        catch (OperationCanceledException) when (autoMember.StopToken.IsCancellationRequested &&
                            !cancellationToken.IsCancellationRequested)
                        {
                            continue;
                        }
                        if (action.Action == "polling")
                        {
                            await WriteLogEntryAsync(autoMember.State, action);
                            continue;
                        }
                    }

                    // Elicit directly for multi-PR terminal states
                    if (action.Action == "ask_user" && action.Choices?.Count > 0)
                    {
                        var member = action.MonitorId != null && sessions.TryGetValue(action.MonitorId, out var selected)
                            ? selected : heartbeatSession;
                        using var memberCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, member.StopToken);
                        try
                        {
                            await WriteLogEntryAsync(member.State, action);
                            var elicitResult = await ElicitationHelper.ElicitChoiceAsync(server!, action, memberCancellation.Token);
                            memberCancellation.Token.ThrowIfCancellationRequested();
                            DebugLogger.Log("NextStep", $"Multi-PR elicited: {(elicitResult.IsFreeform ? "freeform" : "choice")}={elicitResult.Value}");
                            await WriteElicitedLogEntryAsync(member.State, elicitResult.Value);
                            var activeState = member.State;

                            // Freeform text — try sampling classification first, fall back to agent
                            if (elicitResult.IsFreeform)
                            {
                                var mappedChoice = await TryClassifyFreeformViaSamplingAsync(server!, elicitResult, memberCancellation.Token);
                                memberCancellation.Token.ThrowIfCancellationRequested();
                                if (mappedChoice != null)
                                {
                                    DebugLogger.Log("NextStep", $"Multi-PR sampling classified freeform as choice: {mappedChoice}");
                                    // Return the classified choice to the agent to relay to the specific PR's monitor
                                    return SerializeAction(activeState.RememberAction(new MonitorAction
                                    {
                                        Action = "execute",
                                        MonitorId = action.MonitorId,
                                        Task = "relay_choice",
                                        Instructions = $"The user chose '{mappedChoice}' for PR monitor {action.MonitorId}. Call pr_monitor_next_step with monitorId='{action.MonitorId}', event='user_chose', choice='{mappedChoice}'. After handling, call pr_monitor_next_step with monitorId='all' and event='ready' to resume monitoring all PRs."
                                    }));
                                }

                                // Custom instruction — delegate to agent
                                activeState.CurrentState = MonitorStateId.ExecutingTask;
                                var freeformAction = BuildFreeformInterpretAction(elicitResult, activeState, action.MonitorId);
                                return SerializeAction(freeformAction);
                            }

                            // Return the choice to the agent with instructions to feed it to the specific PR's monitor
                            return SerializeAction(activeState.RememberAction(new MonitorAction
                            {
                                Action = "execute",
                                MonitorId = action.MonitorId,
                                Task = "relay_choice",
                                Instructions = $"The user chose '{elicitResult.Value}' for PR monitor {action.MonitorId}. Call pr_monitor_next_step with monitorId='{action.MonitorId}', event='user_chose', choice='{elicitResult.Value}'. After handling, call pr_monitor_next_step with monitorId='all' and event='ready' to resume monitoring all PRs."
                            }));
                        }
                        catch (OperationCanceledException) when (member.StopToken.IsCancellationRequested &&
                            !cancellationToken.IsCancellationRequested)
                        {
                            continue;
                        }
                    }

                    await WriteLogEntryAsync(
                        action.MonitorId != null && sessions.TryGetValue(action.MonitorId, out var actionSession) ? actionSession.State : heartbeatSession.State,
                        action);

                    return SerializeAction(action);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                cancellationToken.ThrowIfCancellationRequested();
                DebugLogger.Error("NextStep", ex);
                var errorAction = new MonitorAction
                {
                    Action = "ask_user",
                    Question = $"Internal error during multi-PR monitoring: {ex.Message}. What would you like to do?",
                    Choices = ["Resume monitoring", "Stop monitoring"]
                };
                var errorResult = await ElicitationHelper.ElicitChoiceAsync(server!, errorAction, cancellationToken);
                if (errorResult.Value == "stop")
                {
                    return SerializeAction(new MonitorAction { Action = "stop", Message = "Monitoring stopped." });
                }

                return SerializeAction(new MonitorAction
                {
                    Action = "execute",
                    Task = "resume_after_error",
                    Instructions = "An error occurred but the user chose to resume. Call pr_monitor_next_step with monitorId='all' and event='ready' to resume monitoring all PRs."
                });
            }
            finally
            {
                multiPrHeartbeat.Stop();
            }
        }

        if (!sessions.TryGetValue(monitorId, out var session))
        {
            DebugLogger.Log("NextStep", $"No session for {monitorId}");
            return SerializeAction(new MonitorAction
            {
                Action = "stop",
                Message = $"No active session for {monitorId}. Call pr_monitor_start first."
            });
        }

        if (session.IsStopped || session.StopToken.IsCancellationRequested || session.State.CurrentState == MonitorStateId.Stopped)
        {
            return SerializeAction(new MonitorAction
            {
                Action = "stop",
                Message = $"Monitor for PR #{session.State.PrNumber} is already stopped."
            });
        }

        // Start session-level heartbeat to keep MCP client alive.
        // Capture generation before try so the finally block can use it.
        var heartbeatGen = session.StartHeartbeat(server, progressToken);

        try
        {
            var state = session.State;
            DebugLogger.Log("NextStep", $"Called: event={@event}, choice={choice ?? "null"}, state={state.CurrentState}");
            // Check for pending viewer action (captured by FileSystemWatcher even when not polling)
            if (session.PendingTriggerContent != null && session.PendingTriggerContent.StartsWith("ACTION|") &&
                !state.HasPendingAction && state.ActiveWaitingComment == null && @event != "user_chose")
            {
                var threadId = session.PendingTriggerContent["ACTION|".Length..];
                session.PendingTriggerContent = null;
                DebugLogger.Log("NextStep", $"Trigger intercept: ACTION|{threadId}");
                var comment = state.WaitingForReplyComments.FirstOrDefault(c => c.Id == threadId);
                if (comment != null)
                {
                    // Build the waiting comment action and let the main elicitation loop handle it
                    var triggerAction = MonitorTransitions.BuildWaitingCommentAction(state, comment);
                    if (triggerAction.Action == "ask_user" && triggerAction.Choices?.Count > 0)
                    {
                        await WriteLogEntryAsync(state, triggerAction);
                        var triggerResult = await ElicitationHelper.ElicitChoiceAsync(server, triggerAction, cancellationToken);
                        cancellationToken.ThrowIfCancellationRequested();
                        DebugLogger.Log("NextStep", $"Elicited viewer trigger: {(triggerResult.IsFreeform ? "freeform" : "choice")}={triggerResult.Value}");
                        await WriteElicitedLogEntryAsync(state, triggerResult.Value);

                        // Freeform text — try sampling classification first, fall back to agent
                        if (triggerResult.IsFreeform)
                        {
                            var mappedChoice = await TryClassifyFreeformViaSamplingAsync(server, triggerResult, cancellationToken);
                            cancellationToken.ThrowIfCancellationRequested();
                            if (mappedChoice != null)
                            {
                                DebugLogger.Log("NextStep", $"Trigger sampling classified freeform as choice: {mappedChoice}");
                                @event = "user_chose";
                                choice = mappedChoice;
                            }
                            else
                            {
                                // Custom instruction — delegate to agent
                                state.CurrentState = MonitorStateId.ExecutingTask;
                                return SerializeAction(BuildFreeformInterpretAction(triggerResult, state));
                            }
                        }

                        // Override event/choice so the state machine processes the user's choice
                        @event = "user_chose";
                        choice = triggerResult.Value;
                    }
                    else
                    {
                        await WriteLogEntryAsync(state, triggerAction);
                        DebugLogger.Log("NextStep", $"Returning trigger action: {triggerAction.Action}");
                        return SerializeAction(triggerAction);
                    }
                }
                else
                {
                    session.PendingTriggerContent = null;
                }
            }

            // Clear stale reply text before parsing — prevents a prior comment's reply leaking to this one
            if (@event == "comment_addressed" || @event == "comment_replied")
                state.PendingReplyText = null;

            // Parse data if provided
            if (!string.IsNullOrEmpty(data))
            {
                try
                {
                    using var dataDoc = JsonDocument.Parse(data);
                    var root = dataDoc.RootElement;
                    if (root.TryGetProperty("findings", out var findings))
                        state.InvestigationFindings = findings.GetString();
                    if (root.TryGetProperty("suggested_fix", out var fix))
                        state.SuggestedFix = fix.GetString();
                    if (root.TryGetProperty("issue_type", out var issueType))
                        state.IssueType = issueType.GetString();
                    if (root.TryGetProperty("reply_text", out var replyText))
                    {
                        // Only accept reply_text for comment events to prevent stale values leaking across steps
                        if (@event == "comment_addressed" || @event == "comment_replied")
                            state.PendingReplyText = replyText.GetString();
                    }
                    if (root.TryGetProperty("recommendation", out var recommendation))
                        state.LastRecommendation = recommendation.GetString();
                    if (@event == "needs_user" && root.TryGetProperty("reason", out var reason))
                        state.AutoEscalationReason = reason.GetString();
                }
                catch { /* ignore parse errors in data */ }
            }

            // Feed event to state machine
            var action = (@event == "ready" ? await RefreshPendingPromptAsync(state, cancellationToken) : null)
                ?? MonitorTransitions.ProcessEvent(state, @event, choice, data);
            DebugLogger.Log("NextStep", $"State machine returned: action={action.Action}, task={action.Task ?? "null"}");

            // Core loop: handle auto_execute, polling, and elicitation before returning to agent.
            // The agent only sees execute/stop actions — all ask_user flows are resolved here
            // via MCP elicitation (bypassing the LLM entirely for user choices).
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                state.RememberAction(action);

                // Handle auto_execute: run the command in C# and loop back
                while (action.Action == "auto_execute")
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    action = await ExecuteAutoAction(state, action, cancellationToken);
                    state.RememberAction(action);
                    cancellationToken.ThrowIfCancellationRequested();
                    DebugLogger.Log("NextStep", $"Auto-execute result: action={action.Action}, task={action.Task ?? "null"}");
                }

                // If the state machine says "polling", we block here until a terminal state
                if (action.Action == "polling")
                {
                    // In multi-PR mode, don't block on individual session — redirect to "all"
                    bool isMultiMonitored;
                    lock (_multiMonitorLock) { isMultiMonitored = _multiMonitorIds.Contains(monitorId); }
                    if (isMultiMonitored && monitorId != "all")
                    {
                        await WriteLogEntryAsync(state, action);
                        DebugLogger.Log("NextStep", "Multi-monitor active — redirecting to 'all' polling");
                        return SerializeAction(new MonitorAction
                        {
                            Action = "polling",
                            MonitorId = "all",
                            Message = "PR handled. Call pr_monitor_next_step with monitorId='all' and event='ready' to resume monitoring all PRs."
                        });
                    }

                    // Cancel any existing poll loop from a previous tool call (e.g., user hit Esc then resumed)
                    session.CancelPolling();
                    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.PollToken);
                    // Write RESUMING line so the viewer clears any terminal state and shows polling UI
                    await WriteLogEntryAsync(state, action);
                    DebugLogger.Log("NextStep", "Entering poll loop...");
                    action = await PollUntilTerminalStateAsync(session, linkedCts.Token);
                    DebugLogger.Log("NextStep", $"Poll loop exited: action={action.Action}");

                    // If we were cancelled because a new next_step call replaced our poll loop,
                    // exit silently — the new call has taken over this session's log file.
                    if (action.Action == "stop" && !cancellationToken.IsCancellationRequested)
                    {
                        DebugLogger.Log("NextStep", "Poll replaced by new call — exiting silently");
                        return SerializeAction(action);
                    }

                    // After polling, continue the loop (may get ask_user, auto_execute, etc.)
                    continue;
                }

                // Elicit: ask_user actions are resolved directly via MCP elicitation
                if (action.Action == "ask_user" && action.Choices?.Count > 0)
                {
                    await WriteLogEntryAsync(state, action);

                    var elicitResult = await ElicitationHelper.ElicitChoiceAsync(server, action, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    DebugLogger.Log("NextStep", $"Elicited: {(elicitResult.IsFreeform ? "freeform" : "choice")}={elicitResult.Value}");
                    await WriteElicitedLogEntryAsync(state, elicitResult.Value);

                    // Freeform text — try sampling classification first, fall back to agent
                    if (elicitResult.IsFreeform)
                    {
                        var mappedChoice = await TryClassifyFreeformViaSamplingAsync(server, elicitResult, cancellationToken);
                        cancellationToken.ThrowIfCancellationRequested();
                        if (mappedChoice != null)
                        {
                            DebugLogger.Log("NextStep", $"Sampling classified freeform as choice: {mappedChoice}");
                            action = MonitorTransitions.ProcessEvent(state, "user_chose", mappedChoice, null);
                            DebugLogger.Log("NextStep", $"Post-sampling-classify: action={action.Action}, task={action.Task ?? "null"}");
                            continue;
                        }

                        // Custom instruction — delegate to agent
                        state.CurrentState = MonitorStateId.ExecutingTask;
                        action = BuildFreeformInterpretAction(elicitResult, state);
                        break;
                    }

                    // Feed the user's choice back into the state machine and continue the loop
                    action = MonitorTransitions.ProcessEvent(state, "user_chose", elicitResult.Value, null);
                    DebugLogger.Log("NextStep", $"Post-elicit: action={action.Action}, task={action.Task ?? "null"}");
                    continue;
                }

                // Sampling-eligible tasks: handle server-side instead of delegating to agent
                if (action.Action == "execute" && await TryHandleViaSamplingAsync(server, state, action, cancellationToken))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // Sampling handled it — feed result back to state machine and continue
                    action = MonitorTransitions.ProcessEvent(state, state.SamplingCompletionEvent!, null, null);
                    state.SamplingCompletionEvent = null;
                    DebugLogger.Log("NextStep", $"Post-sampling: action={action.Action}, task={action.Task ?? "null"}");
                    continue;
                }

                // Any other action (execute, stop, merged) — break out and return to agent
                break;
            }

            // Write to log if transitioning
            await WriteLogEntryAsync(state, action);

            return SerializeAction(action);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DebugLogger.Error("NextStep", ex);
            var errorAction = new MonitorAction
            {
                Action = "ask_user",
                Question = $"Internal error: {ex.Message}. What would you like to do?",
                Choices = ["Resume monitoring", "Stop monitoring"]
            };
            try
            {
                var errorResult = await ElicitationHelper.ElicitChoiceAsync(server, errorAction, cancellationToken);
                if (errorResult.Value == "stop")
                {
                    return SerializeAction(new MonitorAction { Action = "stop", Message = "Monitoring stopped." });
                }

                // Resume: tell agent to call pr_monitor_next_step again
                return SerializeAction(new MonitorAction
                {
                    Action = "execute",
                    Task = "resume_after_error",
                    Instructions = "An error occurred but the user chose to resume. Call pr_monitor_next_step with event='ready' to re-enter the monitoring loop."
                });
            }
            catch
            {
                // If elicitation itself fails, just stop
                return SerializeAction(new MonitorAction { Action = "stop", Message = $"Internal error: {ex.Message}" });
            }
        }
        finally
        {
            // Stop heartbeat when tool call returns — but only if a newer call hasn't
            // already started a new heartbeat (prevents stale finally blocks from killing
            // a replacement call's heartbeat).
            session.StopHeartbeat(heartbeatGen);
        }
    }

    [McpServerTool(Name = "pr_monitor_stop"), Description("Stop monitoring a PR. Cleans up the polling loop.")]
    public string PrMonitorStop(
        [Description("Monitor ID from pr_monitor_start")] string monitorId)
    {
        // Stop all sessions when monitorId="all"
        if (monitorId == "all")
        {
            var count = _sessions.Count;
            foreach (var kvp in _sessions)
            {
                try
                {
                    var line = $"STOPPED|{DateTime.Now:hh:mm tt}|Monitoring stopped by user";
                    File.AppendAllText(kvp.Value.State.LogFile, line + Environment.NewLine);
                }
                catch { }
                try
                {
                    kvp.Value.StopPermanently();
                    kvp.Value.Dispose();
                }
                catch { }
            }
            _sessions.Clear();
            NotifyMembershipChanged();
            lock (_multiMonitorLock) { _multiMonitorIds.Clear(); }
            return SerializeAction(new MonitorAction
            {
                Action = "stop",
                Message = $"Monitoring stopped for all {count} PR(s)."
            });
        }

        if (_sessions.TryRemove(monitorId, out var session))
        {
            NotifyMembershipChanged();
            lock (_multiMonitorLock) { _multiMonitorIds.Remove(monitorId); }
            try
            {
                var line = $"STOPPED|{DateTime.Now:hh:mm tt}|Monitoring stopped by user";
                File.AppendAllText(session.State.LogFile, line + Environment.NewLine);
            }
            catch { }
            session.StopPermanently();
            session.Dispose();
            return SerializeAction(new MonitorAction
            {
                Action = "stop",
                Message = $"Monitoring stopped for {monitorId}."
            });
        }

        return SerializeAction(new MonitorAction
        {
            Action = "stop",
            Message = $"No active session for {monitorId}."
        });
    }

    /// <summary>
    /// Blocks until the polling loop detects a terminal state.
    /// This is the zero-token-burn blocking mechanism.
    /// </summary>
    private async Task<MonitorAction> PollUntilTerminalStateAsync(MonitorSession session, CancellationToken cancellationToken)
    {
        var state = session.State;

        while (!cancellationToken.IsCancellationRequested && !session.IsStopped)
        {
            state.PollCount++;
            state.LastPollTime = DateTime.UtcNow;
            DebugLogger.Log("PollLoop", $"Poll #{state.PollCount} starting");

            // Re-fetch all PR data
            try
            {
                var previousHeadSha = state.HeadSha;
                var status = await FetchStatusAsync(state);

                // Check if PR has been merged (by us or someone else)
                if (status.Info.IsMerged)
                {
                    DebugLogger.Log("PollLoop", $"PR #{state.PrNumber} is merged — stopping");
                    var mergedLine = $"STOPPED|{DateTime.Now:hh:mm tt}|🟣 PR #{state.PrNumber} merged successfully";
                    try { await File.AppendAllTextAsync(state.LogFile, mergedLine + Environment.NewLine, cancellationToken); }
                    catch { }
                    state.CurrentState = MonitorStateId.Stopped;
                    return new MonitorAction
                    {
                        Action = "merged",
                        Message = $"🟣 PR #{state.PrNumber} has been merged."
                    };
                }

                state.ApplyStatus(status);
                var needsAction = status.NeedsAction;
                var waitingForReply = status.WaitingForReply;

                // Re-request review for reviewers whose comments are all waiting-for-reply.
                // This catches cases where the session was interrupted before the re-request fired.
                await ReRequestReviewForFullyRepliedReviewersAsync(state, waitingForReply, needsAction);

                DebugLogger.Log("PollLoop", $"Poll #{state.PollCount}: {state.Checks.Total} checks ({state.Checks.Failed} failed), {state.Approvals.Count} approvals, {needsAction.Count} needs-action, {waitingForReply.Count} waiting");

                // Write STATUS line
                var statusLine = BuildStatusLine(state);
                await File.AppendAllTextAsync(state.LogFile, statusLine + Environment.NewLine, cancellationToken);

                if (MonitorTransitions.ServiceDeferredRerun(state, previousHeadSha) is { } deferredRerun)
                    return deferredRerun;

                // Check for terminal state — only needs-action comments trigger it
                var terminal = MonitorTransitions.DetectTerminalState(state, needsAction, state.HasMergeConflict);
                if (terminal.HasValue)
                {
                    DebugLogger.Log("PollLoop", $"Terminal state detected: {terminal.Value} (checks: {state.Checks.Passed}p/{state.Checks.Failed}f/{state.Checks.InProgress}ip/{state.Checks.Pending}pnd/{state.Checks.Queued}q, approvals: {state.Approvals.Count}, comments: {needsAction.Count}, conflict: {state.HasMergeConflict})");
                    return MonitorTransitions.BuildTerminalAction(state, terminal.Value);
                }
            }
            catch (Exception ex)
            {
                // Log error but don't crash — retry on next poll
                DebugLogger.Error("PollLoop", ex);
                var errorLine = $"ERROR|{DateTime.Now:hh:mm tt}|{ex.Message}";
                try { await File.AppendAllTextAsync(state.LogFile, errorLine + Environment.NewLine, cancellationToken); }
                catch { /* ignore log write failures */ }
            }

            // Adaptive sleep — use SessionEventService for OS events + trigger file + timeout
            var sleepSeconds = CalculateSleepSeconds(state);

            // Write after-hours pause to log if sleeping until morning
            if (IsAfterHours() && !(state.AfterHoursExtendedUntil.HasValue && state.AfterHoursExtendedUntil.Value > DateTime.Now))
            {
                var next9am = DateTime.Now.AddSeconds(sleepSeconds);
                var pauseLine = $"PAUSED|{DateTime.Now:hh:mm tt}|After hours — sleeping until {next9am:ddd MMM d, h:mm tt}";
                try { await File.AppendAllTextAsync(state.LogFile, pauseLine + Environment.NewLine, cancellationToken); }
                catch { }
            }

            // Clear any non-actionable trigger content before sleeping.
            // The viewer writes bare timestamps on countdown expiry ("Check Now" / auto-poll sync).
            // These are valid wake-up signals but must not persist into the next sleep cycle.
            if (session.PendingTriggerContent != null &&
                !session.PendingTriggerContent.StartsWith("ACTION|") &&
                !session.PendingTriggerContent.StartsWith("EXTEND|"))
            {
                DebugLogger.Log("PollLoop", $"Clearing non-actionable trigger: '{session.PendingTriggerContent}'");
                session.PendingTriggerContent = null;
            }

            DebugLogger.Log("PollLoop", $"Sleeping {sleepSeconds}s...");
            await SleepWithInterruptsAsync(session, sleepSeconds, cancellationToken);

            // Check for EXTEND trigger (after-hours override) — adds 2h from current extension or now
            if (session.PendingTriggerContent != null && session.PendingTriggerContent.StartsWith("EXTEND|"))
            {
                var baseTime = (state.AfterHoursExtendedUntil.HasValue && state.AfterHoursExtendedUntil.Value > DateTime.Now)
                    ? state.AfterHoursExtendedUntil.Value
                    : DateTime.Now;
                state.AfterHoursExtendedUntil = baseTime.AddHours(2);
                DebugLogger.Log("PollLoop", $"After-hours extended until {state.AfterHoursExtendedUntil.Value:hh:mm tt}");
                session.PendingTriggerContent = null;
                var extendLine = $"RESUMING|{DateTime.Now:hh:mm tt}|Monitoring until {state.AfterHoursExtendedUntil.Value:hh:mm tt}";
                try { await File.AppendAllTextAsync(state.LogFile, extendLine + Environment.NewLine, cancellationToken); }
                catch { }
                continue; // Immediately poll again
            }

            // Check if trigger file contained a viewer action request
            if (session.PendingTriggerContent != null && session.PendingTriggerContent.StartsWith("ACTION|"))
            {
                var threadId = session.PendingTriggerContent["ACTION|".Length..];
                session.PendingTriggerContent = null;
                DebugLogger.Log("PollLoop", $"Trigger detected: ACTION|{threadId}");

                // Find the comment in the waiting-for-reply list
                var comment = state.WaitingForReplyComments.FirstOrDefault(c => c.Id == threadId);
                if (comment != null)
                {
                    state.ActiveWaitingComment = comment;
                    return MonitorTransitions.BuildWaitingCommentAction(state, comment);
                }
                DebugLogger.Log("PollLoop", $"Comment {threadId} not found in waiting list");
            }
            session.PendingTriggerContent = null;
        }

        // Cancelled
        return new MonitorAction { Action = "stop", Message = "Monitoring cancelled." };
    }

    /// <summary>
    /// Fetches fresh PR data, updates session state, and checks for terminal states.
    /// Returns a MonitorAction if a terminal state (including merged) is detected, null otherwise.
    /// </summary>
    private static async Task<MonitorAction?> RefreshAndCheckTerminalAsync(MonitorState state, CancellationToken cancellationToken) =>
        await ApplyStatusAndCheckTerminalAsync(state, await FetchStatusAsync(state), cancellationToken);

    private static Task<PrStatus> FetchStatusAsync(MonitorState state, bool cleanUpThreads = true) =>
        PrStatusFetcher.FetchStatusAsync(state.Repository, state.PrNumber, state.PrAuthor, state.CurrentUser, cleanUpThreads);

    /// <summary>
    /// Records freshly read PR data the way a poll does and checks for terminal states.
    /// Returns a MonitorAction if a terminal state (including merged) is detected, null otherwise.
    /// </summary>
    private static async Task<MonitorAction?> ApplyStatusAndCheckTerminalAsync(MonitorState state, PrStatus status, CancellationToken cancellationToken)
    {
        if (status.Info.IsMerged)
        {
            DebugLogger.Log("PollRefresh", $"PR #{state.PrNumber} is merged");
            var mergedLine = $"STOPPED|{DateTime.Now:hh:mm tt}|🟣 PR #{state.PrNumber} merged successfully";
            try { await File.AppendAllTextAsync(state.LogFile, mergedLine + Environment.NewLine, cancellationToken); }
            catch { }
            state.CurrentState = MonitorStateId.Stopped;
            return new MonitorAction
            {
                Action = "merged",
                Message = $"🟣 PR #{state.PrNumber} has been merged."
            };
        }

        var previousHeadSha = state.HeadSha;
        state.ApplyStatus(status);

        DebugLogger.Log("PollRefresh", $"PR #{state.PrNumber}: {state.Checks.Total} checks ({state.Checks.Failed} failed), {state.Approvals.Count} approvals, {state.UnresolvedComments.Count} needs-action, {state.WaitingForReplyComments.Count} waiting");

        var statusLine = BuildStatusLine(state);
        await File.AppendAllTextAsync(state.LogFile, statusLine + Environment.NewLine, cancellationToken);

        if (MonitorTransitions.ServiceDeferredRerun(state, previousHeadSha) is { } deferredRerun)
            return deferredRerun;

        var terminal = MonitorTransitions.DetectTerminalState(state, state.UnresolvedComments, state.HasMergeConflict);
        if (terminal.HasValue)
        {
            DebugLogger.Log("PollRefresh", $"Terminal: {terminal.Value}");
            return MonitorTransitions.BuildTerminalAction(state, terminal.Value);
        }

        return null;
    }

    /// <summary>
    /// A prompt can wait for hours, so before showing it again on reconnect, re-read the PR. Returns null to show the
    /// prompt as it was, because it still describes the PR or the PR could not be read; otherwise what the PR needs now.
    /// </summary>
    private static async Task<MonitorAction?> RefreshPendingPromptAsync(MonitorState state, CancellationToken cancellationToken)
    {
        if (state.CurrentState != MonitorStateId.AwaitingUser || state.PendingAction?.Action != "ask_user")
            return null;

        PrStatus status;
        try
        {
            status = await FetchStatusAsync(state, cleanUpThreads: false);
        }
        catch (Exception ex)
        {
            DebugLogger.Log("NextStep", $"Could not re-read PR #{state.PrNumber}; showing the waiting prompt as it was: {ex.Message}");
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (MonitorTransitions.IsPendingPromptCurrent(state, status))
        {
            DebugLogger.Log("NextStep", "The waiting prompt still describes the PR");
            return null;
        }

        DebugLogger.Log("NextStep", $"PR #{state.PrNumber} changed while the prompt waited; evaluating it again");
        var polling = MonitorTransitions.DiscardPendingPrompt(state);
        return await ApplyStatusAndCheckTerminalAsync(state, status, cancellationToken) ?? polling;
    }

    /// <summary>
    /// A merge choice approves the PR as its prompt showed it, which can be hours old. Re-read the PR first; returns null
    /// when nothing changed, otherwise what the PR needs now, so nothing the user hasn't seen gets merged.
    /// </summary>
    private static async Task<MonitorAction?> RecheckBeforeMergeAsync(MonitorState state, CancellationToken cancellationToken)
    {
        PrStatus status;
        try
        {
            status = await FetchStatusAsync(state, cleanUpThreads: false);
        }
        catch (Exception ex)
        {
            DebugLogger.Error("AutoExec", ex);
            state.CurrentState = MonitorStateId.AwaitingUser;
            return new MonitorAction
            {
                Action = "ask_user",
                Question = $"Couldn't re-check PR #{state.PrNumber} before merging: {ex.Message}. What would you like to do?",
                Choices = ["Resume monitoring", "I'll handle it myself"]
            };
        }

        // The read doesn't observe cancellation, so a monitor stopped or replaced during it must not go on to merge.
        cancellationToken.ThrowIfCancellationRequested();
        if (MonitorTransitions.StatusMatches(state, status))
            return null;

        DebugLogger.Log("AutoExec", $"PR #{state.PrNumber} changed since the merge was chosen; evaluating it again instead of merging");
        var polling = MonitorTransitions.DiscardPendingPrompt(state);
        return await ApplyStatusAndCheckTerminalAsync(state, status, cancellationToken) ?? polling;
    }

    private static void RemoveMergedSession(string monitorId)
    {
        if (!_sessions.TryRemove(monitorId, out var removedSession))
            return;
        NotifyMembershipChanged();
        removedSession.Dispose();
        lock (_multiMonitorLock) { _multiMonitorIds.Remove(monitorId); }
    }

    /// <summary>
    /// Combined poll loop for multi-PR monitoring. Iterates over all active sessions,
    /// checks each for terminal states, and returns the first one found.
    /// </summary>
    private async Task<MonitorAction> PollAllUntilTerminalStateAsync(
        IReadOnlyDictionary<string, MonitorSession> sessions, Task membershipChanged, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            if (membershipChanged.IsCompleted || !MembershipMatches(sessions))
                return new MonitorAction { Action = "refresh_sessions" };
            var activeSessions = sessions
                .Where(kvp => !kvp.Value.StopToken.IsCancellationRequested && kvp.Value.State.CurrentState != MonitorStateId.Stopped)
                .ToList();

            if (activeSessions.Count == 0)
            {
                lock (_multiMonitorLock) { _multiMonitorIds.Clear(); }
                return new MonitorAction { Action = "stop", Message = "All PRs have been merged or closed. Monitoring complete." };
            }

            foreach (var (mid, session) in activeSessions)
            {
                if (session.StopToken.IsCancellationRequested)
                    continue;
                if (session.State.HasPendingAction)
                {
                    var pending = await RefreshPendingPromptAsync(session.State, cancellationToken)
                        ?? MonitorTransitions.ProcessEvent(session.State, "ready", null, null);
                    pending.MonitorId = mid;
                    if (pending.Action == "merged")
                        RemoveMergedSession(mid);
                    return pending;
                }
            }

            var minSleepSeconds = int.MaxValue;

            foreach (var (mid, session) in activeSessions)
            {
                if (session.StopToken.IsCancellationRequested)
                    continue;
                var st = session.State;
                st.PollCount++;
                st.LastPollTime = DateTime.UtcNow;
                DebugLogger.Log("PollAll", $"Polling {mid} (#{st.PollCount})");

                try
                {
                    using var memberCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.StopToken);
                    var action = await RefreshAndCheckTerminalAsync(st, memberCancellation.Token);
                    memberCancellation.Token.ThrowIfCancellationRequested();
                    if (action != null)
                    {
                        action.MonitorId = mid;
                        if (action.Action == "merged")
                            RemoveMergedSession(mid);
                        return action;
                    }
                }
                catch (OperationCanceledException) when (session.StopToken.IsCancellationRequested &&
                    !cancellationToken.IsCancellationRequested)
                {
                    continue;
                }
                catch (Exception ex)
                {
                    DebugLogger.Error("PollAll", ex);
                    var errorLine = $"ERROR|{DateTime.Now:hh:mm tt}|{ex.Message}";
                    try { await File.AppendAllTextAsync(st.LogFile, errorLine + Environment.NewLine, cancellationToken); }
                    catch { }
                }

                // Check for trigger actions from viewer
                if (session.PendingTriggerContent != null && session.PendingTriggerContent.StartsWith("ACTION|"))
                {
                    var threadId = session.PendingTriggerContent["ACTION|".Length..];
                    session.PendingTriggerContent = null;
                    var comment = st.WaitingForReplyComments.FirstOrDefault(c => c.Id == threadId);
                    if (comment != null)
                    {
                        st.ActiveWaitingComment = comment;
                        var triggerAction = MonitorTransitions.BuildWaitingCommentAction(st, comment);
                        triggerAction.MonitorId = mid;
                        return triggerAction;
                    }
                }

                var sleepSeconds = CalculateSleepSeconds(st);
                if (sleepSeconds < minSleepSeconds)
                    minSleepSeconds = sleepSeconds;
            }

            if (minSleepSeconds == int.MaxValue)
                minSleepSeconds = 60;

            // Write after-hours pause for all sessions if applicable
            if (IsAfterHours())
            {
                foreach (var (_, session) in activeSessions)
                {
                    if (session.StopToken.IsCancellationRequested)
                        continue;
                    var st = session.State;
                    if (!(st.AfterHoursExtendedUntil.HasValue && st.AfterHoursExtendedUntil.Value > DateTime.Now))
                    {
                        var next9am = DateTime.Now.AddSeconds(minSleepSeconds);
                        var pauseLine = $"PAUSED|{DateTime.Now:hh:mm tt}|After hours — sleeping until {next9am:ddd MMM d, h:mm tt}";
                        try { await File.AppendAllTextAsync(st.LogFile, pauseLine + Environment.NewLine, cancellationToken); }
                        catch { }
                    }
                }
            }

            // Clear non-actionable triggers before sleeping
            foreach (var (_, session) in activeSessions)
            {
                if (session.PendingTriggerContent != null &&
                    !session.PendingTriggerContent.StartsWith("ACTION|") &&
                    !session.PendingTriggerContent.StartsWith("EXTEND|"))
                {
                    session.PendingTriggerContent = null;
                }
            }

            DebugLogger.Log("PollAll", $"Sleeping {minSleepSeconds}s ({activeSessions.Count} sessions)...");

            // Sleep with interrupts from any session's trigger
            try
            {
                using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(minSleepSeconds));
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

                var tasks = new List<Task> { Task.Delay(TimeSpan.FromSeconds(minSleepSeconds), linkedCts.Token), membershipChanged };
                tasks.AddRange(activeSessions.Select(kvp => kvp.Value.WaitForTriggerAsync(linkedCts.Token)));

                await Task.WhenAny(tasks);
                linkedCts.Cancel();
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Normal timeout
            }
            finally
            {
                foreach (var (_, session) in activeSessions)
                    session.ResetTriggerWait();
            }

            // Handle EXTEND triggers for any session
            foreach (var (_, session) in activeSessions)
            {
                if (session.StopToken.IsCancellationRequested)
                    continue;
                var st = session.State;
                if (session.PendingTriggerContent != null && session.PendingTriggerContent.StartsWith("EXTEND|"))
                {
                    var baseTime = (st.AfterHoursExtendedUntil.HasValue && st.AfterHoursExtendedUntil.Value > DateTime.Now)
                        ? st.AfterHoursExtendedUntil.Value : DateTime.Now;
                    st.AfterHoursExtendedUntil = baseTime.AddHours(2);
                    session.PendingTriggerContent = null;
                    var extendLine = $"RESUMING|{DateTime.Now:hh:mm tt}|Monitoring until {st.AfterHoursExtendedUntil.Value:hh:mm tt}";
                    try { await File.AppendAllTextAsync(st.LogFile, extendLine + Environment.NewLine, cancellationToken); }
                    catch { }
                }

                // Clear non-actionable triggers after sleep
                if (session.PendingTriggerContent != null &&
                    !session.PendingTriggerContent.StartsWith("ACTION|") &&
                    !session.PendingTriggerContent.StartsWith("EXTEND|"))
                {
                    session.PendingTriggerContent = null;
                }
            }
        }

        return new MonitorAction { Action = "stop", Message = "Multi-PR monitoring cancelled." };
    }

    /// <summary>
    /// Run a multi-PR member's server-side auto actions until one needs the agent or the user.
    /// A member that merged is removed from monitoring, as in the combined poll loop.
    /// </summary>
    private static async Task<MonitorAction> RunMemberAutoActionsAsync(string monitorId, MonitorSession member, MonitorAction action, CancellationToken cancellationToken)
    {
        using var memberCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, member.StopToken);
        while (action.Action == "auto_execute")
        {
            action = await ExecuteAutoAction(member.State, action, memberCancellation.Token);
            member.State.RememberAction(action);
        }

        if (action.Action == "merged" && _sessions.TryRemove(new KeyValuePair<string, MonitorSession>(monitorId, member)))
        {
            NotifyMembershipChanged();
            lock (_multiMonitorLock) { _multiMonitorIds.Remove(monitorId); }
            member.Dispose();
        }

        action.MonitorId = monitorId;
        return action;
    }

    /// <summary>
    /// Execute a deterministic action in C# (no LLM needed) and return the next state machine action.
    /// </summary>
    private static async Task<MonitorAction> ExecuteAutoAction(MonitorState state, MonitorAction action, CancellationToken cancellationToken)
    {
        switch (action.Task)
        {
            case "resolve_thread":
                {
                    var comment = state.ActiveWaitingComment;
                    if (comment == null)
                        return MonitorTransitions.ProcessEvent(state, "task_complete", null, null);

                    // Post pending reply before resolving (agent composed the text, server posts it)
                    if (!await PostPendingReplyAsync(state, comment))
                    {
                        state.ClearPendingCommentState();
                        state.CurrentState = MonitorStateId.AwaitingUser;
                        return new MonitorAction
                        {
                            Action = "ask_user",
                            Question = "Failed to post thread reply after 3 attempts. What would you like to do?",
                            Choices = ["Resume monitoring", "I'll handle it myself"]
                        };
                    }

                    var (success, output) = await GitHubCliExecutor.ResolveThreadAsync(state.Repository, comment.Id);
                    DebugLogger.Log("AutoExec", $"resolve_thread {comment.Id}: success={success}");

                    if (!success)
                    {
                        state.ClearPendingCommentState();
                        state.CurrentState = MonitorStateId.AwaitingUser;
                        return new MonitorAction
                        {
                            Action = "ask_user",
                            Question = $"Failed to resolve thread: {output}. What would you like to do?",
                            Choices = ["Resume monitoring", "I'll handle it myself"]
                        };
                    }

                    // Clear the waiting comment and let the state machine decide next
                    state.ActiveWaitingComment = null;
                    return MonitorTransitions.ProcessEvent(state, "task_complete", null, null);
                }
            case "post_thread_reply":
                {
                    // Post reply without resolving (used for human reviewer pushback/clarification)
                    var comment = state.ActiveWaitingComment;
                    if (comment != null && !await PostPendingReplyAsync(state, comment))
                    {
                        state.ClearPendingCommentState();
                        state.CurrentState = MonitorStateId.AwaitingUser;
                        return new MonitorAction
                        {
                            Action = "ask_user",
                            Question = "Failed to post thread reply after 3 attempts. What would you like to do?",
                            Choices = ["Resume monitoring", "I'll handle it myself"]
                        };
                    }

                    state.ActiveWaitingComment = null;
                    return MonitorTransitions.ProcessEvent(state, "task_complete", null, null);
                }
            case "request_review":
                {
                    var reviewer = state.PendingReRequestReviewer ?? "";
                    if (!string.IsNullOrEmpty(reviewer))
                    {
                        // Check if reviewer already has a pending review request (ground truth from API)
                        var alreadyRequested = await PrStatusFetcher.FetchRequestedReviewersAsync(
                            state.Repository, state.PrNumber);
                        if (alreadyRequested is not null && alreadyRequested.Contains(reviewer))
                        {
                            DebugLogger.Log("AutoExec", $"request_review {reviewer}: skipped — already in requested_reviewers");
                            return MonitorTransitions.ProcessEvent(state, "task_complete", null, null);
                        }

                        // Fresh check: verify the reviewer has no new unresolved comments
                        // that arrived after the current batch was captured
                        try
                        {
                            var freshComments = await PrStatusFetcher.FetchUnresolvedCommentsAsync(
                                state.Repository, state.PrNumber, state.PrAuthor, state.CurrentUser);
                            var hasUnresolved = freshComments.Any(c =>
                                string.Equals(c.Author, reviewer, StringComparison.OrdinalIgnoreCase) && !c.IsWaitingForReply);
                            if (hasUnresolved)
                            {
                                DebugLogger.Log("AutoExec", $"request_review {reviewer}: skipped — reviewer still has unresolved comments");
                                return MonitorTransitions.ProcessEvent(state, "task_complete", null, null);
                            }
                        }
                        catch (Exception ex)
                        {
                            // Non-critical — proceed with re-request if fresh check fails
                            DebugLogger.Log("AutoExec", $"request_review fresh check failed (non-critical): {ex.Message}");
                        }

                        var (success, output) = await GitHubCliExecutor.RequestReviewAsync(state.Repository, state.PrNumber, reviewer);
                        DebugLogger.Log("AutoExec", $"request_review {reviewer}: success={success}");
                        // Non-critical — continue even if re-request fails
                        if (!success)
                            DebugLogger.Log("AutoExec", $"request_review failed (non-critical): {output}");
                    }
                    return MonitorTransitions.ProcessEvent(state, "task_complete", null, null);
                }
            case "merge_pr":
                {
                    if (await RecheckBeforeMergeAsync(state, cancellationToken) is { } changed)
                        return changed;

                    var (success, output) = await GitHubCliExecutor.MergePrAsync(state.Repository, state.PrNumber, state.HeadSha);
                    DebugLogger.Log("AutoExec", $"merge_pr #{state.PrNumber}: success={success}");

                    if (!success)
                    {
                        if (await FetchMovedHeadAsync(state) is { } movedHead)
                            return MonitorTransitions.BuildMergeHeadMovedAction(state, movedHead);

                        // Detect branch policy failure — offer richer choices
                        var isBranchPolicy = output.Contains("policy prohibits") || output.Contains("not mergeable");
                        if (state.AutoMode && isBranchPolicy)
                            return MonitorTransitions.BuildAutoMergeBlockedAction(state, output);

                        state.CurrentState = MonitorStateId.AwaitingUser;

                        if (isBranchPolicy)
                        {
                            return new MonitorAction
                            {
                                Action = "ask_user",
                                Question = $"Failed to merge PR: {output}. What would you like to do?",
                                Choices = ["Force merge (--admin)", "Wait for another approver", "Resume monitoring", "I'll handle it myself"]
                            };
                        }

                        return new MonitorAction
                        {
                            Action = "ask_user",
                            Question = $"Failed to merge PR: {output}. What would you like to do?",
                            Choices = ["Resume monitoring", "I'll handle it myself"]
                        };
                    }

                    // Merge succeeded — write to log and return merged action
                    var mergedLine = $"STOPPED|{DateTime.Now:hh:mm tt}|🟣 PR #{state.PrNumber} merged successfully";
                    try { await File.AppendAllTextAsync(state.LogFile, mergedLine + Environment.NewLine); }
                    catch { }
                    state.CurrentState = MonitorStateId.Stopped;
                    return new MonitorAction
                    {
                        Action = "merged",
                        Message = $"🟣 PR #{state.PrNumber} merged successfully! {output}"
                    };
                }
            case "merge_pr_admin":
                {
                    if (await RecheckBeforeMergeAsync(state, cancellationToken) is { } changed)
                        return changed;

                    var (success, output) = await GitHubCliExecutor.MergePrAdminAsync(state.Repository, state.PrNumber, state.HeadSha);
                    DebugLogger.Log("AutoExec", $"merge_pr_admin #{state.PrNumber}: success={success}");

                    if (!success)
                    {
                        if (await FetchMovedHeadAsync(state) is { } movedHead)
                            return MonitorTransitions.BuildMergeHeadMovedAction(state, movedHead);

                        state.CurrentState = MonitorStateId.AwaitingUser;
                        return new MonitorAction
                        {
                            Action = "ask_user",
                            Question = $"Failed to admin-merge PR: {output}. What would you like to do?",
                            Choices = ["Resume monitoring", "I'll handle it myself"]
                        };
                    }

                    var adminMergedLine = $"STOPPED|{DateTime.Now:hh:mm tt}|🟣 PR #{state.PrNumber} merged (admin) successfully";
                    try { await File.AppendAllTextAsync(state.LogFile, adminMergedLine + Environment.NewLine); }
                    catch { }
                    state.CurrentState = MonitorStateId.Stopped;
                    return new MonitorAction
                    {
                        Action = "merged",
                        Message = $"🟣 PR #{state.PrNumber} merged (admin) successfully! {output}"
                    };
                }
            case "run_new_build":
                {
                    // Fetch the latest HEAD SHA — state.HeadSha may be stale if commits were pushed
                    var freshPr = await PrStatusFetcher.FetchPrInfoAsync(state.Repository, state.PrNumber);
                    var latestSha = !string.IsNullOrWhiteSpace(freshPr.HeadSha)
                        ? freshPr.HeadSha
                        : state.HeadSha;

                    if (string.IsNullOrWhiteSpace(latestSha))
                    {
                        DebugLogger.Error("AutoExec", "run_new_build: Unable to determine latest HEAD SHA; aborting.");
                        state.CurrentState = MonitorStateId.AwaitingUser;
                        return new MonitorAction
                        {
                            Action = "ask_user",
                            Question = "Failed to determine the latest commit SHA to trigger a new build. What would you like to do?",
                            Choices = ["Resume monitoring", "I'll handle it myself"]
                        };
                    }

                    if (latestSha != state.HeadSha)
                    {
                        DebugLogger.Log("AutoExec", $"HeadSha updated: {ShortSha(state.HeadSha)} → {ShortSha(latestSha)}");
                        state.HeadSha = latestSha;
                    }

                    var (success, output) = await GitHubCliExecutor.PushEmptyCommitAsync(
                        state.Repository, state.HeadBranch, latestSha);
                    DebugLogger.Log("AutoExec", $"run_new_build: success={success}, output={output}");

                    if (!success)
                    {
                        state.CurrentState = MonitorStateId.AwaitingUser;
                        return new MonitorAction
                        {
                            Action = "ask_user",
                            Question = $"Failed to trigger new build: {output}. What would you like to do?",
                            Choices = ["Resume monitoring", "I'll handle it myself"]
                        };
                    }

                    return new MonitorAction { Action = "polling", Message = $"New CI run triggered — {output}. Resuming monitoring." };
                }
            case "apply_auto_results":
                {
                    await AutoResultsApplier.ApplyAsync(state, cancellationToken: cancellationToken);
                    return MonitorTransitions.ProcessEvent(state, "task_complete", null, null);
                }
            case "re_request_stale_reviews":
                {
                    var failures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var reviewer in state.PendingStaleApprovalNotifications)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var (success, output) = await GitHubCliExecutor.RequestReviewAsync(state.Repository, state.PrNumber, reviewer);
                        DebugLogger.Log("AutoExec", $"re_request_stale_reviews {reviewer}: success={success}{(success ? "" : $", output={output}")}");
                        if (!success)
                            failures[reviewer] = output;
                    }
                    return MonitorTransitions.CompleteStaleReviewRequests(state, failures);
                }
            default:
                DebugLogger.Error("AutoExec", $"Unknown auto_execute task: {action.Task}");
                return MonitorTransitions.ProcessEvent(state, "task_complete", null, null);
        }
    }

    /// <summary>
    /// After a failed merge, returns the PR's current head if it moved past the evaluated commit, so the new commit is
    /// evaluated instead of the failure being reported. Returns null when the head is unchanged or can't be read.
    /// </summary>
    private static async Task<string?> FetchMovedHeadAsync(MonitorState state)
    {
        try
        {
            var current = (await PrStatusFetcher.FetchPrInfoAsync(state.Repository, state.PrNumber)).HeadSha;
            return string.IsNullOrEmpty(current) || string.Equals(current, state.HeadSha, StringComparison.OrdinalIgnoreCase)
                ? null
                : current;
        }
        catch (Exception ex)
        {
            DebugLogger.Log("AutoExec", $"Could not read the PR head after a failed merge: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Post the agent's pending reply text to the review thread via the REST API.
    /// Retries up to 2 times on transient failures. Returns true if posted (or nothing to post).
    /// </summary>
    private static async Task<bool> PostPendingReplyAsync(MonitorState state, CommentInfo comment)
    {
        if (string.IsNullOrWhiteSpace(state.PendingReplyText))
            return true;

        var replyText = state.PendingReplyText;
        // Cleared before posting so a failed post can never leak this text into another thread.
        state.PendingReplyText = null;
        return await PostReplyAsync(state, comment, replyText);
    }

    /// <summary>
    /// Post a reply to a review thread via the REST API, retrying transient failures. Returns true if posted.
    /// </summary>
    internal static async Task<bool> PostReplyAsync(MonitorState state, CommentInfo comment, string replyText)
    {
        if (!comment.RestCommentId.HasValue)
        {
            DebugLogger.Error("AutoExec", $"Cannot post reply — no RestCommentId for thread {comment.Id}");
            return false;
        }

        const int maxRetries = 3;
        for (int attempt = 1; attempt <= maxRetries; attempt++)
        {
            var (success, output) = await GitHubCliExecutor.PostThreadReplyAsync(
                state.Repository, state.PrNumber, comment.RestCommentId.Value, replyText);
            DebugLogger.Log("AutoExec", $"post_thread_reply {comment.Id} (REST ID {comment.RestCommentId.Value}): attempt={attempt}, success={success}");

            if (success)
                return true;

            DebugLogger.Error("AutoExec", $"Failed to post reply (attempt {attempt}/{maxRetries}): {output}");
            if (attempt < maxRetries)
                await Task.Delay(TimeSpan.FromSeconds(2 * attempt));
        }

        return false;
    }

    private async Task SleepWithInterruptsAsync(MonitorSession session, int sleepSeconds, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        DebugLogger.Log("Sleep", $"Entering: {sleepSeconds}s, pending={session.PendingTriggerContent ?? "null"}, ct.cancelled={ct.IsCancellationRequested}");

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(sleepSeconds));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

        var timeoutTask = Task.Delay(TimeSpan.FromSeconds(sleepSeconds), linkedCts.Token);
        var triggerTask = session.WaitForTriggerAsync(linkedCts.Token);

        if (timeoutTask.IsCompleted || triggerTask.IsCompleted)
            DebugLogger.Log("Sleep", $"PRE-COMPLETED: timeout={timeoutTask.Status}, trigger={triggerTask.Status}");

        try
        {
            var completedTask = await Task.WhenAny(timeoutTask, triggerTask);
            sw.Stop();
            var winner = completedTask == timeoutTask ? "timeout" : "trigger";
            DebugLogger.Log("Sleep", $"WhenAny resolved: winner={winner} ({completedTask.Status}), elapsed={sw.ElapsedMilliseconds}ms, timeout={timeoutTask.Status}, trigger={triggerTask.Status}");
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            sw.Stop();
            DebugLogger.Log("Sleep", $"Timeout (normal), elapsed={sw.ElapsedMilliseconds}ms");
        }
        finally
        {
            session.ResetTriggerWait();
        }
    }

    private static bool IsAfterHours()
    {
        var now = DateTime.Now;
        if (now.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) return true;
        return now.Hour < 9 || now.Hour >= 18;
    }

    private static int SecondsUntilNextWorkday9AM()
    {
        var now = DateTime.Now;
        var next = now.Date.AddHours(9);
        if (now.Hour >= 9) next = next.AddDays(1);
        while (next.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            next = next.AddDays(1);
        return Math.Max(60, (int)(next - now).TotalSeconds);
    }

    private static int CalculateSleepSeconds(MonitorState state)
    {
        // After-hours check
        if (IsAfterHours())
        {
            // If extended, use normal polling
            if (state.AfterHoursExtendedUntil.HasValue && state.AfterHoursExtendedUntil.Value > DateTime.Now)
            {
                // Fall through to normal adaptive logic
            }
            else
            {
                // Clear any expired extension
                state.AfterHoursExtendedUntil = null;
                var secs = SecondsUntilNextWorkday9AM();
                DebugLogger.Log("Sleep", $"After-hours sleep: {secs}s until next 9AM");
                return secs;
            }
        }
        else
        {
            // Working hours — clear any stale extension
            if (state.AfterHoursExtendedUntil.HasValue)
                state.AfterHoursExtendedUntil = null;
        }

        // Adaptive polling: shorter when checks are in progress, longer when all complete
        var checks = state.Checks;
        if (checks.InProgress > 0 || checks.Queued > 0)
            return 60; // Checks still running — poll every minute
        if (checks.Total == 0)
            return 30; // No checks yet — poll more frequently
        return 120; // All checks complete — poll every 2 minutes
    }

    /// <summary>
    /// Re-requests review from reviewers whose unresolved comments are ALL waiting-for-reply
    /// (i.e., we've replied to every one) but whose review hasn't been re-requested yet.
    /// Uses the GitHub API to check who already has a pending review request — no in-memory
    /// tracking needed. This is resilient to session interruptions and restarts.
    /// </summary>
    private static async Task ReRequestReviewForFullyRepliedReviewersAsync(
        MonitorState state, List<CommentInfo> waitingForReply, List<CommentInfo> needsAction)
    {
        if (waitingForReply.Count == 0)
            return;

        // Fetch current requested reviewers from GitHub — this is the source of truth
        var alreadyRequested = await PrStatusFetcher.FetchRequestedReviewersAsync(
            state.Repository, state.PrNumber);

        // If the API call failed, skip re-request logic to avoid false positives
        if (alreadyRequested is null)
        {
            DebugLogger.Log("PollLoop", "Skipping re-request catch-up — FetchRequestedReviewersAsync failed");
            return;
        }

        // Get unique reviewers with waiting-for-reply comments.
        // Auto mode never re-requests bots (see AutoResultsApplier): a bot's re-review brings new comments for it to answer, looping.
        var reviewersWithWaiting = waitingForReply
            .Where(c => !string.IsNullOrEmpty(c.Author) && !(state.AutoMode && PrStatusFetcher.IsBotReviewer(c.Author)))
            .Select(c => c.Author)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Combine all comments for the shared check
        var allComments = needsAction.Concat(waitingForReply).ToList();

        foreach (var reviewer in reviewersWithWaiting)
        {
            // Use the shared core check with GitHub's requested_reviewers as the already-requested set
            if (!MonitorTransitions.ShouldReRequestReview(
                    reviewer, state.PrAuthor, state.CurrentUser,
                    alreadyRequested, allComments))
                continue;

            DebugLogger.Log("PollLoop", $"Re-requesting review from {reviewer} — all their comments are waiting-for-reply");
            var (success, output) = await GitHubCliExecutor.RequestReviewAsync(state.Repository, state.PrNumber, reviewer);
            if (success)
                DebugLogger.Log("PollLoop", $"Re-requested review from {reviewer}");
            else
                DebugLogger.Log("PollLoop", $"Failed to re-request review from {reviewer} (non-critical): {output}");
        }
    }

    private static string BuildStatusLine(MonitorState state)
    {
        var c = state.Checks;
        var timestamp = DateTime.Now.ToString("hh:mm tt");
        var approvalNames = state.Approvals.Select(a => new { name = a.Author }).ToList();
        var staleNames = state.StaleApprovals.Select(a => new { name = a.Author }).ToList();
        var unresolvedSummary = state.UnresolvedComments.Select(u => new
        {
            id = u.Id,
            author = u.Author,
            summary = u.Body.Length > 200 ? u.Body[..200] + "..." : u.Body,
            url = u.Url
        }).ToList();
        var waitingSummary = state.WaitingForReplyComments.Select(u => new
        {
            id = u.Id,
            author = u.Author,
            summary = u.Body.Length > 200 ? u.Body[..200] + "..." : u.Body,
            url = u.Url
        }).ToList();

        var sleepSeconds = CalculateSleepSeconds(state);
        var isAfterHours = IsAfterHours()
            && !(state.AfterHoursExtendedUntil.HasValue && state.AfterHoursExtendedUntil.Value > DateTime.Now);

        var statusObj = new
        {
            checks = new { c.Passed, c.Failed, c.InProgress, c.Pending, c.Queued, c.Cancelled, c.Total, failures = state.FailedChecks.Select(f => new { f.Name, f.Reason, f.Url }).ToList() },
            approvals = approvalNames,
            stale_approvals = staleNames,
            unresolved = unresolvedSummary,
            waiting_for_reply = waitingSummary,
            next_check_seconds = sleepSeconds,
            after_hours = isAfterHours,
            timestamp
        };

        return $"STATUS|{JsonSerializer.Serialize(statusObj, _jsonOptions)}";
    }

    private static async Task WriteLogEntryAsync(MonitorState state, MonitorAction action)
    {
        try
        {
            var timestamp = DateTime.Now.ToString("hh:mm tt");
            string? line = action.Action switch
            {
                "ask_user" when action.Question != null => BuildTerminalLogLine(state, action),
                "execute" when state.AutoMode && action.Message != null =>
                    $"TERMINAL|{JsonSerializer.Serialize(new { state = TerminalStatePresentation.AutoWorkingState, description = action.Message }, _jsonOptions)}",
                "stop" => $"STOPPED|{timestamp}|{action.Message}",
                "merged" => $"STOPPED|{timestamp}|{action.Message}",
                "polling" => $"RESUMING|{timestamp}|Resuming monitoring...",
                _ => null
            };

            if (line != null)
            {
                await File.AppendAllTextAsync(state.LogFile, line + Environment.NewLine);
            }
        }
        catch { /* ignore log write failures */ }
    }

    /// <summary>
    /// Write an ELICITED| log line when the user makes a choice via MCP elicitation.
    /// Format: ELICITED|hh:mm tt|choice_value
    /// </summary>
    private static async Task WriteElicitedLogEntryAsync(MonitorState state, string choiceValue)
    {
        try
        {
            var timestamp = DateTime.Now.ToString("hh:mm tt");
            var line = $"ELICITED|{timestamp}|{choiceValue}";
            await File.AppendAllTextAsync(state.LogFile, line + Environment.NewLine);
        }
        catch { /* ignore log write failures */ }
    }

    /// <summary>
    /// Build a TERMINAL| log line with JSON payload that the viewer can parse.
    /// Format: TERMINAL|{"state":"ci_failure","description":"[01:22 PM] ❌ PR #56484 has CI failures..."}
    /// </summary>
    private static string BuildTerminalLogLine(MonitorState state, MonitorAction action)
    {
        var viewerState = TerminalStatePresentation.GetViewerState(state.LastTerminalState);
        var terminalObj = new { state = viewerState, description = action.Question ?? "" };
        return $"TERMINAL|{JsonSerializer.Serialize(terminalObj, _jsonOptions)}";
    }

    /// <summary>
    /// Checks if a viewer is already running for this PR and launches one if not.
    /// Uses a PID file written by the viewer process for reliable detection.
    /// </summary>
    private static void LaunchViewerIfNeeded(MonitorState state)
    {
        try
        {
            var pidFile = state.LogFile + ".viewer.pid";

            // Check if a viewer is already running for this PR via PID file
            if (File.Exists(pidFile))
            {
                if (int.TryParse(File.ReadAllText(pidFile).Trim(), out var pid))
                {
                    try
                    {
                        var existing = Process.GetProcessById(pid);
                        if (!existing.HasExited)
                            return;
                    }
                    catch (ArgumentException)
                    {
                        // Process no longer exists — stale PID file
                    }
                }

                File.Delete(pidFile);
            }

            // Wait for any in-progress update to finish so the exe exists
            UpdateService.UpdateLock.Wait(TimeSpan.FromSeconds(30));
            try
            {
                var isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
                var viewerExe = isWindows ? "PrCopilot.exe" : "PrCopilot";
                var viewerPath = Path.Combine(AppContext.BaseDirectory, viewerExe);
                var viewerCommand =
                    $"{QuoteForShell(viewerPath)} --viewer --pr {state.PrNumber} " +
                    $"--log {QuoteForShell(state.LogFile)} --trigger {QuoteForShell(state.TriggerFile)} --debug {QuoteForShell(state.DebugLogFile)}";

                if (isWindows)
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "wt.exe",
                        Arguments = $"-w 0 new-tab -- {viewerCommand}",
                        UseShellExecute = false,
                        CreateNoWindow = true
                    });
                }
                else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                {
                    StartViewerOnMac(viewerCommand);
                }
            }
            finally
            {
                UpdateService.UpdateLock.Release();
            }
        }
        catch
        {
            // Viewer launch is best-effort — don't crash monitoring if it fails
        }
    }

    internal static string QuoteForShell(string value)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return $"\"{value.Replace("\"", "\\\"")}\"";
        return $"'{value.Replace("'", "'\\''")}'";
    }

    private static void StartViewerOnMac(string viewerCommand)
    {
        var escaped = EscapeAppleScriptString(viewerCommand);

        // Prefer iTerm when installed; otherwise fall back to Terminal.app.
        if (Directory.Exists("/Applications/iTerm.app"))
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "osascript",
                    Arguments = $"-e \"tell application \\\"iTerm\\\" to create window with default profile command \\\"{escaped}\\\"\"",
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                return;
            }
            catch
            {
                // Fall through to Terminal.app
            }
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = "osascript",
            Arguments = $"-e \"tell application \\\"Terminal\\\" to do script \\\"{escaped}\\\"\"",
            UseShellExecute = false,
            CreateNoWindow = true
        });
    }

    private static string EscapeAppleScriptString(string value)
    {
        return value.Replace("\\", "\\\\").Replace("\"", "\\\"");
    }
}
