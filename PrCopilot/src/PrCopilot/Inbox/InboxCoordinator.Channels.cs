// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using PrCopilot.Services;

namespace PrCopilot.Inbox;

internal sealed partial class InboxCoordinator
{
    // Reads overlap, since a post can land while the manager is reading; a post's requests are recorded once.
    private static readonly TimeSpan ChannelOverlap = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan FirstChannelLookBack = TimeSpan.FromDays(1);
    // A read that keeps failing holds its window at most this long, so one unreadable link can't widen every read forever.
    private static readonly TimeSpan MaximumChannelHold = TimeSpan.FromDays(7);
    private static readonly Regex PullRequestLink = new(
        @"\A(?:https://(?<host>[^/\s]+)/)?(?<repo>[A-Za-z0-9][A-Za-z0-9_.-]*/[A-Za-z0-9_.-]+)(?:/pull/|#)(?<number>[0-9]{1,9})(?:[/?#][^\s]*)?\z",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private readonly ConcurrentDictionary<string, DateTimeOffset> _channelHandedOut = new(StringComparer.OrdinalIgnoreCase);
    private string? _channelError;

    /// <summary>Channels the manager should read now, each with a delta read of the posts changed since its last complete read.</summary>
    private List<InboxChannelCheck> DueChannelChecks(DateTimeOffset now)
    {
        if (_autoGitHub == null || _autoLauncher == null || !_autoSettings.Current.Enabled)
            return [];
        var rules = _autoSettings.Rules.Where(rule => rule.Channel != null).ToList();
        if (rules.Count == 0)
            return [];
        var checks = _store.ChannelChecks();
        var coverage = _store.ChannelCoverage();
        List<InboxChannelCheck> due = [];
        foreach (var rule in rules)
        {
            var channel = rule.Channel!;
            if (checks.TryGetValue(rule.Name, out var tried) && now - tried < TimeSpan.FromMinutes(channel.IntervalMinutes))
                continue;
            // The read's start must not move while it is due, or every evaluation would look like new work.
            var since = coverage.TryGetValue(rule.Name, out var covered) ? covered - ChannelOverlap
                : (_startedAt == default ? now : _startedAt) - FirstChannelLookBack;
            due.Add(new InboxChannelCheck(rule.Name, channel.Label(), channel.DeltaPath(since), rule.Repositories,
                channel.RequestFilter));
        }
        return due;
    }

    /// <summary>Remembers when each channel check first went to the manager, which is how far a complete read covers.</summary>
    private void HandOutChannelChecks(IEnumerable<InboxChannelCheck> checks)
    {
        foreach (var check in checks)
            _channelHandedOut.TryAdd(check.Rule, _clock.GetUtcNow());
    }

    /// <summary>Records what the manager read from a channel: the pull requests each post asks to have reviewed.</summary>
    public async Task<InboxChannelResult> RecordChannelRequestsAsync(string ruleName, IReadOnlyList<InboxChannelRequest> requests,
        string? error, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(requests);
        var rule = _autoSettings.Rules.FirstOrDefault(r => r.Channel != null && string.Equals(r.Name, ruleName, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"There is no channel rule named '{ruleName}'.");
        foreach (var request in requests)
            request.Validate();
        var account = _store.Account;
        List<string> recorded = [];
        List<InboxChannelSkip> skipped = [];
        var unread = false;
        foreach (var request in requests)
        {
            foreach (var link in request.PullRequests.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var match = PullRequestLink.Match(link.Trim());
                if (!match.Success || match.Groups["host"].Success &&
                    !string.Equals(match.Groups["host"].Value, account.Host, StringComparison.OrdinalIgnoreCase))
                {
                    skipped.Add(new(link, $"It isn't a pull request link on {account.Host}."));
                    continue;
                }
                var repository = rule.Repositories.FirstOrDefault(r =>
                    string.Equals(r, match.Groups["repo"].Value, StringComparison.OrdinalIgnoreCase));
                if (repository == null)
                {
                    skipped.Add(new(link, $"Rule '{rule.Name}' covers only {string.Join(", ", rule.Repositories)}."));
                    continue;
                }
                var number = int.Parse(match.Groups["number"].Value, CultureInfo.InvariantCulture);
                InboxEvidence evidence;
                try
                {
                    evidence = await _github.GetPullRequestEvidenceAsync(account, repository, number, cancellationToken);
                }
                catch (InboxGitHubException ex)
                {
                    DebugLogger.Error("InboxChannelRequest", ex);
                    skipped.Add(new(link, $"GitHub could not read it: {ex.Message}"));
                    unread = true;
                    continue;
                }
                // Handoffs accept only GitHub links, so the post's link travels in the text.
                var signal = new InboxSignal
                {
                    Id = $"channel:{rule.Name}:{request.MessageId}:{evidence.Repository}#{evidence.Number}",
                    Revision = "1",
                    Kind = InboxSignalKind.ChannelRequest,
                    CreatedAt = request.PostedAt,
                    Url = evidence.Url,
                    Actor = request.Requester,
                    Target = rule.Name,
                    Body = $"{Clip(request.Excerpt.Trim(), 500)}\n\nAsked in {rule.Channel!.Label()}: {request.MessageUrl}"
                };
                var item = _store.UpsertEvidence(evidence with { Signals = [.. evidence.Signals, signal] }, _clock.GetUtcNow(),
                    _options.ClosedMentionWindow);
                if (item == null)
                    skipped.Add(new(link, "It's your own pull request."));
                else if (item.State is InboxItemState.Done or InboxItemState.Dismissed)
                    skipped.Add(new(link, $"It's {evidence.State}."));
                else
                    recorded.Add($"{evidence.Repository}#{evidence.Number}");
            }
        }
        _channelError = error == null ? null : $"Reading {rule.Channel!.Label()} failed: {Clip(error, 300)}";
        var now = _clock.GetUtcNow();
        // Only a complete read moves the window, so the next read covers again what a failed one missed.
        DateTimeOffset? covered = _channelHandedOut.TryRemove(rule.Name, out var handedOut) && error == null && !unread
            ? handedOut : null;
        if (covered == null && _store.ChannelCoverage().TryGetValue(rule.Name, out var held) && held < now - MaximumChannelHold)
            covered = now - MaximumChannelHold;
        _store.RecordChannelCheck(rule.Name, now, covered);
        Changed();
        return new InboxChannelResult(recorded, skipped);
    }

    /// <summary>Whether the user submitted a review of the item's pull request after a time, which answers a request.</summary>
    private async Task<bool> ReviewedSinceAsync(InboxItem item, DateTimeOffset since, CancellationToken cancellationToken)
    {
        var account = _store.Account;
        var conversation = await _autoGitHub!.GetConversationAsync(account, item.Evidence.Repository, item.Evidence.Number,
            cancellationToken);
        return conversation.Entries.Any(e => e.Kind == "review" && InboxRule.SameLogin(e.Author, account.Login) && e.CreatedAt > since);
    }

    /// <summary>
    /// Opens an interactive engagement for a pull request that changes paths the rule says need a review the user confirms.
    /// The rule is the user's standing approval to open the tab; posting from it still needs their approval there.
    /// </summary>
    private async Task EngageForRuleAsync(InboxItem item, InboxRule rule, InboxSignal? request, List<string> paths,
        CancellationToken cancellationToken)
    {
        var asked = request == null ? $"Rule '{rule.Name}' matched this pull request."
            : $"Someone asked for this review in {rule.Channel!.Label()}; their post is the channel_request signal below.";
        // File names come from the pull request author, so only the user's own globs describe what matched.
        var globs = string.Join(", ", rule.EngagePaths.Where(glob => paths.Any(path => InboxPathGlob.Matches(glob, path))));
        await EngageAsync(item.Id, item.Version, userApproved: true,
            $"{asked} It changes files matching {globs}, which rule '{rule.Name}' marks for a review I confirm, such as new APIs " +
            "or behavior in core libraries. Review the whole pull request now, those changes first. Then show me the exact review " +
            "you would post and wait for my approval before posting anything.", cancellationToken, origin: rule.Name);
    }
}
