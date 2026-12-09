// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed class InboxGitHubEvidenceBuilder
{
    /// <summary>Bump when evidence semantics change so stored items are rebuilt before their next triage.</summary>
    public const int Version = 2;

    private readonly InboxAccount _account;
    private readonly InboxEvidence _evidence;
    private readonly DateTimeOffset _createdAt;
    private readonly Dictionary<string, InboxGitHubContent> _contents = new(StringComparer.Ordinal);
    private readonly List<InboxSignal> _signals = [];
    private readonly List<InboxReviewReference> _reviews = [];
    private readonly HashSet<string> _notes = new(StringComparer.Ordinal);
    private bool _complete = true;

    public InboxGitHubEvidenceBuilder(InboxAccount account, InboxEvidence evidence, DateTimeOffset createdAt)
    {
        _account = account;
        _evidence = evidence;
        _createdAt = createdAt;
        if (string.IsNullOrWhiteSpace(evidence.Author))
            Incomplete("The subject author is unavailable; authored-PR exclusion cannot yet be verified.");
    }

    public bool HasTeamMentions => _contents.Values.Where(content => !IsSelf(content.Author))
        .Any(content => content.Mentions.Any(mention => mention.IsTeam));

    public void Incomplete(string note)
    {
        _complete = false;
        _notes.Add(note);
    }

    public void AddContent(string? id, string? body, string? url, InboxGitHubActor? author,
        DateTimeOffset? revisionAt)
    {
        if (string.IsNullOrWhiteSpace(id) || body == null || string.IsNullOrWhiteSpace(url) || revisionAt == null)
            throw new InboxGitHubException("A conversation source is missing its ID, body, URL, or revision timestamp.");
        InboxGitHubEndpoint.ValidateContentUrl(_account.Host, url, _evidence.Repository, _evidence.Number, _evidence.IsPullRequest);
        if (!_contents.TryAdd(id, new(id, body, url, author, revisionAt.Value, InboxGitHubMentions.Find(body))))
            throw new InboxGitHubException("A conversation source was repeated during pagination; retry a consistent snapshot.");
        if (string.IsNullOrWhiteSpace(author?.Login))
            Incomplete($"The author or editor of conversation source {id} is unavailable.");
    }

    public void AddEditedContent(string? id, string? body, string? url, InboxGitHubActor? author,
        InboxGitHubActor? editor, DateTimeOffset? createdAt, DateTimeOffset? lastEditedAt)
    {
        if (createdAt == null)
            throw new InboxGitHubException("A conversation source is missing its creation or publication time.");
        var revisionAt = lastEditedAt > createdAt ? lastEditedAt : createdAt;
        AddContent(id, body, url, lastEditedAt == null ? author : editor, revisionAt);
    }

    public void AddReview(InboxGitHubReview review)
    {
        if (string.IsNullOrWhiteSpace(review.Id) || string.IsNullOrWhiteSpace(review.State))
            throw new InboxGitHubException("A review is missing its ID or state.");
        if (IsDraft(review))
            return;
        if (review.SubmittedAt == null)
            throw new InboxGitHubException("A submitted review is missing its submission time.");
        AddEditedContent(review.Id, review.Body, review.Url, review.Author, review.Editor, review.SubmittedAt, review.LastEditedAt);
        if (string.IsNullOrWhiteSpace(review.Author?.Login))
            Incomplete($"The original author of review {review.Id} is unavailable.");
        if (string.IsNullOrWhiteSpace(review.Commit?.Oid))
            Incomplete($"Review {review.Id} has no accessible commit information.");
        _reviews.Add(new InboxReviewReference
        {
            Id = review.Id,
            Author = review.Author?.Login ?? "",
            Url = review.Url!,
            SubmittedAt = review.SubmittedAt.Value,
            Body = review.Body!,
            State = review.State,
            CommitSha = review.Commit?.Oid
        });
    }

    public InboxEvidence Build(IReadOnlyList<InboxGitHubReview> reviews,
        IReadOnlyList<InboxGitHubTimelineEvent> timeline, IReadOnlyList<InboxGitHubReviewRequest> currentRequests,
        InboxTeamMembership membership, InboxEvidence? previous)
    {
        AddMentions(membership);
        AddRequests(reviews, timeline, currentRequests, membership);
        if (previous != null)
        {
            var oldSignals = previous.Signals.ToDictionary(signal => signal.Key, StringComparer.Ordinal);
            for (var i = 0; i < _signals.Count; i++)
            {
                if (oldSignals.TryGetValue(_signals[i].Key, out var old))
                    _signals[i] = _signals[i] with { AsCodeOwner = _signals[i].AsCodeOwner ?? old.AsCodeOwner };
            }
        }
        return _evidence with
        {
            Signals = InboxSignalBodies.Deduplicate(_signals),
            Reviews = _reviews.OrderBy(review => review.Id, StringComparer.Ordinal).ToList(),
            ContextNotes = _notes.Order(StringComparer.Ordinal).ToList(),
            IsComplete = _complete
        };
    }

    private static bool IsDraft(InboxGitHubReview review) =>
        review.State is "PENDING" or "DRAFT";

    private bool IsSelf(InboxGitHubActor? author) =>
        string.Equals(author?.Login, _account.Login, StringComparison.OrdinalIgnoreCase);

    private void AddMentions(InboxTeamMembership membership)
    {
        foreach (var content in _contents.Values)
        {
            if (IsSelf(content.Author))
                continue;
            foreach (var mention in content.Mentions)
            {
                if (!mention.IsTeam && !mention.Target.Equals(_account.Login, StringComparison.OrdinalIgnoreCase))
                    continue;
                // Scoped package names such as @typespec/compiler look like team mentions; with complete
                // membership, anything outside the user's teams cannot be addressed to them.
                if (mention.IsTeam && membership.IsKnown && !membership.Contains(mention.Target))
                    continue;
                var kind = mention.IsTeam ? InboxSignalKind.TeamMention : InboxSignalKind.PersonalMention;
                if (mention.IsQuoted)
                {
                    kind = InboxSignalKind.Uncertain;
                    Incomplete($"Mention @{mention.Target} in {content.Id} is quoted, code, or escaped text, not a confirmed request.");
                }
                if (string.IsNullOrWhiteSpace(content.Author?.Login))
                {
                    kind = InboxSignalKind.Uncertain;
                    Incomplete($"Mention @{mention.Target} in {content.Id} cannot be attributed to a known actor.");
                }
                if (mention.IsTeam && !membership.Contains(mention.Target))
                {
                    kind = InboxSignalKind.Uncertain;
                    Incomplete($"Membership in @{mention.Target} is not verified; the team mention is not a personal request.");
                }
                _signals.Add(new InboxSignal
                {
                    Id = $"mention:{content.Id}:{mention.Target}",
                    Revision = InboxJson.Hash(content.Body),
                    Kind = kind,
                    CreatedAt = content.RevisionAt,
                    Url = content.Url,
                    Actor = content.Author?.Login ?? "",
                    Target = mention.Target,
                    Body = content.Body
                });
            }
        }
    }

    private void AddRequests(IReadOnlyList<InboxGitHubReview> reviews,
        IReadOnlyList<InboxGitHubTimelineEvent> timeline, IReadOnlyList<InboxGitHubReviewRequest> currentRequests,
        InboxTeamMembership membership)
    {
        Dictionary<string, InboxGitHubReviewRequest> current = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> sourceIds = new(StringComparer.Ordinal);
        foreach (var request in currentRequests)
        {
            if (string.IsNullOrWhiteSpace(request.Id) || !sourceIds.Add(request.Id))
                throw new InboxGitHubException("A current review request is missing its ID or repeated during pagination.");
            var target = request.RequestedReviewer?.Target;
            if (target == null)
            {
                AddUnknownRequest(request.Id, "A current review request has an inaccessible or unsupported reviewer.", true);
                continue;
            }
            if (!current.TryAdd(target, request))
                throw new InboxGitHubException("Conflicting current review requests were returned for one reviewer.");
        }

        foreach (var entry in timeline)
        {
            if (string.IsNullOrWhiteSpace(entry.Id) || entry.CreatedAt == null || !sourceIds.Add(entry.Id) ||
                entry.TypeName is not ("ReviewRequestedEvent" or "ReviewRequestRemovedEvent"))
                throw new InboxGitHubException("A review-request timeline page is incomplete or repeated.");
            if (entry.RequestedReviewer?.Target == null)
                AddUnknownRequest(entry.Id, "A historical review request has an inaccessible or unsupported reviewer.", false);
        }

        var priorReviews = reviews.Where(review => !IsDraft(review) && review.SubmittedAt != null &&
            IsSelf(review.Author) && review.Author?.IsBot == false).ToList();
        HashSet<string> attributed = new(StringComparer.OrdinalIgnoreCase);
        foreach (var group in timeline.Where(entry => entry.RequestedReviewer?.Target != null)
            .GroupBy(entry => entry.RequestedReviewer!.Target!, StringComparer.OrdinalIgnoreCase))
        {
            var target = group.Key;
            var ordered = group.OrderBy(entry => entry.CreatedAt).ThenBy(entry => entry.Id, StringComparer.Ordinal).ToList();
            var latest = ordered[^1];
            var ambiguous = ordered.Count(entry => entry.CreatedAt == latest.CreatedAt) > 1;
            var hasCurrent = current.TryGetValue(target, out var activeRequest);
            var canAttribute = hasCurrent && !ambiguous && latest.TypeName == "ReviewRequestedEvent";
            if (canAttribute)
                attributed.Add(target);
            foreach (var entry in ordered.Where(entry => entry.TypeName == "ReviewRequestedEvent"))
            {
                var kind = RequestKind(entry.RequestedReviewer!, membership);
                if (kind == null)
                    continue;
                var active = canAttribute && entry.Id == latest.Id;
                if (active && kind == InboxSignalKind.ReviewRequest &&
                    priorReviews.Any(review => review.SubmittedAt < entry.CreatedAt))
                    kind = InboxSignalKind.ReReviewRequest;
                if (active && priorReviews.Any(review => review.SubmittedAt == entry.CreatedAt))
                    Incomplete($"Review request {entry.Id} and the user's review have equal timestamps; their order is unverified.");
                if (string.IsNullOrWhiteSpace(entry.Actor?.Login))
                    Incomplete($"The actor of review request {entry.Id} is unavailable.");
                _signals.Add(new InboxSignal
                {
                    Id = $"review-request:{entry.Id}",
                    Revision = InboxJson.Hash($"{entry.Id}\n{target}\n{entry.CreatedAt:O}\n{entry.Actor?.Login}"),
                    Kind = kind.Value,
                    CreatedAt = entry.CreatedAt!.Value,
                    Url = _evidence.Url,
                    Actor = entry.Actor?.Login ?? "",
                    Target = target,
                    Body = "Review requested.",
                    AsCodeOwner = active ? activeRequest!.AsCodeOwner : null,
                    IsActive = active
                });
                if (active && activeRequest!.AsCodeOwner == null)
                    Incomplete($"Current ownership provenance for review request {entry.Id} is unavailable.");
            }
            if (hasCurrent && !canAttribute && RequestKind(activeRequest!.RequestedReviewer!, membership) != null)
                Incomplete($"The current request for @{target} cannot be attributed to a unique, unwithdrawn timeline event.");
        }

        foreach (var pair in current.Where(pair => !attributed.Contains(pair.Key)))
        {
            var kind = RequestKind(pair.Value.RequestedReviewer!, membership);
            if (kind == null)
                continue;
            Incomplete($"The creation time and earlier-review chronology of the current request for @{pair.Key} are unknown; the subject creation time is only a lower bound.");
            if (pair.Value.AsCodeOwner == null)
                Incomplete($"Current ownership provenance for @{pair.Key} is unavailable.");
            _signals.Add(new InboxSignal
            {
                Id = $"review-request:{pair.Value.Id}",
                Revision = InboxJson.Hash(pair.Value.Id!),
                Kind = kind.Value,
                CreatedAt = _createdAt,
                Url = _evidence.Url,
                Target = pair.Key,
                Body = "Current review request; historical creation time is unavailable.",
                AsCodeOwner = pair.Value.AsCodeOwner
            });
        }
        if (_signals.Any(signal => signal.Id.StartsWith("review-request:", StringComparison.Ordinal) && signal.AsCodeOwner == null))
            _notes.Add("Historical review-request events do not expose asCodeOwner; ownership is known only when captured from an attributable current request.");
    }

    private InboxSignalKind? RequestKind(InboxGitHubReviewer reviewer, InboxTeamMembership membership)
    {
        var target = reviewer.Target!;
        if (reviewer.TypeName == "User")
            return target.Equals(_account.Login, StringComparison.OrdinalIgnoreCase) ? InboxSignalKind.ReviewRequest : null;
        if (reviewer.TypeName != "Team")
            return null;
        if (membership.Contains(target))
            return InboxSignalKind.ReviewRequest;
        if (membership.IsKnown)
            return null;
        Incomplete($"Membership in @{target} is not verified; applicability of the review request is uncertain.");
        return InboxSignalKind.Uncertain;
    }

    private void AddUnknownRequest(string id, string note, bool active)
    {
        Incomplete(note);
        _signals.Add(new InboxSignal
        {
            Id = $"review-request:{id}",
            Revision = InboxJson.Hash(id),
            Kind = InboxSignalKind.Uncertain,
            CreatedAt = _createdAt,
            Url = _evidence.Url,
            Body = note,
            IsActive = active
        });
    }
}
