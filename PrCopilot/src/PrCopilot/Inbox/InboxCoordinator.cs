// Licensed under the MIT License.

using System.Threading.Channels;
using PrCopilot.Services;

namespace PrCopilot.Inbox;

internal sealed partial class InboxCoordinator : IAsyncDisposable
{
    private readonly IInboxStore _store;
    private readonly IInboxGitHubClient _github;
    private readonly IInboxWorkerLauncher _launcher;
    private readonly IInboxAutoReviewGitHub? _autoGitHub;
    private readonly IInboxAutoWorkerLauncher? _autoLauncher;
    private readonly InboxAutoReviewSettings _autoSettings;
    private readonly InboxOptions _options;
    private readonly TimeProvider _clock;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly SemaphoreSlim _launchGate = new(1, 1);
    private readonly Channel<bool> _changes = Channel.CreateBounded<bool>(1);
    private readonly Channel<bool> _refresh = Channel.CreateBounded<bool>(1);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _refreshFailures =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, WorkBaseline> _baselines = new(StringComparer.Ordinal);
    private readonly Queue<string> _baselineOrder = new();
    private readonly HashSet<string> _selfDecided = new(StringComparer.Ordinal);
    private TaskCompletionSource _changeSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile string? _deliveredRevision;
    private DateTimeOffset _evidenceRebuiltSince = DateTimeOffset.MinValue;
    private DateTimeOffset _startedAt;
    private Task? _pollTask;
    private volatile bool _running;
    private string? _lastEligibility;

    /// <summary>How long polling must keep failing before a background waiter wakes the manager about it.</summary>
    internal static readonly TimeSpan SustainedPollFailure = TimeSpan.FromMinutes(30);

    private sealed record WorkBaseline(HashSet<string> Ready, Dictionary<string, string> Jobs, string? PollError,
        DateTimeOffset? PollFailingSince);

    private sealed record WorkState(string Revision, List<InboxItem> Ready, List<InboxItem> Candidates,
        List<InboxItem> NewAttention, List<InboxEngagement> Updates, Dictionary<string, string> JobStates,
        InboxPollState Poll, bool NewError, DateTimeOffset? PollFailingSince, bool NewPollFailure, InboxWorkCounts Counts,
        List<InboxChannelCheck> ChannelChecks, List<InboxTeamsWrite> TeamsWrites);

    public InboxCoordinator(IInboxStore store, IInboxGitHubClient github, IInboxWorkerLauncher launcher,
        string managerSessionFolder, InboxOptions? options = null, TimeProvider? clock = null,
        IInboxAutoReviewGitHub? autoGitHub = null, IInboxAutoWorkerLauncher? autoLauncher = null,
        InboxAutoReviewSettings? autoSettings = null)
    {
        _store = store;
        _github = github;
        _launcher = launcher;
        ManagerSessionFolder = Path.GetFullPath(managerSessionFolder);
        _options = options ?? new InboxOptions();
        _options.Validate();
        _clock = clock ?? TimeProvider.System;
        _autoGitHub = autoGitHub;
        _autoLauncher = autoLauncher;
        _autoSettings = autoSettings ?? new InboxAutoReviewSettings(_options.EffectiveAutoReview(), rules: _options.Rules);
    }

    public string ManagerSessionFolder { get; }
    public string ProfileDirectory => _store.ProfileDirectory;
    public bool IsRunning => _running;

    public void Start()
    {
        if (_pollTask != null)
            throw new InvalidOperationException("The inbox coordinator is already started.");
        PrepareQueue();
        _startedAt = _clock.GetUtcNow();
        _running = true;
        _pollTask = PollLoopAsync();
        Changed();
    }

    /// <summary>
    /// Startup maintenance: moves quiet merged/closed items to history and notes which items were built by an
    /// older evidence builder, so they are rebuilt before the manager spends a model call triaging them.
    /// </summary>
    public void PrepareQueue()
    {
        var now = _clock.GetUtcNow();
        if (_options.ClosedMentionWindow is { } window)
            _store.CloseQuietClosedItems(now, window);
        _evidenceRebuiltSince = _store.MarkEvidenceBuilder(InboxGitHubEvidenceBuilder.Version, now);
    }

