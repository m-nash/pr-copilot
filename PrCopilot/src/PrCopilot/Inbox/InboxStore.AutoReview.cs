// Licensed under the MIT License.

using Microsoft.Data.Sqlite;

namespace PrCopilot.Inbox;

internal sealed partial class InboxStore
{
    private const string EnabledSinceKey = "autoReviewEnabledSince";
    private const string SkipsKey = "autoReviewSkipped";

    public InboxItem ClaimAutoReview(string itemId, long expectedVersion, string rule, InboxItemState state, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rule);
        if (state is not (InboxItemState.AutoPending or InboxItemState.AutoClarify))
            throw new ArgumentOutOfRangeException(nameof(state), "Auto review claims an item as pending or awaiting clarification.");
        return Write((connection, transaction) =>
        {
            var item = ReadItem(connection, transaction, itemId);
            RequireVersion(item, expectedVersion);
            if (item.ActiveEngagementId != null || Unfinished(connection, transaction, item.Id) != null)
                throw new InvalidOperationException("An item with an unfinished engagement cannot be claimed for auto review.");
            if (item.State is InboxItemState.Done or InboxItemState.Dismissed)
                throw new InvalidOperationException("Reopen a closed item before auto review can claim it.");

            var signals = item.Signals;
            var generation = item.Generation;
            if (item.Auto?.InitialDone != true && !signals.Any(s => s.Kind == InboxSignalKind.AutoReview))
            {
                var signal = InboxAutoReviewRouting.InitialSignal(item.Evidence, rule, Account.Login, now) with
                {
                    Generation = checked(++generation)
                };
                signals = [.. signals, signal];
            }
            var fresh = item.State is not (InboxItemState.AutoPending or InboxItemState.AutoClarify);
            var auto = (item.Auto ?? new InboxItemAuto { Rule = rule }) with
            {
                Rule = rule,
                Parked = null,
                ClaimedAt = fresh ? now : item.Auto?.ClaimedAt ?? now,
                PriorState = fresh ? item.State : item.Auto?.PriorState
            };
            var updated = item with
            {
                Version = checked(item.Version + 1),
                Signals = signals,
                Generation = generation,
                State = state,
                Auto = auto
            };
            SaveItem(connection, transaction, updated, item.Version);
            Audit(connection, transaction, item.Id, "auto_claim", InboxJson.Serialize(new
            {
                Rule = rule,
                State = state,
                updated.Generation,
                Initial = !auto.InitialDone
            }), now);
            return updated;
        });
    }

    /// <summary>Hands an item auto review no longer applies to back to its pre-claim state, for example when auto review is disabled.</summary>
    public InboxItem ReleaseAutoReview(string itemId, long expectedVersion, string reason, DateTimeOffset now)
    {
        Meaningful(reason);
        return Write((connection, transaction) =>
        {
            var item = ReadItem(connection, transaction, itemId);
            RequireVersion(item, expectedVersion);
            RequireAutoOwned(item);
            var updated = item with
            {
                Version = checked(item.Version + 1),
                State = RestoreAutoState(item),
                Auto = item.Auto is { } auto ? auto with { PriorState = null } : null,
                Note = reason
            };
            SaveItem(connection, transaction, updated, item.Version);
            Audit(connection, transaction, item.Id, "auto_release", reason, now);
            return updated;
        });
    }

    /// <summary>The manager's routing of new human text: auto review proceeds, carrying any answer the user gave.</summary>
    public InboxItem ReleaseAutoClarify(string itemId, long expectedVersion, string? instructions, DateTimeOffset now)
    {
        instructions = string.IsNullOrWhiteSpace(instructions) ? null : instructions.Trim();
        if (instructions?.Length > 8192)
            throw new ArgumentException("Auto review instructions are limited to 8192 characters.", nameof(instructions));
        return Write((connection, transaction) =>
        {
            var item = ReadItem(connection, transaction, itemId);
            RequireVersion(item, expectedVersion);
            if (item.State != InboxItemState.AutoClarify || item.Auto == null || item.ActiveEngagementId != null)
                throw new InvalidOperationException("Only an item waiting for auto review clarification can be released.");
            var combined = item.Auto.Instructions == null ? instructions
                : instructions == null ? item.Auto.Instructions : item.Auto.Instructions + "\n\n" + instructions;
            var updated = item with
            {
                Version = checked(item.Version + 1),
                State = InboxItemState.AutoPending,
                Auto = item.Auto with { ReleasedGeneration = item.Generation, Instructions = combined, Replies = null }
            };
            SaveItem(connection, transaction, updated, item.Version);
            Audit(connection, transaction, item.Id, "auto_clarified",
                InboxJson.Serialize(new { item.Generation, Instructions = instructions }), now);
            return updated;
        });
    }

    /// <summary>Hands a re-review to the manager first because people replied since the user's last review.</summary>
    public InboxItem ClarifyAutoReview(string itemId, long expectedVersion, string replies, DateTimeOffset now)
    {
        Meaningful(replies);
        return Write((connection, transaction) =>
        {
            var item = ReadItem(connection, transaction, itemId);
            RequireVersion(item, expectedVersion);
            RequireAutoOwned(item);
            var updated = item with
            {
                Version = checked(item.Version + 1),
                State = InboxItemState.AutoClarify,
                Auto = item.Auto! with { Replies = replies }
            };
            SaveItem(connection, transaction, updated, item.Version);
            Audit(connection, transaction, item.Id, "auto_replies", replies, now);
            return updated;
        });
    }

    /// <summary>Permanently excludes an item from auto review, such as one a person reviewed before auto review was enabled.</summary>
    public InboxItem SkipAutoReview(string itemId, long expectedVersion, string reason, DateTimeOffset now)
    {
        Meaningful(reason);
        return Write((connection, transaction) =>
        {
            var item = ReadItem(connection, transaction, itemId);
            RequireVersion(item, expectedVersion);
            if (item.ActiveEngagementId != null)
                throw new InvalidOperationException("An item with an unfinished engagement cannot be excluded from auto review.");
            var signals = item.Signals.Select(s => s.Kind == InboxSignalKind.AutoReview && s.IsActive ? s with { IsActive = false } : s)
                .ToList();
            var state = item.State is InboxItemState.AutoPending or InboxItemState.AutoClarify
                ? RestoreAutoState(item with { Signals = signals }) : item.State;
            var updated = item with
            {
                Version = checked(item.Version + 1),
                Signals = signals,
                State = state,
                Auto = (item.Auto ?? new InboxItemAuto { Rule = "unknown" }) with { Skipped = reason, PriorState = null },
                Note = reason
            };
            SaveItem(connection, transaction, updated, item.Version);
            Audit(connection, transaction, item.Id, "auto_skip", reason, now);
            return updated;
        });
    }

    /// <summary>Fails closed: hands the item to the user's ready queue with the reason auto review could not finish it.</summary>
    public InboxItem ParkAutoReview(string itemId, long expectedVersion, string reason, DateTimeOffset now)
    {
        Meaningful(reason);
        return Write((connection, transaction) =>
        {
            var item = ReadItem(connection, transaction, itemId);
            RequireVersion(item, expectedVersion);
            RequireAutoOwned(item);
            var updated = item with
            {
                Version = checked(item.Version + 1),
                State = InboxItemState.ShouldAddress,
                Decision = AutoDecision(item, reason),
                Auto = item.Auto! with { Parked = reason, PriorState = null },
                Note = reason
            };
            SaveItem(connection, transaction, updated, item.Version);
            Audit(connection, transaction, item.Id, "auto_park", reason, now);
            return updated;
        });
    }

    public InboxEngagement UpdateAutoEngagement(string engagementId, Func<InboxAutoReviewState, InboxAutoReviewState> update)
    {
        ArgumentNullException.ThrowIfNull(update);
        return Write((connection, transaction) =>
        {
            var job = ReadEngagement(connection, transaction, engagementId);
            if (job.Mode != InboxEngagementMode.Auto || job.Auto == null)
                throw new InvalidOperationException("This is not an auto review engagement.");
            if (!job.IsUnfinished)
                throw new InvalidOperationException("This auto review engagement already ended.");
            var updated = job with { Auto = update(job.Auto) };
            SaveEngagement(connection, transaction, updated);
            return updated;
        });
    }

    /// <summary>Records the manager-owned outcome of an auto review. An engagement that already ended is returned unchanged.</summary>
    public InboxEngagement CompleteAutoReview(string engagementId, InboxAutoOutcome outcome, string summary,
        IReadOnlyList<string>? artifacts, DateTimeOffset now)
    {
        Meaningful(summary);
        if (!Enum.IsDefined(outcome))
            throw new ArgumentOutOfRangeException(nameof(outcome));
        return Write((connection, transaction) =>
        {
            var job = ReadEngagement(connection, transaction, engagementId);
            if (job.Mode != InboxEngagementMode.Auto || job.Auto == null)
                throw new InvalidOperationException("This is not an auto review engagement.");
            if (!job.IsUnfinished)
                return job;
            var item = ReadItem(connection, transaction, job.ItemId);
            if (item.ActiveEngagementId != job.Id)
                throw new InvalidOperationException("This auto review no longer owns the item.");
            return CompleteAuto(connection, transaction, job, item, outcome, summary, artifacts ?? [], now);
        });
    }

    /// <summary>When auto review was first enabled for this profile; earlier pull requests are only caught up if no person reviewed them.</summary>
    public DateTimeOffset AutoReviewEnabledSince(DateTimeOffset now) => Write((connection, transaction) =>
    {
        Execute(connection, transaction, "INSERT OR IGNORE INTO metadata (key, value) VALUES ($key, $value);",
            ("$key", EnabledSinceKey), ("$value", InboxJson.Serialize(now)));
        using var command = Command(connection, transaction, "SELECT value FROM metadata WHERE key = $key;", ("$key", EnabledSinceKey));
        return InboxJson.Deserialize<DateTimeOffset>((string)command.ExecuteScalar()!);
    });

    public IReadOnlyDictionary<string, string> AutoReviewSkips() => Read(connection =>
        ReadRecord<Dictionary<string, string>>(connection, null, "SELECT value FROM metadata WHERE key = $key;", ("$key", SkipsKey))
        ?? new Dictionary<string, string>());

    public void AddAutoReviewSkip(string pullRequest, string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pullRequest);
        Meaningful(reason);
        Write((connection, transaction) =>
        {
            var skips = ReadRecord<Dictionary<string, string>>(connection, transaction,
                "SELECT value FROM metadata WHERE key = $key;", ("$key", SkipsKey)) ?? [];
            skips[pullRequest] = reason;
            Execute(connection, transaction, """
                INSERT INTO metadata (key, value) VALUES ($key, $value)
                ON CONFLICT(key) DO UPDATE SET value = excluded.value;
                """, ("$key", SkipsKey), ("$value", InboxJson.Serialize(skips)));
        });
    }

    private InboxEngagement CompleteAuto(SqliteConnection connection, SqliteTransaction transaction, InboxEngagement job,
        InboxItem item, InboxAutoOutcome outcome, string summary, IReadOnlyList<string> artifacts, DateTimeOffset now)
    {
        summary = summary.Length > 2000 ? summary[..2000] + "…" : summary;
        var status = outcome switch
        {
            InboxAutoOutcome.Posted or InboxAutoOutcome.Waiting => InboxWorkerStatus.WaitingExternal,
            InboxAutoOutcome.NoFindings or InboxAutoOutcome.Drafted => InboxWorkerStatus.Completed,
            InboxAutoOutcome.NotPosted or InboxAutoOutcome.Failed => InboxWorkerStatus.Failed,
            _ => InboxWorkerStatus.Cancelled
        };
        var updatedJob = job with
        {
            Status = status,
            Summary = summary,
            LaunchError = null,
            Artifacts = job.Artifacts.Concat(artifacts).Distinct(StringComparer.Ordinal).ToList(),
            Auto = job.Auto! with { Outcome = outcome }
        };
        var auto = item.Auto ?? new InboxItemAuto { Rule = job.Auto!.Rule };
        var acknowledged = item with { AcknowledgedGeneration = Math.Max(item.AcknowledgedGeneration, job.SignalGeneration) };
        // Signals that arrived during the review were not part of it, so they route the item again.
        var newer = item.PendingSignals.Any(s => s.Generation > job.SignalGeneration);
        var done = auto with { InitialDone = true, Instructions = null, Parked = null, PriorState = null };
        var updated = outcome switch
        {
            InboxAutoOutcome.Posted or InboxAutoOutcome.Waiting => acknowledged with
            {
                State = newer ? InboxItemState.NeedsTriage : InboxItemState.WaitingExternal,
                Decision = newer ? null : item.Decision,
                Auto = done
            },
            InboxAutoOutcome.NoFindings => acknowledged with
            {
                State = newer ? InboxItemState.NeedsTriage : InboxItemState.ShouldAddress,
                Decision = newer ? null : AutoDecision(item, summary),
                Auto = done
            },
            InboxAutoOutcome.Drafted or InboxAutoOutcome.NotPosted => acknowledged with
            {
                State = InboxItemState.ShouldAddress,
                Decision = AutoDecision(item, summary),
                Auto = done with { Parked = summary }
            },
            InboxAutoOutcome.Failed => item with { State = InboxItemState.AutoPending, Auto = auto },
            InboxAutoOutcome.Cancelled => item with
            {
                State = InboxItemState.ShouldAddress,
                Decision = AutoDecision(item, summary),
                Auto = auto with { Parked = summary, PriorState = null }
            },
            _ => item with { State = RestoreAutoState(item), Auto = auto with { PriorState = null } }
        };
        updated = updated with { Version = checked(item.Version + 1), ActiveEngagementId = null, Note = summary };
        SaveEngagement(connection, transaction, updatedJob);
        SaveItem(connection, transaction, updated, item.Version);
        Audit(connection, transaction, item.Id, "auto_outcome", InboxJson.Serialize(new
        {
            job.Id,
            Outcome = outcome,
            Summary = summary,
            Artifacts = artifacts,
            job.SignalGeneration
        }), now);
        return updatedJob;
    }

    private static void RequireAutoOwned(InboxItem item)
    {
        if (item.State is not (InboxItemState.AutoPending or InboxItemState.AutoClarify) || item.ActiveEngagementId != null)
            throw new InvalidOperationException("Auto review does not currently own this item.");
    }

    private static InboxItemState RestoreAutoState(InboxItem item)
    {
        if (item.Auto?.PriorState is { } prior && prior is InboxItemState.NeedsTriage or InboxItemState.ShouldAddress or
            InboxItemState.Watching or InboxItemState.WaitingExternal)
            return prior;
        if (item.Decision != null)
            return DecisionState(item.Decision);
        return item.PendingSignals.Any(s => s.Kind != InboxSignalKind.AutoReview) || !item.Evidence.IsComplete
            ? InboxItemState.NeedsTriage : InboxItemState.Watching;
    }

    private static InboxTriageDecision AutoDecision(InboxItem item, string summary) => new()
    {
        Recommendation = InboxRecommendation.ShouldAddress,
        Summary = summary,
        Reasons = [summary],
        EvidenceUrls = [item.Evidence.Url],
        Confidence = 1
    };
}
