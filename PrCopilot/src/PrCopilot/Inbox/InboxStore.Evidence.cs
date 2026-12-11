// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed partial class InboxStore
{
    public InboxItem? UpsertEvidence(InboxEvidence evidence, DateTimeOffset now, TimeSpan? closedMentionWindow = null)
    {
        evidence = NormalizeEvidence(evidence);
        return Write((connection, transaction) =>
        {
            if (evidence.IsPullRequest && string.Equals(evidence.Author, Account.Login, StringComparison.OrdinalIgnoreCase))
                return null;

            var previous = ReadRecord<InboxItem>(connection, transaction,
                "SELECT data FROM items WHERE id = $id;", ("$id", evidence.Id));
            if (previous == null && evidence.IsComplete && !evidence.Signals.Any(s => s.IsActive))
                return null;
            if (previous != null && (previous.Evidence.Number != evidence.Number ||
                previous.Evidence.IsPullRequest != evidence.IsPullRequest ||
                !string.Equals(previous.Evidence.Repository, evidence.Repository, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("An inbox item cannot change its repository or subject identity.");

            var signals = previous?.Signals.ToDictionary(s => s.Key, StringComparer.Ordinal) ?? [];
            var replayedRevision = evidence.Signals.Any(s => s.IsActive &&
                signals.TryGetValue(s.Key, out var known) && !known.IsActive && known.Generation > 0 &&
                signals.Values.Any(newer => newer.Id == s.Id && newer.Generation > known.Generation));
            var stale = replayedRevision || (previous != null && evidence.UpdatedAt < previous.Evidence.UpdatedAt);
            var generation = previous?.Generation ?? 0;
            var freshPersonal = false;
            // A new request in a watched channel is someone asking again, so like a personal mention it reopens a closed item.
            var freshRequest = false;
            var incoming = evidence.Signals.Select(s => s.Key).ToHashSet(StringComparer.Ordinal);
            var newRevisions = evidence.Signals.Where(s => !signals.ContainsKey(s.Key)).Select(s => s.Id)
                .ToHashSet(StringComparer.Ordinal);

            if (!stale)
            {
                foreach (var old in signals.Values.ToList())
                {
                    if (old.IsActive && ((!incoming.Contains(old.Key) && newRevisions.Contains(old.Id)) ||
                        (evidence.IsComplete && !incoming.Contains(old.Key) &&
                            old.Kind is InboxSignalKind.ReviewRequest or InboxSignalKind.ReReviewRequest or InboxSignalKind.Uncertain)))
                        signals[old.Key] = old with { IsActive = false };
                }
            }

            foreach (var signal in evidence.Signals)
            {
                if (signals.TryGetValue(signal.Key, out var known))
                {
                    if (!stale)
                        signals[signal.Key] = signal with { Generation = known.Generation, IsActive = known.IsActive && signal.IsActive };
                    if (!stale && signal.IsActive && !known.IsActive && known.Generation == 0 &&
                        !signals.Values.Any(s => s.Id == signal.Id && s.Generation > 0))
                    {
                        var activated = signal with { Generation = checked(++generation) };
                        signals[signal.Key] = activated;
                        freshPersonal |= IsPersonal(activated);
                        freshRequest |= activated.Kind == InboxSignalKind.ChannelRequest;
                    }
                    continue;
                }

                var active = signal.IsActive && !(stale && signals.Values.Any(s => s.Id == signal.Id));
                var added = signal with { IsActive = active, Generation = active ? checked(++generation) : 0 };
                signals.Add(added.Key, added);
                freshPersonal |= active && IsPersonal(added);
                freshRequest |= active && added.Kind == InboxSignalKind.ChannelRequest;
            }

            var currentEvidence = stale ? previous!.Evidence : evidence;
            var signalList = signals.Values.OrderBy(s => s.Generation).ThenBy(s => s.Key, StringComparer.Ordinal).ToList();
            var newlyActive = generation > (previous?.Generation ?? 0);
            // Commits, edits, and conversation text refresh stored evidence without invalidating triage;
            // only signal changes or an open/closed transition are material.
            var material = previous == null || previous.Evidence.State != currentEvidence.State ||
                InboxJson.Serialize(previous.Signals) != InboxJson.Serialize(signalList);
            var item = previous ?? new InboxItem
            {
                Id = evidence.Id, Evidence = currentEvidence, FirstSeenAt = now, LastSeenAt = now
            };
            var error = item.LastError;
            if (!currentEvidence.IsComplete)
                error = IncompleteError(currentEvidence);
            else if (previous?.Evidence.IsComplete == false && error == IncompleteError(previous.Evidence))
                error = null;
            item = item with
            {
                Evidence = currentEvidence,
                Signals = signalList,
                Generation = generation,
                LastSeenAt = now > item.LastSeenAt ? now : item.LastSeenAt,
                Version = previous == null ? 1 : material ? checked(previous.Version + 1) : previous.Version,
                Decision = newlyActive ? null : item.Decision,
                LastError = error
            };
            if (material && item.ActiveEngagementId == null)
            {
                if (item.State is InboxItemState.Done or InboxItemState.Dismissed)
                {
                    if (freshPersonal || freshRequest)
                        item = item with { State = InboxItemState.NeedsTriage };
                }
                else if (item.State != InboxItemState.WaitingExternal || newlyActive)
                {
                    if (!item.PendingSignals.Any() && currentEvidence.IsComplete)
                        item = item with { State = InboxItemState.Watching, Decision = null };
                    else if (item.Decision == null)
                        item = item with { State = InboxItemState.NeedsTriage };
                }
            }
            var autoClosed = material && closedMentionWindow is { } window && IsQuietClosedItem(item, now, window);
            if (autoClosed)
                item = CloseQuietly(item, closedMentionWindow!.Value);

            if (previous == null)
            {
                Execute(connection, transaction,
                    "INSERT INTO items (id, version, fingerprint, data) VALUES ($id, $version, $fingerprint, $data);",
                    ("$id", item.Id), ("$version", item.Version), ("$fingerprint", currentEvidence.Fingerprint()),
                    ("$data", InboxJson.Serialize(item)));
            }
            else
            {
                SaveItem(connection, transaction, item, previous.Version);
            }
            if (material)
            {
                Audit(connection, transaction, item.Id, "evidence", InboxJson.Serialize(new
                {
                    item.Version, item.Generation, Fingerprint = currentEvidence.Fingerprint(),
                    currentEvidence.IsComplete, Reopened = freshPersonal && previous?.State is InboxItemState.Done or InboxItemState.Dismissed,
                    Signals = signalList.Select(s => new { s.Id, s.Revision, s.Generation, s.Kind, s.IsActive })
                }), now);
            }
            if (autoClosed)
                AuditAutoClose(connection, transaction, item, closedMentionWindow!.Value, now);
            return item;
        });
    }

    public int CloseQuietClosedItems(DateTimeOffset now, TimeSpan closedMentionWindow) => Write((connection, transaction) =>
    {
        var closed = 0;
        foreach (var item in ReadRecords<InboxItem>(connection, transaction, "SELECT data FROM items ORDER BY id;"))
        {
            if (!IsQuietClosedItem(item, now, closedMentionWindow))
                continue;
            var updated = CloseQuietly(item, closedMentionWindow) with { Version = checked(item.Version + 1) };
            SaveItem(connection, transaction, updated, item.Version);
            AuditAutoClose(connection, transaction, updated, closedMentionWindow, now);
            closed++;
        }
        return closed;
    });

    // A merged or closed subject only needs the user when someone recently asked them directly;
    // older review requests and broad notifications are history, not triage work. An item waiting on
    // others had every signal handled by its worker, since any newer one would have sent it back to triage.
    private static bool IsQuietClosedItem(InboxItem item, DateTimeOffset now, TimeSpan window) =>
        item.Evidence.State is "closed" or "merged" &&
        item.ActiveEngagementId == null && item.PinOrder == null && !item.IsSnoozed(now) &&
        (item.State == InboxItemState.WaitingExternal ||
            (item.State is InboxItemState.NeedsTriage or InboxItemState.ShouldAddress or InboxItemState.Watching &&
                !item.Signals.Any(s => s.IsActive && IsPersonal(s) && s.CreatedAt >= now - window)));

    private static InboxItem CloseQuietly(InboxItem item, TimeSpan window) => item with
    {
        State = InboxItemState.Done,
        AcknowledgedGeneration = item.Generation,
        Note = item.State == InboxItemState.WaitingExternal
            ? $"Moved to history automatically: {item.Evidence.State} while waiting on others."
            : $"Moved to history automatically: {item.Evidence.State} with no personal mention or re-review request " +
                $"in the last {window.TotalDays.ToString("0", System.Globalization.CultureInfo.InvariantCulture)} days."
    };

    private static void AuditAutoClose(Microsoft.Data.Sqlite.SqliteConnection connection,
        Microsoft.Data.Sqlite.SqliteTransaction transaction, InboxItem item, TimeSpan window, DateTimeOffset now) =>
        Audit(connection, transaction, item.Id, "auto_close", InboxJson.Serialize(new
        {
            item.Version, item.Generation, SubjectState = item.Evidence.State, WindowDays = window.TotalDays, item.Note
        }), now);

    public InboxItem RecordTriage(string itemId, long expectedVersion, InboxTriageDecision decision, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(itemId);
        ArgumentNullException.ThrowIfNull(decision);
        ArgumentNullException.ThrowIfNull(decision.Reasons);
        ArgumentNullException.ThrowIfNull(decision.EvidenceUrls);
        decision.Validate();
        Meaningful(decision.Summary);
        foreach (var reason in decision.Reasons)
            Meaningful(reason);
        if (!Enum.IsDefined(decision.Recommendation))
            throw new ArgumentException("Unsupported triage recommendation.", nameof(decision));
        foreach (var url in decision.EvidenceUrls)
            ValidateUrl(url);

        return Write((connection, transaction) =>
        {
            var item = ReadItem(connection, transaction, itemId);
            RequireVersion(item, expectedVersion);
            if (decision.Recommendation == InboxRecommendation.Watch &&
                (!item.Evidence.IsComplete || decision.EvidenceUrls.Count == 0))
                throw new InvalidOperationException("Parking an item requires complete evidence and cited reasons, not ownership alone.");
            if (decision.Recommendation != InboxRecommendation.ShouldAddress && item.PendingSignals.Any(IsPersonal))
            {
                if (string.IsNullOrWhiteSpace(decision.PersonalSignalException) || decision.EvidenceUrls.Count == 0)
                    throw new InvalidOperationException("Demoting a personal signal requires an explicit exception and evidence URLs.");
                Meaningful(decision.PersonalSignalException);
            }

            var result = item with
            {
                Version = checked(item.Version + 1),
                Decision = decision,
                State = item.ActiveEngagementId != null || item.State is InboxItemState.Done or InboxItemState.Dismissed
                    ? item.State : DecisionState(decision),
                // Handing a clarification to the user keeps catch-up from claiming the item again until new signals arrive.
                Auto = item.State == InboxItemState.AutoClarify && item.Auto != null
                    ? item.Auto with { Parked = $"The manager handed it to the user: {decision.Summary}", PriorState = null, Replies = null }
                    : item.Auto
            };
            SaveItem(connection, transaction, result, item.Version);
            Audit(connection, transaction, item.Id, "triage", InboxJson.Serialize(new
            {
                ExpectedVersion = expectedVersion, item.Generation, Fingerprint = item.Evidence.Fingerprint(), Decision = decision
            }), now);
            return result;
        });
    }

    public InboxItem ApplyCommand(InboxQueueCommand command, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.ItemId);
        if (!Enum.IsDefined(command.Operation))
            throw new ArgumentException("Unsupported inbox queue operation.", nameof(command));
        return Write((connection, transaction) =>
        {
            var item = ReadItem(connection, transaction, command.ItemId);
            RequireVersion(item, command.ExpectedVersion);
            var unfinished = Unfinished(connection, transaction, item.Id);
            var result = item;
            switch (command.Operation)
            {
                case InboxQueueOperation.Pin:
                    if (command.PinOrder is < 0)
                        throw new ArgumentOutOfRangeException(nameof(command), "A pin order cannot be negative.");
                    result = item with { PinOrder = command.PinOrder ?? 0 };
                    break;
                case InboxQueueOperation.Unpin:
                    result = item with { PinOrder = null };
                    break;
                case InboxQueueOperation.Snooze:
                    if (command.SnoozedUntil is not { } until || until <= now)
                        throw new ArgumentException("A snooze deadline must be in the future.", nameof(command));
                    result = item with { SnoozedUntil = until };
                    break;
                case InboxQueueOperation.Unsnooze:
                    result = item with { SnoozedUntil = null };
                    break;
                case InboxQueueOperation.Dismiss:
                case InboxQueueOperation.MarkDone:
                    Meaningful(command.Note!);
                    if (unfinished != null)
                        throw new InvalidOperationException("Explicitly cancel or finish the unfinished engagement before closing this item.");
                    result = item with
                    {
                        State = command.Operation == InboxQueueOperation.Dismiss ? InboxItemState.Dismissed : InboxItemState.Done,
                        AcknowledgedGeneration = item.Generation,
                        Note = command.Note
                    };
                    break;
                case InboxQueueOperation.Reopen:
                    result = item with
                    {
                        State = unfinished == null ? ReadyState(item) : item.State,
                        Note = command.Note ?? item.Note
                    };
                    break;
                case InboxQueueOperation.Retry:
                    if (item.State is InboxItemState.Done or InboxItemState.Dismissed)
                        throw new InvalidOperationException("Explicitly reopen this item before retrying.");
                    result = unfinished != null ? item : item with
                    {
                        State = InboxItemState.NeedsTriage,
                        Decision = null,
                        LastError = item.Evidence.IsComplete ? null : item.LastError
                    };
                    break;
            }
            result = result with { Version = checked(item.Version + 1) };
            SaveItem(connection, transaction, result, item.Version);
            Audit(connection, transaction, item.Id, command.Operation.ToString(), InboxJson.Serialize(command), now);
            return result;
        });
    }

    private static InboxEvidence NormalizeEvidence(InboxEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentException.ThrowIfNullOrWhiteSpace(evidence.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(evidence.Repository);
        ArgumentOutOfRangeException.ThrowIfLessThan(evidence.Number, 1);
        ArgumentException.ThrowIfNullOrWhiteSpace(evidence.Author);
        ArgumentException.ThrowIfNullOrWhiteSpace(evidence.Title);
        ArgumentNullException.ThrowIfNull(evidence.Signals);
        ArgumentNullException.ThrowIfNull(evidence.Reviews);
        ArgumentNullException.ThrowIfNull(evidence.ContextNotes);
        ValidateUrl(evidence.Url);
        var signals = new Dictionary<string, InboxSignal>(StringComparer.Ordinal);
        foreach (var input in evidence.Signals)
        {
            ArgumentNullException.ThrowIfNull(input);
            ArgumentException.ThrowIfNullOrWhiteSpace(input.Id);
            ArgumentException.ThrowIfNullOrWhiteSpace(input.Revision);
            if (!Enum.IsDefined(input.Kind))
                throw new ArgumentException("Unsupported inbox signal kind.", nameof(evidence));
            ValidateUrl(input.Url);
            var signal = input with { Generation = 0 };
            if (signals.TryGetValue(signal.Key, out var existing) && existing != signal)
                throw new ArgumentException("A source revision has conflicting signal content.", nameof(evidence));
            signals[signal.Key] = signal;
        }
        if (signals.Values.Where(s => s.IsActive).GroupBy(s => s.Id, StringComparer.Ordinal).Any(g => g.Count() > 1))
            throw new ArgumentException("Only one revision of a source signal can be current.", nameof(evidence));
        return evidence with { Signals = signals.Values.OrderBy(s => s.Key, StringComparer.Ordinal).ToList() };
    }

    private static string IncompleteError(InboxEvidence evidence) => InboxStoreAuditText.Redact(
        "Evidence is incomplete. " + string.Join(" ", evidence.ContextNotes));

    private static bool IsPersonal(InboxSignal signal) =>
        signal.Kind is InboxSignalKind.PersonalMention or InboxSignalKind.ReReviewRequest;

    private static InboxItemState DecisionState(InboxTriageDecision decision) =>
        decision.Recommendation == InboxRecommendation.ShouldAddress ? InboxItemState.ShouldAddress : InboxItemState.Watching;

    private static InboxItemState ReadyState(InboxItem item) =>
        item.Decision == null ? InboxItemState.NeedsTriage : DecisionState(item.Decision);
}
