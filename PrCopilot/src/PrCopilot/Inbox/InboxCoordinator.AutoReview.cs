// Licensed under the MIT License.

using System.Text;
using System.Text.Json;
using PrCopilot.Services;

namespace PrCopilot.Inbox;

internal sealed partial class InboxCoordinator
{
    private string FooterText => InboxHandoffFiles.ReviewFooter(_store.Account);
    private string Footer => "\n\n---\n" + FooterText;
    private const int MaxRechecks = 2;
    private const int MaxRejections = 3;
    private const int MaxResumes = 3;
    private static readonly InboxAutoReviewOptions AutoDisabled = new();
    private static readonly TimeSpan AutoLaunchGrace = TimeSpan.FromMinutes(5);
    private readonly SemaphoreSlim _autoGate = new(1, 1);
    private readonly Dictionary<string, DateTimeOffset> _autoWaiting = new(StringComparer.Ordinal);
    private DateTimeOffset _lastDiscovery = DateTimeOffset.MinValue;
    private int _autoWorkersStopped;
    private bool _autoSupervised;

    private InboxAutoReviewOptions AutoOptions =>
        _autoGitHub != null && _autoLauncher != null ? _autoSettings.Current : AutoDisabled;

    /// <summary>The manager's routing of an item waiting for clarification: auto review continues with the user's answer, if any.</summary>
    public InboxItem ReleaseAutoClarify(string itemId, long expectedVersion, string? instructions)
    {
        var item = _store.ReleaseAutoClarify(itemId, expectedVersion, instructions, _clock.GetUtcNow());
        Changed();
        Refresh();
        return item;
    }

