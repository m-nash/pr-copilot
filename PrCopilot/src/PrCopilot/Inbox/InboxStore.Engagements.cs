// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed partial class InboxStore
{
    public InboxEngagement ReserveEngagement(InboxEngagement engagement, long expectedVersion, bool userApproved, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(engagement);
        var auto = engagement.Mode == InboxEngagementMode.Auto;
        if (!userApproved && !auto)
            throw new InvalidOperationException("Explicit user approval is required to reserve an engagement.");
        ValidateReservation(engagement);
        return Write((connection, transaction) =>
        {
            var item = ReadItem(connection, transaction, engagement.ItemId);
            RequireVersion(item, expectedVersion);
            if (engagement.EvidenceVersion != item.Version || engagement.SignalGeneration != item.Generation)
                throw new InvalidOperationException("The engagement must capture the item's exact current version and signal generation.");
            if (item.IsSnoozed(now) || item.State is InboxItemState.Done or InboxItemState.Dismissed)
                throw new InvalidOperationException("Explicitly unsnooze or reopen this item before engaging.");
            if (auto && item.State != InboxItemState.AutoPending)
                throw new InvalidOperationException("Only an item claimed for auto review can start an unattended review.");

            var existing = Unfinished(connection, transaction, item.Id);
            if (existing != null)
                return existing;

            var job = engagement with { CreatedAt = now };
            Execute(connection, transaction, """
                INSERT INTO engagements (id, item_id, worker_id, unfinished, data)
                VALUES ($id, $item, $worker, 1, $data);
                """, ("$id", Uuid(job.Id)), ("$item", job.ItemId), ("$worker", Uuid(job.WorkerSessionId)),
                ("$data", InboxJson.Serialize(job)));
            var updated = item with
            {
                Version = checked(item.Version + 1),
                ActiveEngagementId = job.Id,
                State = InboxItemState.Launching,
                EngagedGeneration = Math.Max(item.EngagedGeneration, job.SignalGeneration)
            };
            SaveItem(connection, transaction, updated, item.Version);
            Audit(connection, transaction, item.Id, "engagement_reserved", InboxJson.Serialize(new
            {
                job.Id, job.WorkerSessionId, job.EvidenceVersion, job.SignalGeneration, UserApproved = userApproved, job.Mode
            }), now);
            return job;
        });
    }

    public void SaveHandoff(string engagementId, string hash)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hash);
        if (hash.Length != 64 || !hash.All(Uri.IsHexDigit))
            throw new ArgumentException("A SHA-256 handoff hash is required.", nameof(hash));
        Write((connection, transaction) =>
        {
            var job = ReadEngagement(connection, transaction, engagementId);
            if (job.HandoffHash != null)
            {
                if (!string.Equals(job.HandoffHash, hash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("The engagement handoff hash is immutable.");
                return;
            }
            SaveEngagement(connection, transaction, job with { HandoffHash = hash.ToLowerInvariant() });
            Audit(connection, transaction, job.ItemId, "handoff_saved",
                InboxJson.Serialize(new { job.Id, Hash = hash.ToLowerInvariant() }), DateTimeOffset.UtcNow);
        });
    }

    public void RecordLaunchFailure(string engagementId, string error, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(error);
        error = InboxStoreAuditText.Redact(error);
        Write((connection, transaction) =>
        {
            var job = ReadEngagement(connection, transaction, engagementId);
            if (job.Mode == InboxEngagementMode.Auto && job.IsUnfinished && job.Auto?.PostState == InboxAutoPostState.None)
            {
                var owned = ReadItem(connection, transaction, job.ItemId);
                if (owned.ActiveEngagementId != job.Id)
                    throw new InvalidOperationException("The launch no longer owns this item's engagement.");
                CompleteAuto(connection, transaction, job, owned, InboxAutoOutcome.Failed,
                    $"The auto review worker did not start: {error}", [], now);
                return;
            }
            if (job.LastSequence > 0 || !job.IsUnfinished || job.Mode == InboxEngagementMode.Auto)
            {
                Audit(connection, transaction, job.ItemId, "late_launch_failure",
                    InboxJson.Serialize(new { job.Id, Error = error }), now);
                return;
            }
            if (job.LaunchError == error && job.Status == InboxWorkerStatus.Failed)
                return;
            var item = ReadItem(connection, transaction, job.ItemId);
            if (item.ActiveEngagementId != job.Id)
                throw new InvalidOperationException("The launch no longer owns this item's engagement.");
            SaveEngagement(connection, transaction, job with { Status = InboxWorkerStatus.Failed, LaunchError = error });
            SaveItem(connection, transaction, item with
            {
                Version = checked(item.Version + 1), LastError = error
            }, item.Version);
            Audit(connection, transaction, item.Id, "launch_failed", InboxJson.Serialize(new { job.Id, Error = error }), now);
        });
    }

    public InboxEngagement ApplyReport(InboxWorkerReport report, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(report);
        report.Validate();
        report = report with { EngagementId = Uuid(report.EngagementId), WorkerSessionId = Uuid(report.WorkerSessionId) };
        Meaningful(report.Summary);
        if (!Enum.IsDefined(report.Status))
            throw new ArgumentException("Unsupported worker status.", nameof(report));
        ArgumentNullException.ThrowIfNull(report.Artifacts);
        foreach (var artifact in report.Artifacts)
            ArgumentException.ThrowIfNullOrWhiteSpace(artifact);
        return Write((connection, transaction) =>
        {
            var job = ReadEngagement(connection, transaction, report.EngagementId);
            if (Uuid(job.WorkerSessionId) != Uuid(report.WorkerSessionId) || job.SignalGeneration != report.SignalGeneration)
                throw new InvalidOperationException("The worker report does not match the reserved worker and captured signal generation.");
            if (job.Mode == InboxEngagementMode.Auto &&
                report.Status is not (InboxWorkerStatus.Active or InboxWorkerStatus.Failed or InboxWorkerStatus.Cancelled))
                throw new InvalidOperationException("An auto review worker reports only active or failed; the manager records the review outcome.");
            // A review whose post may already be on GitHub is settled from GitHub; ending it here could post it twice.
            if (job.Mode == InboxEngagementMode.Auto && job.IsUnfinished && report.Status != InboxWorkerStatus.Active &&
                job.Auto?.PostState is InboxAutoPostState.Posting or InboxAutoPostState.Posted)
                throw new InvalidOperationException("This auto review is being posted; its outcome is settled from GitHub. Try again shortly.");
            var previousReport = ReadRecord<InboxWorkerReport>(connection, transaction,
                "SELECT data FROM reports WHERE engagement_id = $id AND sequence = $sequence;",
                ("$id", Uuid(job.Id)), ("$sequence", report.Sequence));
            if (previousReport != null)
            {
                if (InboxJson.Serialize(previousReport) != InboxJson.Serialize(report))
                    throw new InvalidOperationException("A worker report sequence cannot be reused for different content.");
                return job;
            }

            var accepted = job.IsUnfinished && report.Sequence > job.LastSequence;
            Execute(connection, transaction, """
                INSERT INTO reports (engagement_id, sequence, accepted, data) VALUES ($id, $sequence, $accepted, $data);
                """, ("$id", Uuid(job.Id)), ("$sequence", report.Sequence), ("$accepted", accepted ? 1 : 0),
                ("$data", InboxJson.Serialize(report)));
            Audit(connection, transaction, job.ItemId, accepted ? "worker_report" : "worker_report_ignored",
                InboxJson.Serialize(report), now);
            if (!accepted)
                return job;

            var item = ReadItem(connection, transaction, job.ItemId);
            if (item.ActiveEngagementId != job.Id)
                throw new InvalidOperationException("This worker no longer owns the item's unfinished engagement.");
            if (job.Mode == InboxEngagementMode.Auto && report.Status != InboxWorkerStatus.Active)
            {
                var reported = job with
                {
                    LastSequence = report.Sequence,
                    LastReportAt = now,
                    Artifacts = job.Artifacts.Concat(report.Artifacts).Distinct(StringComparer.Ordinal).ToList()
                };
                return CompleteAuto(connection, transaction, reported, item,
                    report.Status == InboxWorkerStatus.Cancelled ? InboxAutoOutcome.Cancelled : InboxAutoOutcome.Failed,
                    report.Summary, report.Artifacts, now);
            }
            var updatedJob = job with
            {
                Status = report.Status,
                LastSequence = report.Sequence,
                LastReportAt = now,
                Summary = report.Summary,
                LaunchError = null,
                Artifacts = job.Artifacts.Concat(report.Artifacts).Distinct(StringComparer.Ordinal).ToList()
            };
            var error = item.LastError;
            if (error == job.LaunchError || (job.Status == InboxWorkerStatus.Failed && error == job.Summary))
                error = item.Evidence.IsComplete ? null : IncompleteError(item.Evidence);
            var updatedItem = item with
            {
                Version = checked(item.Version + 1),
                ActiveEngagementId = updatedJob.IsUnfinished ? job.Id : null,
                LastError = report.Status == InboxWorkerStatus.Failed ? InboxStoreAuditText.Redact(report.Summary) : error
            };
            switch (report.Status)
            {
                case InboxWorkerStatus.Active:
                    updatedItem = updatedItem with { State = InboxItemState.Active };
                    break;
                case InboxWorkerStatus.AwaitingUser:
                case InboxWorkerStatus.Failed:
                    updatedItem = updatedItem with { State = InboxItemState.AwaitingUser };
                    break;
                case InboxWorkerStatus.WaitingExternal:
                    updatedItem = updatedItem with
                    {
                        State = item.PendingSignals.Any(s => s.Generation > job.SignalGeneration)
                            ? ReadyState(item) : InboxItemState.WaitingExternal
                    };
                    break;
                case InboxWorkerStatus.Completed:
                case InboxWorkerStatus.NoActionNeeded:
                    updatedItem = updatedItem with
                    {
                        AcknowledgedGeneration = Math.Max(item.AcknowledgedGeneration, job.SignalGeneration)
                    };
                    updatedItem = updatedItem with
                    {
                        State = updatedItem.PendingSignals.Any() ? ReadyState(updatedItem) : InboxItemState.Done
                    };
                    break;
                case InboxWorkerStatus.Cancelled:
                    updatedItem = updatedItem with { State = ReadyState(item) };
                    break;
            }
            SaveEngagement(connection, transaction, updatedJob);
            SaveItem(connection, transaction, updatedItem, item.Version);
            return updatedJob;
        });
    }

    private void ValidateReservation(InboxEngagement engagement)
    {
        ArgumentNullException.ThrowIfNull(engagement);
        _ = Uuid(engagement.Id);
        _ = Uuid(engagement.WorkerSessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(engagement.ItemId);
        if (engagement.SchemaVersion != 1)
            throw new InvalidOperationException("Unsupported engagement schema version.");
        if (engagement.Status != InboxWorkerStatus.Launching || engagement.LastSequence != 0 ||
            engagement.HandoffHash != null || engagement.LastReportAt != null || engagement.Summary != null ||
            engagement.LaunchError != null || engagement.Artifacts == null || engagement.Artifacts.Count != 0)
            throw new ArgumentException("A reservation cannot contain fabricated handoff or worker results.", nameof(engagement));
        if (!Enum.IsDefined(engagement.Mode) || (engagement.Mode == InboxEngagementMode.Auto) != (engagement.Auto != null))
            throw new ArgumentException("Only an auto review reservation carries auto review state.", nameof(engagement));
        if (engagement.Auto is { } auto && (string.IsNullOrWhiteSpace(auto.Rule) || string.IsNullOrWhiteSpace(auto.HeadSha) ||
            auto.Attempt < 1 || auto.ProcessId != null || auto.ProcessStartedAt != null || auto.SnapshotId != null ||
            auto.PostState != InboxAutoPostState.None || auto.ReviewId != null || auto.Outcome != null))
            throw new ArgumentException("An auto review reservation cannot contain fabricated progress.", nameof(engagement));
        var profile = FullPath(engagement.ProfileDirectory);
        var manager = FullPath(engagement.ManagerSessionFolder);
        var worker = FullPath(engagement.WorkerSessionFolder);
        var handoff = FullPath(engagement.HandoffPath);
        var envelope = FullPath(engagement.EnvelopePath);
        var results = FullPath(engagement.ResultDirectory);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (Uuid(Path.GetFileName(worker)) != Uuid(engagement.WorkerSessionId))
            throw new ArgumentException("The worker session folder must match the reserved worker UUID.", nameof(engagement));
        if (!string.Equals(profile, ProfileDirectory, comparison))
            throw new ArgumentException("The engagement belongs to a different inbox profile.", nameof(engagement));
        if (string.Equals(manager, worker, comparison) || string.Equals(handoff, envelope, comparison) ||
            !handoff.StartsWith(manager + Path.DirectorySeparatorChar, comparison) ||
            !envelope.StartsWith(manager + Path.DirectorySeparatorChar, comparison) ||
            !results.StartsWith(worker + Path.DirectorySeparatorChar, comparison))
            throw new ArgumentException("Handoff and result paths must belong to their distinct manager and worker sessions.", nameof(engagement));
    }
}