    public InboxSnapshot Snapshot(InboxQuery? query = null)
    {
        query ??= new InboxQuery();
        query.Validate();
        var now = _clock.GetUtcNow();
        var items = InboxPriority.Order(_store.ListItems().Where(i => query.Includes(i, now)), now);
        var rows = items.Skip(query.Offset).Take(query.Limit).Select(InboxQueueRow.FromItem).ToList();
        var jobIds = rows.Where(r => r.ActiveEngagementId != null).Select(r => r.ActiveEngagementId!).ToHashSet();
        return new InboxSnapshot
        {
            Account = _store.Account,
            ProfileDirectory = ProfileDirectory,
            ManagerSessionFolder = ManagerSessionFolder,
            IsRunning = IsRunning,
            Poll = _store.ReadPollState(),
            Items = rows,
            Engagements = _store.ListEngagements().Where(j => jobIds.Contains(j.Id)).ToList(),
            TotalCount = items.Count,
            Offset = query.Offset,
            GeneratedAt = now
        };
    }

    public InboxItem GetItem(string itemId) => _store.GetItem(itemId);
    public InboxEngagement GetEngagement(string engagementId) => _store.GetEngagement(engagementId);
    public IReadOnlyList<InboxActionRecord> History(string? itemId) => _store.ListHistory(itemId);

    public InboxItem Triage(string itemId, long expectedVersion, InboxTriageDecision decision)
    {
        var item = _store.RecordTriage(itemId, expectedVersion, decision, _clock.GetUtcNow());
        NoteSelfDecided(item);
        Changed();
        return item;
    }