    /// <summary>Serves a worker's auto review call. Only the manager touches GitHub on the worker's behalf.</summary>
    public async Task<InboxAutoResponse> AutoReviewAsync(InboxAutoRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.SchemaVersion != 1 || !Enum.IsDefined(request.Operation))
            throw new InvalidOperationException("Unsupported auto review protocol.");
        if (_autoGitHub == null || _autoLauncher == null)
            throw new InvalidOperationException("Auto review is not available in this inbox manager.");
        await _autoGate.WaitAsync(cancellationToken);
        try
        {
            var job = AuthorizeAuto(request);
            var item = _store.GetItem(job.ItemId);
            var options = _autoSettings.Current;
            var result = !options.Enabled
                ? Finish(job, InboxAutoOutcome.Released, "Auto review was disabled before this review finished.", "cancelled")
                : request.Operation == InboxAutoOperation.Context
                    ? await AutoContextAsync(job, item, options, cancellationToken)
                    : await SubmitAutoReviewAsync(job, item, options, request.ReviewJson, cancellationToken);
            return new InboxAutoResponse { Success = true, Result = result };
        }
        finally
        {
            _autoGate.Release();
            Changed();
        }
    }

    private async Task<List<string>> RunAutoReviewAsync(CancellationToken cancellationToken)
    {
        List<string> errors = [];
        if (_autoGitHub == null || _autoLauncher == null)
            return errors;
        var options = _autoSettings.Current;
        if (_autoSettings.Error != null)
            errors.Add(_autoSettings.Error);
        await RecoverAutoPostsAsync(errors, cancellationToken);
        if (!options.Enabled)
        {
            ClaimAutoReviews(options, _clock.GetUtcNow());
            return errors;
        }
        var enabledSince = _store.AutoReviewEnabledSince(_clock.GetUtcNow());
        try
        {
            await DiscoverAutoReviewsAsync(options, enabledSince, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DebugLogger.Error("InboxAutoDiscovery", ex);
            errors.Add($"Auto review discovery: {ex.Message}");
        }
        ClaimAutoReviews(options, _clock.GetUtcNow());
        try
        {
            await DispatchAutoReviewsAsync(options, enabledSince, errors, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DebugLogger.Error("InboxAutoDispatch", ex);
            errors.Add($"Auto review dispatch: {ex.Message}");
        }
        return errors;
    }

    /// <summary>Moves matching items into auto review, and hands back the ones it no longer applies to.</summary>
    private void ClaimAutoReviews(InboxAutoReviewOptions options, DateTimeOffset now)
    {
        var changed = false;
        foreach (var item in _store.ListItems())
        {
            try
            {
                var route = InboxAutoReviewRouting.Route(item, options, now);
                if (route == null)
                {
                    if (item.State is InboxItemState.AutoPending or InboxItemState.AutoClarify && item.ActiveEngagementId == null)
                    {
                        _store.ReleaseAutoReview(item.Id, item.Version,
                            options.Enabled ? "Auto review no longer applies to this item." : "Auto review is disabled.", now);
                        _autoWaiting.Remove(item.Id);
                        changed = true;
                    }
                    continue;
                }
                if (item.State != route.State || item.Auto?.Rule != route.Rule.Name ||
                    (route.Initial && !item.Signals.Any(s => s.Kind == InboxSignalKind.AutoReview)))
                {
                    _store.ClaimAutoReview(item.Id, item.Version, route.Rule.Name, route.State, now);
                    changed = true;
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException)
            {
                // A concurrent change; the next poll routes the item from its new version.
                DebugLogger.Error("InboxAutoClaim", ex);
            }
        }
        if (changed)
            Changed();
    }

    /// <summary>Finds matching open pull requests that never notified the user and tracks them so they get their initial review.</summary>
    private async Task DiscoverAutoReviewsAsync(InboxAutoReviewOptions options, DateTimeOffset enabledSince,
        CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        if (now - _lastDiscovery < TimeSpan.FromMinutes(options.DiscoveryIntervalMinutes))
            return;
        _lastDiscovery = now;
        var account = _store.Account;
        var known = _store.ListItems().Select(i => PullRequestKey(i.Evidence.Repository, i.Evidence.Number))
            .ToHashSet(StringComparer.Ordinal);
        var skips = _store.AutoReviewSkips();
        var searches = options.Rules.SelectMany(rule => rule.Repositories.SelectMany(repository =>
                rule.Authors.Select(author => (Repository: repository, Author: InboxRule.Normalize(author)))))
            .Distinct().ToList();
        foreach (var (repository, author) in searches)
        {
            foreach (var hit in await _autoGitHub!.SearchOpenPullRequestsAsync(account, repository, author, cancellationToken))
            {
                var key = PullRequestKey(repository, hit.Number);
                if (hit.IsDraft || known.Contains(key) || skips.ContainsKey(key))
                    continue;
                var rule = options.Rules.FirstOrDefault(r => r.Matches(repository, hit.Author, hit.Title));
                if (rule == null)
                    continue;
                if (hit.CreatedAt < enabledSince)
                {
                    var pull = await _autoGitHub.GetPullRequestAsync(account, repository, hit.Number, cancellationToken);
                    var human = HumanReviewer(pull);
                    if (human != null || pull.ReviewsTruncated)
                    {
                        _store.AddAutoReviewSkip(key, human != null
                            ? $"@{human} reviewed it before auto review was enabled."
                            : "It has more reviews than could be checked for one by a person.");
                        continue;
                    }
                }
                var evidence = await _github.GetPullRequestEvidenceAsync(account, repository, hit.Number, cancellationToken);
                var signal = InboxAutoReviewRouting.InitialSignal(evidence, rule.Name, account.Login, _clock.GetUtcNow());
                if (_store.UpsertEvidence(evidence with { Signals = [.. evidence.Signals, signal] }, _clock.GetUtcNow(),
                    _options.ClosedMentionWindow) != null)
                    known.Add(key);
            }
        }
    }

    private async Task DispatchAutoReviewsAsync(InboxAutoReviewOptions options, DateTimeOffset enabledSince, List<string> errors,
        CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        var jobs = _store.ListEngagements().Where(j => j.Mode == InboxEngagementMode.Auto).ToList();
        var running = jobs.Count(j => j.IsUnfinished);
        var today = jobs.Count(j => now - j.CreatedAt < TimeSpan.FromDays(1));
        List<(InboxItem Item, InboxRule Rule, int Attempts)> launchable = [];
        foreach (var item in _store.ListItems()
            .Where(i => i.State == InboxItemState.AutoPending && i.ActiveEngagementId == null && !i.IsSnoozed(now))
            .OrderBy(InboxPriority.Tier).ThenBy(InboxPriority.WaitingSince).ThenBy(i => i.Id, StringComparer.Ordinal))
        {
            var rule = InboxAutoReviewRouting.RuleFor(item, options);
            if (rule == null)
                continue;
            var attempts = jobs.Count(j => j.ItemId == item.Id && j.SignalGeneration == item.Generation &&
                (item.Auto?.ClaimedAt is not { } claimed || j.CreatedAt >= claimed));
            // Exhausted items reach the user even when the launch quotas are used up.
            if (attempts >= options.MaxAttemptsPerSignal)
            {
                var last = jobs.Where(j => j.ItemId == item.Id).MaxBy(j => j.CreatedAt);
                _store.ParkAutoReview(item.Id, item.Version,
                    $"Auto review stopped after {attempts} attempts: {last?.Summary ?? "no outcome was recorded"}", now);
                Changed();
                continue;
            }
            launchable.Add((item, rule, attempts));
        }
        bool Full() => running >= options.MaxConcurrent || (options.MaxPerDay is { } cap && today >= cap);
        if (Full())
            return;
        foreach (var (item, rule, attempts) in launchable)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (await DispatchAsync(item, rule, attempts + 1, options, enabledSince, cancellationToken))
                {
                    running++;
                    today++;
                    if (Full())
                        return;
                }
            }
            catch (Exception ex) when (ex is InboxGitHubException or InvalidOperationException or IOException)
            {
                DebugLogger.Error("InboxAutoDispatch", ex);
                errors.Add($"Auto review of {item.Evidence.Repository}#{item.Evidence.Number}: {ex.Message}");
            }
        }
    }

    /// <summary>Checks one pending item against GitHub and launches its worker when every gate is clear.</summary>
    private async Task<bool> DispatchAsync(InboxItem item, InboxRule rule, int attempt, InboxAutoReviewOptions options,
        DateTimeOffset enabledSince, CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        var repository = item.Evidence.Repository;
        var pull = await _autoGitHub!.GetPullRequestAsync(_store.Account, repository, item.Evidence.Number, cancellationToken);
        if (pull.State != "OPEN")
        {
            await ReleaseWithFreshEvidenceAsync(item, "The pull request is no longer open.", cancellationToken);
            return false;
        }
        // A person's request names the pull request directly; without one, the author and title are what make it a match.
        var request = rule.Channel == null ? null : item.PendingSignals
            .Where(s => s.Kind == InboxSignalKind.ChannelRequest && string.Equals(s.Target, rule.Name, StringComparison.OrdinalIgnoreCase))
            .MaxBy(s => s.CreatedAt);
        if (request != null)
        {
            var declined = pull.IsDraft ? "it is a draft"
                : await ReviewedSinceAsync(item, request.CreatedAt, cancellationToken) ? "you reviewed it after the request" : null;
            if (declined != null)
            {
                _store.DeclineChannelRequest(item.Id, item.Version, rule.Name,
                    $"The review {request.Actor} asked for in {rule.Channel!.Label()} was not started: {declined}.", now);
                Changed();
                return false;
            }
        }
        // The title alone can be copied by a person; the author must be the rule's bot account.
        else if (pull.Author.Type != "Bot" || !rule.Authors.Any(a => InboxRule.SameLogin(a, pull.Author.Login)))
        {
            _store.SkipAutoReview(item.Id, item.Version,
                $"Auto review skipped: @{pull.Author.Login} ({pull.Author.Type}) is not an author rule '{rule.Name}' trusts.", now);
            Changed();
            return false;
        }
        else if (!rule.TitleMatches(pull.Title))
        {
            await ReleaseWithFreshEvidenceAsync(item, $"The title no longer matches auto review rule '{rule.Name}'.", cancellationToken);
            return false;
        }
        if (pull.IsDraft)
            return false;
        var initial = item.Auto?.InitialDone != true;
        var humans = pull.Reviewers.Where(r => r.Type == "User").Select(r => r.Login).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var self = humans.FirstOrDefault(login => string.Equals(login, _store.Account.Login, StringComparison.OrdinalIgnoreCase));
        if (request == null && initial && (self != null || (pull.CreatedAt < enabledSince && (humans.Count > 0 || pull.ReviewsTruncated))))
        {
            _store.SkipAutoReview(item.Id, item.Version, self != null
                ? "Auto review skipped: you already reviewed it."
                : humans.Count > 0
                    ? $"Auto review skipped: @{humans[0]} reviewed it before auto review was enabled."
                    : "Auto review skipped: it has more reviews than could be checked for one by a person.", now);
            Changed();
            return false;
        }
        if (rule.EngagePaths.Count > 0)
        {
            var files = await _autoGitHub.GetFilesAsync(_store.Account, repository, item.Evidence.Number, cancellationToken);
            var engaging = rule.EngagingPaths(files.SelectMany(f => f.PreviousPath is { } previous ? [f.Path, previous] : new[] { f.Path }));
            if (engaging.Count > 0)
            {
                await EngageForRuleAsync(item, rule, request, engaging, cancellationToken);
                return false;
            }
        }
        var gate = await AutomatedReviewGateAsync(repository, pull, options, cancellationToken);
        if (gate != null)
        {
            if (!_autoWaiting.TryGetValue(item.Id, out var since))
                _autoWaiting[item.Id] = since = now;
            if (now - since >= TimeSpan.FromMinutes(options.AutomatedReviewWaitMinutes))
            {
                _autoWaiting.Remove(item.Id);
                _store.ParkAutoReview(item.Id, item.Version,
                    $"Auto review did not start: {gate} was still running after {options.AutomatedReviewWaitMinutes} minutes.", now);
                Changed();
            }
            return false;
        }
        _autoWaiting.Remove(item.Id);
        // A person may have asked something since the user's last review; the manager routes that before a re-review runs.
        if (!initial && (item.Auto?.ReleasedGeneration ?? 0) < item.Generation &&
            await HumanRepliesAsync(item, cancellationToken) is { } replies)
        {
            _store.ClarifyAutoReview(item.Id, item.Version, replies, now);
            Changed();
            return false;
        }

        var reservation = InboxHandoffFiles.CreateReservation(ProfileDirectory, ManagerSessionFolder, item, now, item.Auto?.Instructions) with
        {
            Mode = InboxEngagementMode.Auto,
            Auto = new InboxAutoReviewState
            {
                Rule = rule.Name,
                Post = options.Post,
                Initial = initial,
                HeadSha = pull.HeadSha,
                BaseSha = pull.BaseSha,
                Attempt = attempt,
                MaxComments = options.MaxComments,
                Request = rule.Channel == null ? null : $"a request in the '{rule.Channel.Label()}' Teams channel"
            }
        };
        var engagement = _store.ReserveEngagement(reservation, item.Version, userApproved: false, now);
        if (engagement.Id != reservation.Id)
            return false;
        Changed();
        try
        {
            var written = await InboxHandoffFiles.WriteAsync(engagement, item, _store.Account,
                _store.ListEngagements().Where(j => j.ItemId == item.Id && j.Id != engagement.Id).ToList(), cancellationToken);
            _store.SaveHandoff(engagement.Id, written.HandoffHash
                ?? throw new InvalidOperationException("The handoff writer did not return a content hash."));
            var started = _autoLauncher!.Start(written, options);
            _store.UpdateAutoEngagement(engagement.Id, auto => auto with
            {
                ProcessId = started.ProcessId,
                ProcessStartedAt = started.StartedAt,
                LogPath = started.LogPath
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DebugLogger.Error("InboxAutoLaunch", ex);
            _store.CompleteAutoReview(engagement.Id, InboxAutoOutcome.Failed, $"The auto review worker could not start: {ex.Message}",
                null, _clock.GetUtcNow());
        }
        Changed();
        return true;
    }

    private async Task<string?> AutomatedReviewGateAsync(string repository, InboxAutoReviewData.PullRequest pull,
        InboxAutoReviewOptions options, CancellationToken cancellationToken)
    {
        var reviewer = pull.PendingReviewers.FirstOrDefault(r => options.IsAutomatedReviewer(r.Login));
        if (reviewer != null)
            return $"the requested review by {reviewer.Login}";
        if (options.AutomatedReviewWorkflows.Count == 0)
            return null;
        var runs = await _autoGitHub!.GetWorkflowRunsAsync(_store.Account, repository, pull.HeadSha, cancellationToken);
        var active = runs.FirstOrDefault(run => options.IsAutomatedWorkflow(run.Name) &&
            run.Status is "queued" or "in_progress" or "waiting" or "requested" or "pending");
        return active == null ? null : $"the {active.Name} workflow";
    }

    // Evidence still showing the old title or state would let the next claim pass take the item right back.
    private async Task ReleaseWithFreshEvidenceAsync(InboxItem item, string reason, CancellationToken cancellationToken)
    {
        var released = _store.ReleaseAutoReview(item.Id, item.Version, reason, _clock.GetUtcNow());
        Changed();
        var evidence = await _github.RefreshEvidenceAsync(_store.Account, released.Evidence, cancellationToken);
        _store.UpsertEvidence(evidence, _clock.GetUtcNow(), _options.ClosedMentionWindow);
        Changed();
    }

    /// <summary>Comments by people since the user's last activity on the pull request, or null when there are none.</summary>
    private async Task<string?> HumanRepliesAsync(InboxItem item, CancellationToken cancellationToken)
    {
        var account = _store.Account;
        var conversation = await _autoGitHub!.GetConversationAsync(account, item.Evidence.Repository, item.Evidence.Number,
            cancellationToken);
        var mine = conversation.Entries.Where(e => InboxRule.SameLogin(e.Author, account.Login))
            .Select(e => e.CreatedAt).DefaultIfEmpty(DateTimeOffset.MinValue).Max();
        var replies = conversation.Entries.Where(e => e.AuthorType == "User" &&
                !InboxRule.SameLogin(e.Author, account.Login) && e.CreatedAt > mine)
            .OrderBy(e => e.CreatedAt).ToList();
        if (replies.Count == 0)
            return null;
        return string.Join("\n", replies.TakeLast(5).Select(e => $"@{e.Author} ({e.Url}): {Clip(e.Body, 300)}")) +
            (replies.Count > 5 ? $"\n({replies.Count - 5} earlier replies omitted)" : "");
    }

    /// <summary>
    /// Fails auto reviews whose worker died or ran too long, and resumes paused ones. A review being posted is left to recovery.
    /// </summary>
    private void SuperviseAutoWorkers()
    {
        if (_autoLauncher == null || !_autoGate.Wait(0))
            return;
        try
        {
            // A worker found dead on this manager's first check died while no manager was running, not on its own.
            var first = !_autoSupervised;
            _autoSupervised = true;
            var now = _clock.GetUtcNow();
            var options = _autoSettings.Current;
            var limit = TimeSpan.FromMinutes(options.WallClockMinutes);
            var changed = false;
            foreach (var job in _store.ListEngagements().Where(j => j.Mode == InboxEngagementMode.Auto && j.Auto != null))
            {
                var auto = job.Auto!;
                var since = auto.ResumedAt ?? job.CreatedAt;
                var expired = now - since >= limit;
                var hasProcess = auto.ProcessId is not null && auto.ProcessStartedAt is not null;
                var alive = hasProcess && _autoLauncher.IsRunning(auto.ProcessId!.Value, auto.ProcessStartedAt!.Value);
                if (!job.IsUnfinished)
                {
                    // A worker that keeps running after its outcome is still bounded by the wall clock.
                    if (alive && expired && now - since < limit * 3)
                        _autoLauncher.Stop(auto.ProcessId!.Value, auto.ProcessStartedAt!.Value);
                    continue;
                }
                if (auto.PostState is InboxAutoPostState.Posting or InboxAutoPostState.Posted)
                    continue;
                if (auto.Interrupted || (first && hasProcess && !alive))
                {
                    if (alive)
                        _autoLauncher.Stop(auto.ProcessId!.Value, auto.ProcessStartedAt!.Value);
                    changed |= ResumeAuto(job, options, now);
                    continue;
                }
                if (!hasProcess)
                {
                    if (now - job.CreatedAt >= AutoLaunchGrace)
                        changed |= FailAuto(job, "The auto review worker never started.", now);
                    continue;
                }
                if (!alive)
                {
                    changed |= FailAuto(job, $"The auto review worker exited without submitting a review. Log: {auto.LogPath}", now);
                }
                else if (expired)
                {
                    _autoLauncher.Stop(auto.ProcessId!.Value, auto.ProcessStartedAt!.Value);
                    changed |= FailAuto(job,
                        $"The auto review worker ran past {limit.TotalMinutes:0} minutes and was stopped. Log: {auto.LogPath}", now);
                }
            }
            if (changed)
                Changed();
        }
        finally
        {
            _autoGate.Release();
        }
    }

    /// <summary>Continues a paused review in its own worker session; it keeps its attempt and its conversation so far.</summary>
    private bool ResumeAuto(InboxEngagement job, InboxAutoReviewOptions options, DateTimeOffset now)
    {
        if (!options.Enabled)
        {
            try
            {
                _store.CompleteAutoReview(job.Id, InboxAutoOutcome.Released, "Auto review was disabled while this review was paused.",
                    LogArtifacts(job, null), now);
                return true;
            }
            catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException)
            {
                DebugLogger.Error("InboxAutoResume", ex);
                return false;
            }
        }
        if (job.Auto!.Resumes >= MaxResumes)
            return FailAuto(job, $"The auto review was interrupted {job.Auto.Resumes + 1} times, so it will start over.", now);
        try
        {
            var started = _autoLauncher!.Resume(job, options);
            _store.UpdateAutoEngagement(job.Id, auto => auto with
            {
                Interrupted = false,
                ProcessId = started.ProcessId,
                ProcessStartedAt = started.StartedAt,
                LogPath = started.LogPath,
                Resumes = auto.Resumes + 1,
                ResumedAt = now
            });
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException)
        {
            DebugLogger.Error("InboxAutoResume", ex);
            return FailAuto(job, $"The paused auto review could not resume: {ex.Message}", now);
        }
    }

    /// <summary>Pauses running reviews when monitoring stops; the next manager resumes them instead of starting over.</summary>
    private void StopAutoWorkers()
    {
        if (_autoLauncher == null)
            return;
        foreach (var job in _store.ListEngagements().Where(j => j.Mode == InboxEngagementMode.Auto && j.IsUnfinished &&
            j.Auto is { PostState: InboxAutoPostState.None }))
        {
            if (job.Auto!.ProcessId is { } processId && job.Auto.ProcessStartedAt is { } started)
                _autoLauncher.Stop(processId, started);
            try
            {
                _store.UpdateAutoEngagement(job.Id, auto => auto with { Interrupted = true });
            }
            catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException)
            {
                DebugLogger.Error("InboxAutoStop", ex);
            }
        }
    }

    private void StopAutoWorker(InboxEngagement job)
    {
        if (job.Auto?.ProcessId is { } processId && job.Auto.ProcessStartedAt is { } started)
            _autoLauncher?.Stop(processId, started);
    }

    private bool FailAuto(InboxEngagement job, string reason, DateTimeOffset now)
    {
        try
        {
            _store.CompleteAutoReview(job.Id, InboxAutoOutcome.Failed, reason, LogArtifacts(job, null), now);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException)
        {
            DebugLogger.Error("InboxAutoSupervise", ex);
            return false;
        }
    }

    /// <summary>A review whose post was interrupted is settled from GitHub, never posted twice.</summary>
    private async Task RecoverAutoPostsAsync(List<string> errors, CancellationToken cancellationToken)
    {
        static bool Interrupted(InboxEngagement j) => j.Mode == InboxEngagementMode.Auto && j.IsUnfinished &&
            j.Auto?.PostState is InboxAutoPostState.Posting or InboxAutoPostState.Posted;
        if (!_store.ListEngagements().Any(Interrupted))
            return;
        await _autoGate.WaitAsync(cancellationToken);
        try
        {
            foreach (var job in _store.ListEngagements().Where(Interrupted))
            {
                var item = _store.GetItem(job.ItemId);
                try
                {
                    // Posted was recorded, so only completing it was interrupted.
                    var posted = job.Auto!.PostState == InboxAutoPostState.Posted
                        ? new InboxAutoReviewData.PostedReview(job.Auto.ReviewId ?? 0, job.Auto.ReviewUrl ?? "", "", "COMMENTED", null, null)
                        : await _autoGitHub!.FindReviewAsync(_store.Account, item.Evidence.Repository, item.Evidence.Number,
                            InboxAutoReviewState.Marker(job.Id), cancellationToken);
                    _store.CompleteAutoReview(job.Id,
                        posted == null ? InboxAutoOutcome.NotPosted : InboxAutoOutcome.Posted,
                        posted == null
                            ? $"The auto review post was interrupted and GitHub has no copy of it. Drafts: {job.Auto!.DraftPath}"
                            : $"{job.Auto.Kind()} posted (confirmed after an interruption; verify it on GitHub): {posted.Url}",
                        LogArtifacts(job, posted == null ? [job.Auto!.DraftPath ?? ""] : [posted.Url]), _clock.GetUtcNow());
                    Changed();
                }
                catch (InboxGitHubException ex)
                {
                    errors.Add($"Auto review post recovery for {item.Evidence.Repository}#{item.Evidence.Number}: {ex.Message}");
                }
            }
        }
        finally
        {
            _autoGate.Release();
        }
    }

    private InboxEngagement AuthorizeAuto(InboxAutoRequest request)
    {
        var job = _store.GetEngagement(request.EngagementId);
        if (job.Mode != InboxEngagementMode.Auto || job.Auto == null)
            throw new InvalidOperationException("This engagement is not an auto review.");
        if (!string.Equals(job.WorkerSessionId, request.WorkerSessionId, StringComparison.OrdinalIgnoreCase) ||
            job.SignalGeneration != request.SignalGeneration)
            throw new InvalidOperationException("The call does not match the reserved worker and captured signal generation.");
        if (!job.IsUnfinished)
            throw new InvalidOperationException($"This auto review already ended ({job.Status}): {job.Summary}");
        if (_store.GetItem(job.ItemId).ActiveEngagementId != job.Id)
            throw new InvalidOperationException("This auto review no longer owns its item.");
        return job;
    }

    private async Task<string> AutoContextAsync(InboxEngagement job, InboxItem item, InboxAutoReviewOptions options,
        CancellationToken cancellationToken)
    {
        var account = _store.Account;
        var pull = await _autoGitHub!.GetPullRequestAsync(account, item.Evidence.Repository, item.Evidence.Number, cancellationToken);
        if (pull.State != "OPEN")
            return Finish(job, InboxAutoOutcome.Released, "The pull request closed before the auto review finished.", "closed");
        var conversation = await _autoGitHub.GetConversationAsync(account, item.Evidence.Repository, item.Evidence.Number,
            cancellationToken);
        await SaveSnapshotAsync(job, conversation, cancellationToken);
        _store.UpdateAutoEngagement(job.Id, auto => auto with
        {
            SnapshotId = conversation.Fingerprint,
            HeadSha = pull.HeadSha,
            BaseSha = pull.BaseSha
        });
        return InboxJson.SerializeForModel(new
        {
            action = "context",
            snapshotId = conversation.Fingerprint,
            headSha = pull.HeadSha,
            baseSha = pull.BaseSha,
            pass = job.Auto!.Initial ? "initial" : "re_review",
            reviewer = account.Login,
            maxComments = options.MaxComments,
            notes = conversation.Notes,
            conversation = conversation.Entries
        });
    }

    private async Task<string> SubmitAutoReviewAsync(InboxEngagement job, InboxItem item, InboxAutoReviewOptions options,
        string? reviewJson, CancellationToken cancellationToken)
    {
        var auto = job.Auto!;
        var account = _store.Account;
        var repository = item.Evidence.Repository;
        var number = item.Evidence.Number;
        InboxAutoSubmission submission;
        try
        {
            submission = InboxJson.Deserialize<InboxAutoSubmission>(string.IsNullOrWhiteSpace(reviewJson) ? "null" : reviewJson);
        }
        catch (JsonException ex)
        {
            return Reject(job, [$"reviewJson does not match the schema in the handoff: {ex.Message}"]);
        }
        var problems = submission.Validate(options.MaxComments);
        if (problems.Count > 0)
            return Reject(job, problems);
        if (submission.SnapshotId != auto.SnapshotId)
            return Reject(job, ["snapshotId is not the latest one; call gh_inbox_auto_context again and re-check your findings against it."]);
        if (!submission.Coverage.Complete)
            return Finish(job, InboxAutoOutcome.Failed,
                "The auto review could not cover the whole scope: " + string.Join("; ", submission.Coverage.Blockers.DefaultIfEmpty("no reason given")),
                "failed");

        var pull = await _autoGitHub!.GetPullRequestAsync(account, repository, number, cancellationToken);
        if (pull.State != "OPEN")
            return Finish(job, InboxAutoOutcome.Released, "The pull request closed before the auto review was posted.", "closed");
        var previous = await LoadSnapshotAsync(job, submission.SnapshotId, cancellationToken);
        if (!string.Equals(submission.HeadSha, pull.HeadSha, StringComparison.OrdinalIgnoreCase))
            return await RecheckAsync(job, item, pull, previous, submission,
                $"New commits arrived: the head moved from {Short(submission.HeadSha)} to {Short(pull.HeadSha)}. " +
                "Review the new commits and re-anchor your comments.", null, cancellationToken);
        var gate = await AutomatedReviewGateAsync(repository, pull, options, cancellationToken);
        if (gate != null)
            return InboxJson.SerializeForModel(new
            {
                action = "wait",
                waitSeconds = 120,
                reason = $"{gate} is still running; its findings must be deduplicated first."
            });
        var files = await _autoGitHub.GetFilesAsync(account, repository, number, cancellationToken);
        var anchors = InboxAutoReviewAnchors.Validate(submission.Comments, files);
        if (anchors.Count > 0)
            return Reject(job, anchors);
        var current = await _autoGitHub.GetConversationAsync(account, repository, number, cancellationToken);
        if (current.Fingerprint != submission.SnapshotId && Delta(previous, current).Count > 0)
            return await RecheckAsync(job, item, pull, previous, submission, "The conversation changed since your snapshot.", current,
                cancellationToken);

        var comments = Deduplicate(submission.Comments, current);
        var findings = submission.GeneralFindings.Select(f => f.Trim()).Distinct(StringComparer.Ordinal).ToList();
        if (comments.Count == 0 && findings.Count == 0)
        {
            // Unresolved threads, from anyone, mean the pull request is not ready for approval yet.
            var open = current.Entries.Where(e => e.Kind == "review_comment" && e.IsResolved == false && e.ThreadId != null)
                .Select(e => e.ThreadId).Distinct(StringComparer.Ordinal).Count();
            return open == 0
                ? Finish(job, InboxAutoOutcome.NoFindings, $"{auto.Kind()}: no new findings; ready for your approval.", "no_findings")
                : Finish(job, InboxAutoOutcome.Waiting,
                    $"{auto.Kind()}: no new findings, but {open} unresolved review thread{(open == 1 ? "" : "s")} " +
                    $"{(open == 1 ? "remains" : "remain")}, so it waits on the author.", "waiting");
        }
        var drafts = await SaveDraftsAsync(job, comments, findings, submission.Summary, cancellationToken);
        var described = Describe(comments.Count, findings.Count);
        // The reads above take time; the post must reflect the options and pull request as they are right before writing.
        var latest = _autoSettings.Current;
        var latestPull = await _autoGitHub.GetPullRequestAsync(account, repository, number, cancellationToken);
        if (!latest.Enabled)
            return Finish(job, InboxAutoOutcome.Released, $"Auto review was disabled before this review was posted. Drafts: {drafts}",
                "cancelled", [drafts]);
        if (latestPull.State != "OPEN")
            return Finish(job, InboxAutoOutcome.Released, "The pull request closed before the auto review was posted.", "closed", [drafts]);
        var rule = latest.Rules.FirstOrDefault(r => string.Equals(r.Name, auto.Rule, StringComparison.OrdinalIgnoreCase));
        // A channel rule's request was for this pull request, whoever wrote it; an author rule needs its bot and title.
        if (latestPull.IsDraft || rule == null || (rule.Channel != null ? !rule.Covers(repository)
            : latestPull.Author.Type != "Bot" || !rule.Matches(repository, latestPull.Author.Login, latestPull.Title)))
            return Finish(job, InboxAutoOutcome.Released,
                $"The pull request stopped qualifying for auto review before posting, so nothing was posted. Drafts: {drafts}",
                "released", [drafts]);
        // As at dispatch, the user's own review after the request answers it, even one submitted while the worker ran.
        var requestedAt = item.Signals.Where(s => s.Kind == InboxSignalKind.ChannelRequest && s.Generation <= job.SignalGeneration &&
            string.Equals(s.Target, rule.Name, StringComparison.OrdinalIgnoreCase)).Select(s => (DateTimeOffset?)s.CreatedAt).Max();
        if (requestedAt != null && current.Entries.Any(e => e.Kind == "review" && InboxRule.SameLogin(e.Author, account.Login) &&
            e.CreatedAt > requestedAt))
            return Finish(job, InboxAutoOutcome.Released,
                $"{auto.Kind()} drafted {described}, but you reviewed it yourself after the request, so nothing was posted. " +
                $"Drafts: {drafts}", "released", [drafts]);
        if (!string.Equals(latestPull.HeadSha, pull.HeadSha, StringComparison.OrdinalIgnoreCase))
            return await RecheckAsync(job, item, latestPull, current, submission,
                $"New commits arrived: the head moved from {Short(pull.HeadSha)} to {Short(latestPull.HeadSha)}. " +
                "Review the new commits and re-anchor your comments.", null, cancellationToken);
        // Changes the rule wants the user to confirm can arrive after dispatch chose an unattended review.
        if (rule.EngagingPaths(files.SelectMany(f => f.PreviousPath is { } moved ? [f.Path, moved] : new[] { f.Path })).Count > 0)
            return Finish(job, InboxAutoOutcome.Drafted,
                $"{auto.Kind()} drafted {described}, but the pull request now changes files rule '{rule.Name}' marks for a review " +
                $"you confirm, so nothing was posted. Drafts: {drafts}", "drafted", [drafts]);
        if (!latest.Post || !auto.Post)
            return Finish(job, InboxAutoOutcome.Drafted,
                $"{auto.Kind()} drafted {described}; posting is off, so nothing was posted. Drafts: {drafts}", "drafted", [drafts]);

        var marker = InboxAutoReviewState.Marker(job.Id);
        var review = new InboxAutoReviewData.ReviewPost(pull.HeadSha, ReviewBody(marker, findings),
            comments.Select(c => new InboxAutoReviewData.ReviewComment(c.Path, c.Line, c.StartLine, WithFooter(c.Body))).ToList());
        _store.UpdateAutoEngagement(job.Id, state => state with { PostState = InboxAutoPostState.Posting, DraftPath = drafts });
        InboxAutoReviewData.PostedReview? posted;
        try
        {
            posted = await _autoGitHub.PostReviewAsync(account, repository, number, review, cancellationToken);
        }
        catch (Exception ex) when (ex is InboxGitHubException or IOException)
        {
            DebugLogger.Error("InboxAutoPost", ex);
            posted = await FindPostedAsync(repository, number, marker, cancellationToken);
            if (posted == null)
                return Finish(job, InboxAutoOutcome.NotPosted, $"GitHub did not accept the auto review: {ex.Message} Drafts: {drafts}",
                    "failed", [drafts]);
        }
        return await CompletePostAsync(job, repository, number, posted, review, findings.Count, drafts, cancellationToken);
    }

    private async Task<string> RecheckAsync(InboxEngagement job, InboxItem item, InboxAutoReviewData.PullRequest pull,
        InboxAutoReviewData.Conversation? previous, InboxAutoSubmission submission, string reason,
        InboxAutoReviewData.Conversation? current, CancellationToken cancellationToken)
    {
        if (job.Auto!.Rechecks >= MaxRechecks)
        {
            var drafts = await SaveDraftsAsync(job, submission.Comments, submission.GeneralFindings, submission.Summary, cancellationToken);
            return Finish(job, InboxAutoOutcome.NotPosted,
                $"{job.Auto!.Kind()} drafted {Describe(submission.Comments.Count, submission.GeneralFindings.Count)}, but the pull " +
                $"request kept changing, so nothing was posted. Drafts: {drafts}", "failed", [drafts]);
        }
        current ??= await _autoGitHub!.GetConversationAsync(_store.Account, item.Evidence.Repository, item.Evidence.Number,
            cancellationToken);
        await SaveSnapshotAsync(job, current, cancellationToken);
        _store.UpdateAutoEngagement(job.Id, auto => auto with
        {
            Rechecks = auto.Rechecks + 1,
            SnapshotId = current.Fingerprint,
            HeadSha = pull.HeadSha,
            BaseSha = pull.BaseSha
        });
        return InboxJson.SerializeForModel(new
        {
            action = "recheck",
            reason,
            snapshotId = current.Fingerprint,
            headSha = pull.HeadSha,
            delta = Delta(previous, current)
        });
    }

    private async Task<string> CompletePostAsync(InboxEngagement job, string repository, int number,
        InboxAutoReviewData.PostedReview posted, InboxAutoReviewData.ReviewPost review, int findings, string drafts,
        CancellationToken cancellationToken)
    {
        List<string> problems = [];
        try
        {
            if (!Same(posted.Body, review.Body))
                problems.Add("the review body differs from what was sent");
            var comments = await _autoGitHub!.GetReviewCommentsAsync(_store.Account, repository, number, posted.Id, cancellationToken);
            foreach (var sent in review.Comments.Where(sent =>
                !comments.Any(c => c.Path == sent.Path && c.Line == sent.Line && Same(c.Body, sent.Body))))
                problems.Add($"{sent.Path}:{sent.Line} is missing or changed");
        }
        catch (Exception ex) when (ex is InboxGitHubException or IOException)
        {
            problems.Add($"verification failed: {ex.Message}");
        }
        _store.UpdateAutoEngagement(job.Id, auto => auto with
        {
            PostState = InboxAutoPostState.Posted,
            ReviewId = posted.Id,
            ReviewUrl = posted.Url,
            CommentCount = review.Comments.Count,
            GeneralCount = findings
        });
        var summary = $"{job.Auto!.Kind()} posted {Describe(review.Comments.Count, findings)}: {posted.Url}" +
            (problems.Count == 0 ? "" : $" Check it on GitHub: {string.Join("; ", problems.Take(5))}.");
        return Finish(job, InboxAutoOutcome.Posted, summary, "posted", [posted.Url, drafts]);
    }

    private async Task<InboxAutoReviewData.PostedReview?> FindPostedAsync(string repository, int number, string marker,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _autoGitHub!.FindReviewAsync(_store.Account, repository, number, marker, cancellationToken);
        }
        catch (InboxGitHubException ex)
        {
            DebugLogger.Error("InboxAutoFind", ex);
            return null;
        }
    }

    private string Finish(InboxEngagement job, InboxAutoOutcome outcome, string summary, string action,
        IReadOnlyList<string>? artifacts = null)
    {
        var ended = _store.CompleteAutoReview(job.Id, outcome, summary, LogArtifacts(job, artifacts), _clock.GetUtcNow());
        return InboxJson.SerializeForModel(new { action, summary, status = ended.Status });
    }

    private string Reject(InboxEngagement job, List<string> problems)
    {
        var updated = _store.UpdateAutoEngagement(job.Id, auto => auto with { Rejections = auto.Rejections + 1 });
        if (updated.Auto!.Rejections > MaxRejections)
            return Finish(job, InboxAutoOutcome.Failed,
                "The auto review submission was rejected repeatedly: " + string.Join("; ", problems.Take(5)), "failed");
        return InboxJson.SerializeForModel(new
        {
            action = "rejected",
            errors = problems,
            remainingSubmissions = MaxRejections - updated.Auto.Rejections + 1
        });
    }

    private static List<string> LogArtifacts(InboxEngagement job, IReadOnlyList<string>? artifacts) =>
        (artifacts ?? []).Append(job.Auto?.LogPath ?? "").Where(a => !string.IsNullOrWhiteSpace(a))
            .Distinct(StringComparer.Ordinal).ToList();

    private static List<InboxAutoReviewData.Entry> Delta(InboxAutoReviewData.Conversation? previous,
        InboxAutoReviewData.Conversation current)
    {
        var known = previous?.Entries.GroupBy(e => e.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().UpdatedAt, StringComparer.Ordinal) ?? [];
        return current.Entries.Where(e => !known.TryGetValue(e.Id, out var updated) || updated != e.UpdatedAt).ToList();
    }

    // The worker dedupes by meaning; this only drops exact repeats it could not have intended.
    private List<InboxAutoSubmission.Comment> Deduplicate(IEnumerable<InboxAutoSubmission.Comment> comments,
        InboxAutoReviewData.Conversation conversation)
    {
        var existing = conversation.Entries.Where(e => e.Kind == "review_comment" && e.Path != null)
            .Select(e => (e.Path!, Normalize(e.Body))).ToHashSet();
        HashSet<(string, int, string)> seen = [];
        return comments.Where(c => !existing.Contains((c.Path, Normalize(c.Body))) && seen.Add((c.Path, c.Line, Normalize(c.Body))))
            .ToList();
    }

    private string Normalize(string body)
    {
        var text = body.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        if (text.EndsWith(FooterText, StringComparison.Ordinal))
            text = text[..^FooterText.Length].TrimEnd().TrimEnd('-').TrimEnd();
        return string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();
    }

    private static bool Same(string actual, string expected) =>
        string.Equals(actual.Replace("\r\n", "\n", StringComparison.Ordinal).Trim(),
            expected.Replace("\r\n", "\n", StringComparison.Ordinal).Trim(), StringComparison.Ordinal);

    private string ReviewBody(string marker, IEnumerable<string> findings)
    {
        var text = new StringBuilder(marker);
        foreach (var finding in findings)
            text.Append("\n\n").Append(finding);
        return text.Append(Footer).ToString();
    }

    private string WithFooter(string body)
    {
        var text = body.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd();
        return text.EndsWith(FooterText, StringComparison.Ordinal) ? text : text + Footer;
    }

    private static string Describe(int comments, int findings) =>
        $"{comments} inline comment{(comments == 1 ? "" : "s")}" +
        (findings == 0 ? "" : $" and {findings} general finding{(findings == 1 ? "" : "s")}");

    private static string Short(string sha) => sha.Length > 8 ? sha[..8] : sha;

    private static string? HumanReviewer(InboxAutoReviewData.PullRequest pull) =>
        pull.Reviewers.FirstOrDefault(reviewer => reviewer.Type == "User")?.Login;

    private static string PullRequestKey(string repository, int number) =>
        $"{repository.ToLowerInvariant()}#{number.ToString(System.Globalization.CultureInfo.InvariantCulture)}";

    private static string AutoDirectory(InboxEngagement job) => Path.GetDirectoryName(job.HandoffPath)!;

    private static async Task SaveSnapshotAsync(InboxEngagement job, InboxAutoReviewData.Conversation conversation,
        CancellationToken cancellationToken)
    {
        var directory = Path.Combine(AutoDirectory(job), "context");
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, conversation.Fingerprint + ".json"), InboxJson.Serialize(conversation),
            new UTF8Encoding(false), cancellationToken);
    }

    private static async Task<InboxAutoReviewData.Conversation?> LoadSnapshotAsync(InboxEngagement job, string snapshotId,
        CancellationToken cancellationToken)
    {
        if (snapshotId.Any(c => !char.IsAsciiLetterOrDigit(c)))
            return null;
        var path = Path.Combine(AutoDirectory(job), "context", snapshotId + ".json");
        return File.Exists(path)
            ? InboxJson.Deserialize<InboxAutoReviewData.Conversation>(await File.ReadAllTextAsync(path, cancellationToken))
            : null;
    }

    private async Task<string> SaveDraftsAsync(InboxEngagement job, IEnumerable<InboxAutoSubmission.Comment> comments,
        IEnumerable<string> findings, string summary, CancellationToken cancellationToken)
    {
        var path = Path.Combine(AutoDirectory(job),
            $"drafts-{_clock.GetUtcNow().ToString("yyyyMMddTHHmmss", System.Globalization.CultureInfo.InvariantCulture)}.json");
        await File.WriteAllTextAsync(path, InboxJson.SerializeForModel(new { comments, generalFindings = findings, summary }) + "\n",
            new UTF8Encoding(false), cancellationToken);
        return path;
    }
}