    /// <summary>Records a JSON array of {itemId, expectedVersion, decision}; each entry succeeds or fails on its own.</summary>
    public List<InboxTriageResult> TriageBatch(string decisionsJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(decisionsJson);
        using var document = System.Text.Json.JsonDocument.Parse(decisionsJson);
        if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Array)
            throw new ArgumentException("decisionsJson must be a JSON array of {itemId, expectedVersion, decision} objects.");
        List<InboxTriageResult> results = [];
        foreach (var element in document.RootElement.EnumerateArray())
        {
            string? itemId = element.ValueKind == System.Text.Json.JsonValueKind.Object &&
                element.TryGetProperty("itemId", out var id) && id.ValueKind == System.Text.Json.JsonValueKind.String
                ? id.GetString() : null;
            try
            {
                var submission = InboxJson.Deserialize<InboxTriageSubmission>(element.GetRawText());
                var item = _store.RecordTriage(submission.ItemId, submission.ExpectedVersion, submission.Decision, _clock.GetUtcNow());
                NoteSelfDecided(item);
                results.Add(new(item.Id, true, item.Version, item.State, null));
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or ArgumentException or
                InvalidOperationException or KeyNotFoundException)
            {
                results.Add(new(itemId, false, null, null, ex.Message));
            }
        }
        if (results.Any(r => r.Success))
            Changed();
        return results;
    }

    // The manager already knows what it just marked ready, so those items are not reported back as new attention.
    private void NoteSelfDecided(InboxItem item)
    {
        if (item.State != InboxItemState.ShouldAddress)
            return;
        lock (_selfDecided)
            _selfDecided.Add(item.Id);
    }

    public InboxItem Command(InboxQueueCommand command)
    {
        var item = _store.ApplyCommand(command, _clock.GetUtcNow());
        Changed();
        if (command.Operation == InboxQueueOperation.Retry)
            Refresh();
        return item;
    }

    public async Task<InboxEngagement> EngageAsync(string itemId, long expectedVersion, bool userApproved,
        string? instructions, CancellationToken cancellationToken, string? origin = null)
    {
        if (!userApproved)
            throw new InvalidOperationException("Explicit approval is required to open an engagement tab.");
        await _launchGate.WaitAsync(cancellationToken);
        try
        {
            var item = _store.GetItem(itemId);
            var reservation = InboxHandoffFiles.CreateReservation(ProfileDirectory, ManagerSessionFolder,
                item, _clock.GetUtcNow(), instructions) with
            {
                Origin = origin
            };
            var engagement = _store.ReserveEngagement(reservation, expectedVersion, userApproved, _clock.GetUtcNow());
            if (engagement.Id != reservation.Id)
                return engagement;

            Changed();
            try
            {
                var written = await InboxHandoffFiles.WriteAsync(engagement, item, _store.Account,
                    _store.ListEngagements().Where(j => j.ItemId == itemId && j.Id != engagement.Id).ToList(),
                    cancellationToken);
                _store.SaveHandoff(engagement.Id, written.HandoffHash
                    ?? throw new InvalidOperationException("The handoff writer did not return a content hash."));
                await _launcher.LaunchAsync(written, cancellationToken);
            }
            catch (Exception ex)
            {
                _store.RecordLaunchFailure(engagement.Id, ex.Message, _clock.GetUtcNow());
                Changed();
                throw;
            }
            return _store.GetEngagement(engagement.Id);
        }
        finally
        {
            _launchGate.Release();
        }
    }

    public async Task<InboxEngagement> ResumeWorkerAsync(string engagementId, bool userApproved,
        CancellationToken cancellationToken)
    {
        if (!userApproved)
            throw new InvalidOperationException("Explicit approval is required to reopen a worker tab.");
        var engagement = _store.GetEngagement(engagementId);
        if (!engagement.IsUnfinished)
            throw new InvalidOperationException("This engagement ended. Reopen the item and approve a new engagement instead.");
        if (engagement.HandoffHash == null)
            throw new InvalidOperationException("The handoff was not completed. Cancel this engagement before starting another.");
        await _launcher.LaunchAsync(engagement, cancellationToken);
        return engagement;
    }

    public InboxEngagement Report(InboxWorkerReport report)
    {
        var engagement = _store.ApplyReport(report, _clock.GetUtcNow());
        Changed();
        return engagement;
    }

    public InboxEngagement CancelEngagement(string engagementId, bool userApproved, string? reason)
    {
        if (!userApproved)
            throw new InvalidOperationException("Explicit approval is required to cancel an engagement.");
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        var job = _store.GetEngagement(engagementId);
        var cancelled = Report(new InboxWorkerReport
        {
            EngagementId = job.Id,
            WorkerSessionId = job.WorkerSessionId,
            SignalGeneration = job.SignalGeneration,
            Sequence = job.LastSequence + 1,
            Status = InboxWorkerStatus.Cancelled,
            Summary = $"Cancelled by the user: {reason}"
        });
        // An unattended worker has no tab for the user to close.
        if (job.Mode == InboxEngagementMode.Auto)
            StopAutoWorker(job);
        return cancelled;
    }

    public void Refresh() => _refresh.Writer.TryWrite(true);

    /// <summary>
    /// Waits until the manager has something to act on: a triage batch, items newly ready for the user,
    /// engagement changes, or a new poll error. Changes to watched or historical items do not wake it.
    /// After <paramref name="idleAfter"/> with nothing to act on, returns an idle result for the same revision.
    /// </summary>
    public async Task<InboxWork> WaitForWorkAsync(string? afterRevision, CancellationToken cancellationToken,
        bool waitForChange = true, TimeSpan? idleAfter = null)
    {
        using var idle = idleAfter is { } after ? new CancellationTokenSource(after, _clock) : null;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stop.Token,
            idle?.Token ?? CancellationToken.None);
        var baseline = IncludeSelfDecided(Baseline(afterRevision), consume: true);
        while (true)
        {
            var state = Evaluate(baseline);
            var actionable = baseline == null || state.Candidates.Count > 0 || state.NewAttention.Count > 0 ||
                state.Updates.Count > 0 || state.NewError || state.ChannelChecks.Count > 0 || state.TeamsWrites.Count > 0;
            if (!IsRunning || !waitForChange || (state.Revision != afterRevision && actionable))
            {
                Remember(state.Revision, new WorkBaseline(state.Ready.Select(i => i.Id).ToHashSet(StringComparer.Ordinal),
                    state.JobStates, state.Poll.Error, state.PollFailingSince));
                _deliveredRevision = state.Revision;
                HandOutChannelChecks(state.ChannelChecks);
                return new InboxWork
                {
                    Revision = state.Revision,
                    IsRunning = IsRunning,
                    Counts = state.Counts,
                    LastPollAt = state.Poll.LastSuccessAt,
                    PollError = state.Poll.Error,
                    PollFailingSince = state.PollFailingSince,
                    NewPollFailure = state.NewPollFailure,
                    IsCatchingUp = state.Poll.IsCatchingUp,
                    Triage = BudgetedPackets(state.Candidates),
                    NewAttention = state.NewAttention.Take(10).Select(i => new InboxAttention(i.Id, i.Evidence.Repository,
                        i.Evidence.Number, i.Evidence.Title, i.Evidence.Url, Clip(i.Decision?.Summary, 240), i.Decision?.Urgent == true,
                        InboxPriority.Tier(i), InboxPriority.WaitingSince(i))).ToList(),
                    Engagements = state.Updates.Select(EngagementUpdate).ToList(),
                    ChannelChecks = state.ChannelChecks,
                    TeamsWrites = IssueTeamsWrites(state.TeamsWrites)
                };
            }
            try
            {
                await _changes.Reader.ReadAsync(linked.Token);
            }
            catch (OperationCanceledException) when (idle?.IsCancellationRequested == true &&
                !cancellationToken.IsCancellationRequested && !_stop.IsCancellationRequested)
            {
                return new InboxWork
                {
                    Revision = afterRevision ?? state.Revision,
                    IsRunning = IsRunning,
                    Idle = true,
                    Counts = state.Counts,
                    LastPollAt = state.Poll.LastSuccessAt,
                    PollError = state.Poll.Error,
                    IsCatchingUp = state.Poll.IsCatchingUp
                };
            }
        }
    }

    /// <summary>
    /// Waits, without changing what the manager has been shown, for work it has not received: triage candidates,
    /// items newly ready that it did not decide itself, engagement changes, polling that has failed for
    /// <see cref="SustainedPollFailure"/>, or monitoring stopping. Idle time and transient poll errors never end the
    /// wait, so a background waiter can stand in for the manager's model between real events.
    /// </summary>
    public async Task<InboxWaitResult> WaitForUndeliveredWorkAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            var changed = Volatile.Read(ref _changeSignal).Task;
            var delivered = _deliveredRevision;
            var baseline = IncludeSelfDecided(Baseline(delivered), consume: false);
            var state = Evaluate(baseline);
            var undelivered = state.Revision != delivered && (state.NewAttention.Count > 0 || state.Updates.Count > 0 ||
                state.NewPollFailure || state.ChannelChecks.Count > 0 || state.TeamsWrites.Count > 0);
            if (!IsRunning || baseline == null || state.Candidates.Count > 0 || undelivered)
                return new InboxWaitResult
                {
                    IsRunning = IsRunning,
                    Triage = state.Counts.Triage - state.Counts.AwaitingRefresh,
                    NewAttention = state.NewAttention.Count,
                    Engagements = state.Updates.Count,
                    PollFailing = state.NewPollFailure,
                    ChannelChecks = state.ChannelChecks.Count,
                    TeamsWrites = state.TeamsWrites.Count
                };
            await changed.WaitAsync(cancellationToken);
        }
    }

    private WorkState Evaluate(WorkBaseline? baseline)
    {
        var now = _clock.GetUtcNow();
        var items = _store.ListItems();
        var jobs = _store.ListEngagements();
        var poll = _store.ReadPollState();
        var ready = InboxPriority.Order(items.Where(i => i.State == InboxItemState.ShouldAddress && !i.IsSnoozed(now)), now);
        var auto = AutoOptions;
        var rules = _autoSettings.Rules;
        var ruleBots = _autoSettings.Current;
        // Items auto review or an ignore rule is about to take are not offered for triage, so the manager never decides them twice.
        var needsTriage = items.Where(i => i.State == InboxItemState.NeedsTriage && !i.IsSnoozed(now) &&
            InboxAutoReviewRouting.Route(i, auto, now) == null && InboxIgnoreRouting.Match(i, rules, ruleBots, now) == null).ToList();
        var clarify = items.Where(i => i.State == InboxItemState.AutoClarify && !i.IsSnoozed(now)).ToList();
        var candidates = needsTriage.Where(IsTriageEligible).Concat(clarify)
            .OrderBy(InboxPriority.Tier)
            .ThenByDescending(NewestPendingSignal)
            .ThenBy(i => i.Id, StringComparer.Ordinal)
            .Take(_options.TriageConcurrency).ToList();
        // Launching and Active are one "running" state for auto reviews, so the manager hears once when one starts and once when it ends.
        var jobStates = jobs.ToDictionary(j => j.Id, j => j.Mode == InboxEngagementMode.Auto && j.IsUnfinished
            ? "running" : $"{j.Status}|{j.LastSequence}|{j.LaunchError}", StringComparer.OrdinalIgnoreCase);
        var failingSince = PollFailingSince(poll, now);
        var channelChecks = DueChannelChecks(now);
        // Teams calls wait until the manager has no triage or channel read in hand, so it is told to make them only when free.
        var teamsWrites = candidates.Count == 0 && channelChecks.Count == 0 ? DueTeamsWrites(items, jobs, now) : [];
        var revision = InboxJson.Hash(InboxJson.Serialize(new
        {
            IsRunning,
            Ready = ready.Select(i => i.Id),
            Triage = candidates.Select(i => new { i.Id, i.Version }),
            Jobs = jobStates.OrderBy(j => j.Key, StringComparer.Ordinal).Select(j => $"{j.Key}|{j.Value}"),
            poll.Error,
            FailingSince = failingSince,
            Channels = channelChecks,
            Teams = teamsWrites.Select(w => w.Id)
        }));
        return new WorkState(revision, ready, candidates,
            NewAttention: ready.Where(i => baseline == null || !baseline.Ready.Contains(i.Id)).ToList(),
            Updates: jobs.Where(j => baseline == null ? j.IsUnfinished
                : !baseline.Jobs.TryGetValue(j.Id, out var known) || known != jobStates[j.Id]).ToList(),
            JobStates: jobStates,
            Poll: poll,
            NewError: poll.Error != null && (baseline == null || baseline.PollError != poll.Error),
            PollFailingSince: failingSince,
            NewPollFailure: failingSince != null && baseline?.PollFailingSince != failingSince,
            Counts: new InboxWorkCounts(
                ready.Count,
                needsTriage.Count + clarify.Count,
                needsTriage.Count(i => !IsTriageEligible(i)),
                items.Count(i => i.State is InboxItemState.Watching or InboxItemState.WaitingExternal),
                items.Count(i => i.ActiveEngagementId != null),
                items.Count(i => i.State is InboxItemState.Done or InboxItemState.Dismissed),
                items.Count(i => i.State is InboxItemState.AutoPending or InboxItemState.AutoClarify)),
            ChannelChecks: channelChecks,
            TeamsWrites: teamsWrites);
    }

    private WorkBaseline? IncludeSelfDecided(WorkBaseline? baseline, bool consume)
    {
        lock (_selfDecided)
        {
            if (baseline != null && _selfDecided.Count > 0)
                baseline = baseline with { Ready = baseline.Ready.Union(_selfDecided, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal) };
            if (consume)
                _selfDecided.Clear();
        }
        return baseline;
    }

    // An outage is identified by when polling was last healthy: the later of the last success and this manager's start,
    // so an error left over from before a restart is not mistaken for a long outage and a later outage is reported anew.
    private DateTimeOffset? PollFailingSince(InboxPollState poll, DateTimeOffset now)
    {
        if (poll.Error == null || _startedAt == default)
            return null;
        var healthySince = poll.LastSuccessAt > _startedAt ? poll.LastSuccessAt.Value : _startedAt;
        return now - healthySince >= SustainedPollFailure ? healthySince : null;
    }

    // Tool results above roughly 20 KB are not shown inline and cost the manager an extra call to read.
    private const int TriageBudgetChars = 12 * 1024;

    private List<InboxTriagePacket> BudgetedPackets(IEnumerable<InboxItem> candidates)
    {
        List<InboxTriagePacket> packets = [];
        var size = 0;
        foreach (var item in candidates)
        {
            var packet = TriagePacket(item);
            var length = InboxJson.SerializeForModel(packet).Length;
            if (packets.Count > 0 && size + length > TriageBudgetChars)
                break;
            packets.Add(packet);
            size += length;
        }
        return packets;
    }

    private static string? Clip(string? text, int length) =>
        text == null || text.Length <= length ? text : text[..length] + "…";

    private InboxEngagementUpdate EngagementUpdate(InboxEngagement job)
    {
        var evidence = _store.GetItem(job.ItemId).Evidence;
        return new InboxEngagementUpdate(job.Id, job.ItemId, job.Status, job.Summary, job.LaunchError,
            $"{evidence.Repository}#{evidence.Number}", evidence.Url, Clip(evidence.Title, 120), job.Mode == InboxEngagementMode.Auto,
            job.Origin);
    }

    private bool IsTriageEligible(InboxItem item) =>
        item.LastSeenAt >= _evidenceRebuiltSince || _refreshFailures.ContainsKey(item.Id);

    private static DateTimeOffset NewestPendingSignal(InboxItem item) =>
        item.PendingSignals.Select(s => s.CreatedAt).DefaultIfEmpty(item.FirstSeenAt).Max();

    private WorkBaseline? Baseline(string? revision)
    {
        if (revision == null)
            return null;
        lock (_baselines)
            return _baselines.GetValueOrDefault(revision);
    }

    private void Remember(string revision, WorkBaseline baseline)
    {
        lock (_baselines)
        {
            if (!_baselines.TryAdd(revision, baseline))
                return;
            _baselineOrder.Enqueue(revision);
            while (_baselineOrder.Count > 16)
                _baselines.Remove(_baselineOrder.Dequeue());
        }
    }

    public async Task PollOnceAsync(CancellationToken cancellationToken)
    {
        await _syncGate.WaitAsync(cancellationToken);
        try
        {
            var localErrors = ReconcileReports();
            CheckLaunches();
            SuperviseAutoWorkers();
            var state = _store.ReadPollState();
            var now = _clock.GetUtcNow();
            if (state.NextAttemptAt > now)
            {
                if (localErrors.Count > 0)
                    _store.WritePollState(state with { Error = ErrorSummary(localErrors.Prepend(state.Error)) });
                return;
            }
            _store.WritePollState(state with { LastAttemptAt = now });
            try
            {
                var probe = await _github.GetNotificationsAsync(_store.Account, null, null, state.LastModified, cancellationToken);
                if (!probe.NotModified)
                    state = await ImportAsync(state, probe, cancellationToken);
                else
                    state = state with { PollIntervalSeconds = Math.Max(1, probe.PollIntervalSeconds) };

                var errors = await EnrichPendingAsync(cancellationToken);
                errors.AddRange(await RefreshTrackedAsync(cancellationToken));
                // Before auto review, so an ignore rule wins for a pull request that both kinds of rule match.
                errors.AddRange(await RunIgnoreRulesAsync(cancellationToken));
                errors.AddRange(await RunAutoReviewAsync(cancellationToken));
                // Channel checks and Teams retries come due with time, not an event, so tell any waiter to look again.
                var dueAt = _clock.GetUtcNow();
                if (DueChannelChecks(dueAt).Count > 0 || DueTeamsWrites(_store.ListItems(), _store.ListEngagements(), dueAt).Count > 0)
                    Changed();
                if (_channelError != null)
                    errors.Add(_channelError);
                if (_teamsError != null)
                    errors.Add(_teamsError);
                var deferredCount = _store.PendingNotifications(DateTimeOffset.MaxValue, int.MaxValue).Count;
                if (deferredCount > 0 && errors.Count == 0)
                    errors.Add(state.Error ?? $"{deferredCount} notifications are waiting to retry enrichment; none were discarded.");
                errors.AddRange(localErrors);
                _store.WritePollState(state with
                {
                    LastAttemptAt = now,
                    LastSuccessAt = _clock.GetUtcNow(),
                    NextAttemptAt = now.AddSeconds(Math.Max(_options.PollIntervalSeconds, state.PollIntervalSeconds)),
                    Error = ErrorSummary(errors),
                    IsCatchingUp = false
                });
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                DebugLogger.Error("InboxPoll", ex);
                _store.WritePollState(_store.ReadPollState() with
                {
                    Error = ErrorSummary(localErrors.Append(ex.Message)),
                    NextAttemptAt = RetryAt(ex),
                    LastAttemptAt = now
                });
            }
        }
        finally
        {
            try
            {
                CheckEligibility();
                Changed();
            }
            finally
            {
                _syncGate.Release();
            }
        }
    }

    private async Task<InboxPollState> ImportAsync(InboxPollState state, InboxNotificationPage probe,
        CancellationToken cancellationToken)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var watermark = state.Watermark;
        var earliest = state.EarliestImportedAt;
        void ImportPage(InboxNotificationPage page)
        {
            foreach (var notification in page.Items)
            {
                if (notification.SubjectType is "PullRequest" or "Issue")
                    _store.EnqueueNotification(notification);
                seen.Add(notification.ThreadId);
                if (watermark == null || notification.UpdatedAt > watermark)
                    watermark = notification.UpdatedAt;
                if (earliest == null || notification.UpdatedAt < earliest)
                    earliest = notification.UpdatedAt;
            }
        }

        ImportPage(probe);
        var since = state.Watermark?.AddMinutes(-2);
        var page = state.Watermark == null ? probe :
            await _github.GetNotificationsAsync(_store.Account, since, null, null, cancellationToken);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ImportPage(page);
            _store.WritePollState(state with { ImportedCount = seen.Count, IsCatchingUp = state.Watermark == null });
            if (page.NextPageUrl == null)
                break;
            if (!visited.Add(page.NextPageUrl))
                throw new InvalidOperationException("GitHub returned a repeating notification pagination link.");
            page = await _github.GetNotificationsAsync(_store.Account, since, page.NextPageUrl, null, cancellationToken);
        }
        var committed = state with
        {
            Watermark = watermark,
            EarliestImportedAt = earliest,
            ImportedCount = seen.Count,
            LastModified = probe.LastModified,
            ConditionalUrl = "notifications:all=true;participating=false",
            PollIntervalSeconds = Math.Max(1, probe.PollIntervalSeconds)
        };
        _store.WritePollState(committed);
        return committed;
    }

    private async Task<List<string>> EnrichPendingAsync(CancellationToken cancellationToken)
    {
        var errors = new System.Collections.Concurrent.ConcurrentBag<string>();
        var pending = _store.PendingNotifications(_clock.GetUtcNow(), int.MaxValue);
        await Parallel.ForEachAsync(pending,
            new ParallelOptions { MaxDegreeOfParallelism = _options.TriageConcurrency, CancellationToken = cancellationToken },
            async (notification, ct) =>
            {
                try
                {
                    var evidence = await _github.GetEvidenceAsync(_store.Account, notification, ct);
                    _store.UpsertEvidence(evidence, _clock.GetUtcNow(), _options.ClosedMentionWindow);
                    _store.CompleteNotification(notification);
                    Changed();
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    var error = $"{notification.Repository} ({notification.ThreadId}): {ex.Message}";
                    errors.Add(error);
                    _store.FailNotification(notification, error, RetryAt(ex));
                    DebugLogger.Error("InboxEnrichment", ex);
                }
            });
        return errors.ToList();
    }

    private async Task<List<string>> RefreshTrackedAsync(CancellationToken cancellationToken)
    {
        var errors = new System.Collections.Concurrent.ConcurrentBag<string>();
        var now = _clock.GetUtcNow();
        var rebuiltSince = _evidenceRebuiltSince;
        var candidates = _store.ListItems().Where(i => i.State is not (InboxItemState.Done or InboxItemState.Dismissed) &&
            !(_refreshFailures.TryGetValue(i.Id, out var retryAt) && retryAt > now)).ToList();
        // Items built by an older evidence builder are rebuilt first, items about to be triaged ahead of the rest.
        var due = candidates.Where(i => i.LastSeenAt < rebuiltSince)
            .OrderBy(i => i.State == InboxItemState.NeedsTriage ? 0 : 1).ThenBy(i => i.LastSeenAt)
            .Take(_options.TriageConcurrency * 4).ToList();
        if (due.Count == 0)
        {
            due = candidates.Where(i => i.Evidence.State == "open" && now - i.LastSeenAt >= TimeSpan.FromMinutes(15))
                .OrderBy(i => i.LastSeenAt).Take(_options.TriageConcurrency).ToList();
        }
        await Parallel.ForEachAsync(due,
            new ParallelOptions { MaxDegreeOfParallelism = _options.TriageConcurrency, CancellationToken = cancellationToken },
            async (item, ct) =>
            {
                try
                {
                    var evidence = await _github.RefreshEvidenceAsync(_store.Account, item.Evidence, ct);
                    _store.UpsertEvidence(evidence, _clock.GetUtcNow(), _options.ClosedMentionWindow);
                    _refreshFailures.TryRemove(item.Id, out _);
                    if (item.LastSeenAt < rebuiltSince)
                        Changed();
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // A persistent failure lets the item be triaged from its stored evidence instead of waiting forever.
                    if (ex is not InboxGitHubException { IsRateLimit: true })
                        _refreshFailures[item.Id] = _clock.GetUtcNow().AddHours(1);
                    errors.Add($"{item.Evidence.Repository}#{item.Evidence.Number}: {ex.Message}");
                    DebugLogger.Error("InboxRefresh", ex);
                }
            });
        return errors.ToList();
    }

    private List<string> ReconcileReports()
    {
        var errors = new List<string>();
        foreach (var engagement in _store.ListEngagements())
        {
            try
            {
                foreach (var report in InboxHandoffFiles.ReadReports(engagement, engagement.LastSequence))
                    _store.ApplyReport(report, _clock.GetUtcNow());
            }
            catch (Exception ex)
            {
                DebugLogger.Error("InboxReport", ex);
                errors.Add($"Worker {engagement.Id}: {ex.Message}");
            }
        }
        return errors;
    }

    private static string? ErrorSummary(IEnumerable<string?> errors)
    {
        var lines = errors.Where(error => !string.IsNullOrWhiteSpace(error))
            .SelectMany(error => error!.Split('\n')).Distinct(StringComparer.Ordinal).ToArray();
        return lines.Length == 0 ? null : string.Join("\n", lines);
    }

    private void CheckLaunches()
    {
        var now = _clock.GetUtcNow();
        // Auto review workers are supervised by process instead, since nobody watches their startup.
        foreach (var job in _store.ListEngagements().Where(j => j.Mode != InboxEngagementMode.Auto &&
            j.Status == InboxWorkerStatus.Launching &&
            now - j.CreatedAt >= TimeSpan.FromSeconds(_options.LaunchAcknowledgmentSeconds)))
            _store.RecordLaunchFailure(job.Id,
                "The worker has not acknowledged startup. Inspect its recorded session before explicitly resuming or cancelling.", now);
    }

    private void CheckEligibility()
    {
        var now = _clock.GetUtcNow();
        var eligibility = string.Join(",", _store.ListItems().Where(i => !i.IsSnoozed(now)).Select(i => i.Id).Order());
        if (_lastEligibility != eligibility)
        {
            _lastEligibility = eligibility;
            Changed();
        }
    }

    private DateTimeOffset RetryAt(Exception exception) =>
        exception is InboxGitHubException { RetryAt: { } retryAt } ? retryAt :
            _clock.GetUtcNow().AddSeconds(Math.Max(_options.PollIntervalSeconds, _store.ReadPollState().PollIntervalSeconds));

    private async Task PollLoopAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                await PollOnceAsync(_stop.Token);
                var seconds = Math.Max(_options.PollIntervalSeconds, _store.ReadPollState().PollIntervalSeconds);
                using var interval = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                var delay = Task.Delay(TimeSpan.FromSeconds(seconds), _clock, interval.Token);
                var refresh = _refresh.Reader.ReadAsync(interval.Token).AsTask();
                await Task.WhenAny(delay, refresh);
                await interval.CancelAsync();
                try { await Task.WhenAll(delay, refresh); }
                catch (OperationCanceledException) when (interval.IsCancellationRequested) { }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex)
        {
            DebugLogger.Error("InboxCoordinator", ex);
            _store.WritePollState(_store.ReadPollState() with { Error = $"Inbox polling stopped: {ex.Message}" });
        }
        finally
        {
            _running = false;
            Changed();
        }
    }

    private InboxTriagePacket TriagePacket(InboxItem item)
    {
        static string Clip(string text, int length) => text.Length > length ? text[..length] + "\n[truncated]" : text;
        var prior = _store.LastTriage(item.Id);
        var pending = item.PendingSignals.ToList();
        var fresh = pending.Where(s => s.Generation > (prior?.Generation ?? 0)).ToList();
        if (fresh.Count == 0)
            fresh = pending;
        var freshKeys = fresh.Select(s => s.Key).ToHashSet(StringComparer.Ordinal);
        return new InboxTriagePacket
        {
            Id = item.Id,
            Version = item.Version,
            Repository = item.Evidence.Repository,
            Number = item.Evidence.Number,
            IsPullRequest = item.Evidence.IsPullRequest,
            Title = item.Evidence.Title,
            Url = item.Evidence.Url,
            Author = item.Evidence.Author,
            SubjectState = item.Evidence.State,
            Body = Clip(item.Evidence.Body, 1500),
            WatchAllowed = item.Evidence.IsComplete,
            PersonalSignalExceptionRequired = pending.Any(InboxPriority.IsPersonal),
            Notes = [.. RuleNotes(item), .. item.Evidence.ContextNotes.Take(8).Select(note => Clip(note, 300))],
            NewSignals = fresh.OrderBy(s => s.Generation).TakeLast(12)
                .Select(s => new InboxPacketSignal(s.Kind, s.Actor, s.Target, s.CreatedAt, s.Url, s.AsCodeOwner, Clip(s.Body, 500)))
                .ToList(),
            EarlierSignals = item.Signals.Where(s => s.IsActive && !freshKeys.Contains(s.Key)).OrderBy(s => s.Generation).TakeLast(10)
                .Select(s => new InboxPacketSignal(s.Kind, s.Actor, s.Target, s.CreatedAt, s.Url, s.AsCodeOwner, null))
                .ToList(),
            Reviews = item.Evidence.Reviews.OrderBy(r => r.SubmittedAt).TakeLast(5)
                .Select(r => new InboxPacketReview(r.Author, r.State, r.SubmittedAt,
                    r.CommitSha != null && r.CommitSha == item.Evidence.HeadSha, Clip(r.Body, 300)))
                .ToList(),
            PriorTriage = prior == null ? null : new InboxPriorTriage(prior.DecidedAt, prior.Decision.Recommendation,
                prior.Decision.Summary, prior.Decision.Reasons, prior.Decision.PersonalSignalException),
            AutoReview = item.State != InboxItemState.AutoClarify ? null :
                $"Auto review rule '{item.Auto?.Rule}' owns this pull request, and new text from a person arrived before its " +
                $"{(item.Auto?.InitialDone == true ? "re-review" : "initial GA review")}. If the new signals ask for a review, or once " +
                "you have asked the user (ask_user) any question they pose, call gh_inbox_auto_release with this version and the " +
                "user's answer as instructions. Otherwise decide it like any packet to hand it to the user." +
                (item.Auto?.Replies is { } replies ? $" Replies from people since the user's last review:\n{replies}" : "")
        };
    }

    private void Changed()
    {
        _changes.Writer.TryWrite(true);
        Interlocked.Exchange(ref _changeSignal, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
    }

    public async Task StopAsync()
    {
        _running = false;
        await _stop.CancelAsync();
        Changed();
        // A coordinator that never started never owned the queue, so the workers in it belong to another manager.
        if (_pollTask == null)
            return;
        await _pollTask;
        if (Interlocked.Exchange(ref _autoWorkersStopped, 1) != 0)
            return;
        try
        {
            StopAutoWorkers();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            DebugLogger.Error("InboxAutoStop", ex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _stop.Dispose();
        _syncGate.Dispose();
        _launchGate.Dispose();
        _autoGate.Dispose();
        _store.Dispose();
    }
}
