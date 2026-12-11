// Licensed under the MIT License.

using PrCopilot.Services;
using ChangedFile = PrCopilot.Inbox.InboxAutoReviewData.ChangedFile;

namespace PrCopilot.Inbox;

internal sealed partial class InboxCoordinator
{
    // A failed check means the pull request may not be what its title says, so triage must see why.
    private static IEnumerable<string> RuleNotes(InboxItem item) =>
        item.RuleCheck is { } check && check.HeadSha == item.Evidence.HeadSha
            ? [$"Ignore rule '{check.Rule}' let this pull request through because its check failed: {Clip(check.Failure, 300)} " +
                "Look at it before trusting it."]
            : [];

    /// <summary>Moves items an ignore rule matches to history once any mirror check passes; a failed check goes to triage.</summary>
    private async Task<List<string>> RunIgnoreRulesAsync(CancellationToken cancellationToken)
    {
        List<string> errors = [];
        var rules = _autoSettings.Rules;
        if (!rules.Any(rule => rule.Action == InboxRule.IgnoreAction))
            return errors;
        var auto = _autoSettings.Current;
        var changed = false;
        foreach (var item in _store.ListItems())
        {
            var rule = InboxIgnoreRouting.Match(item, rules, auto, _clock.GetUtcNow());
            if (rule == null)
                continue;
            try
            {
                var (failure, source) = rule.MirrorOf == null ? (null, null)
                    : await VerifyMirrorAsync(item, rule.MirrorOf, rule.SourcePullRequest(item.Evidence.Title), cancellationToken);
                if (failure == null)
                    _store.IgnoreByRule(item.Id, item.Version, rule.Name, source == null
                        ? $"Ignored by rule '{rule.Name}'."
                        : $"Ignored by rule '{rule.Name}': every changed file matches {source}.", _clock.GetUtcNow());
                else
                    _store.RecordRuleCheck(item.Id, item.Version,
                        new InboxRuleCheck { Rule = rule.Name, HeadSha = item.Evidence.HeadSha, Failure = failure }, _clock.GetUtcNow());
                changed = true;
            }
            catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException)
            {
                // A concurrent change; the next poll routes the item from its new version.
                DebugLogger.Error("InboxIgnoreRule", ex);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                DebugLogger.Error("InboxIgnoreRule", ex);
                errors.Add($"Rule {rule.Name} on {item.Evidence.Repository}#{item.Evidence.Number}: {ex.Message}");
            }
        }
        if (changed)
            Changed();
        return errors;
    }

    /// <summary>
    /// Null when every file the pull request changes is identical to the source: the source pull request's head, or the
    /// source repository's default branch when there is none. Otherwise, why not.
    /// </summary>
    private async Task<(string? Failure, string? Source)> VerifyMirrorAsync(InboxItem item, InboxMirror mirror, int? sourcePull,
        CancellationToken cancellationToken)
    {
        var evidence = item.Evidence;
        if (_autoGitHub == null)
            return ("this inbox can't read pull request files to check it.", null);
        var account = _store.Account;
        var files = await _autoGitHub.GetFilesAsync(account, evidence.Repository, evidence.Number, cancellationToken);
        if (files.Count == 0)
            return ("it changes no files.", null);
        if (files.FirstOrDefault(file => !mirror.Contains(file.Path) || file.PreviousPath is { } previous && !mirror.Contains(previous))
            is { } outside)
            return ($"it changes {outside.Path}, which is outside {mirror.Prefix()}.", null);
        var ours = Contents(files, mirror);
        string source;
        Dictionary<string, string?> theirs;
        if (sourcePull is { } number)
        {
            source = $"{mirror.Repository}#{number}";
            IReadOnlyList<ChangedFile> sourceFiles;
            try
            {
                sourceFiles = await _autoGitHub.GetFilesAsync(account, mirror.Repository, number, cancellationToken);
            }
            catch (InboxGitHubException ex) when (ex.StatusCode == 404)
            {
                return ($"{source} was not found.", null);
            }
            theirs = Contents(sourceFiles, mirror);
            // A path only one side changed must still be identical, so read the other side's copy.
            var onlyOurs = ours.Keys.Where(path => !theirs.ContainsKey(path)).ToList();
            var onlyTheirs = theirs.Keys.Where(path => !ours.ContainsKey(path)).ToList();
            if (onlyOurs.Count > 0)
            {
                var sourceHead = (await _autoGitHub.GetPullRequestAsync(account, mirror.Repository, number, cancellationToken)).HeadSha;
                foreach (var (path, sha) in await _autoGitHub.GetBlobShasAsync(account, mirror.Repository, sourceHead, onlyOurs, cancellationToken))
                    theirs[path] = sha;
            }
            if (onlyTheirs.Count > 0)
            {
                var head = (await _autoGitHub.GetPullRequestAsync(account, evidence.Repository, evidence.Number, cancellationToken)).HeadSha;
                foreach (var (path, sha) in await _autoGitHub.GetBlobShasAsync(account, evidence.Repository, head, onlyTheirs, cancellationToken))
                    ours[path] = sha;
            }
        }
        else
        {
            source = $"the default branch of {mirror.Repository}";
            var sourceHead = await _autoGitHub.GetDefaultBranchHeadAsync(account, mirror.Repository, cancellationToken);
            theirs = new(await _autoGitHub.GetBlobShasAsync(account, mirror.Repository, sourceHead, ours.Keys.ToList(), cancellationToken),
                StringComparer.Ordinal);
        }
        foreach (var path in ours.Keys.Union(theirs.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var mine = ours.GetValueOrDefault(path);
            var copy = theirs.GetValueOrDefault(path);
            if (!string.Equals(mine, copy, StringComparison.Ordinal))
                return (mine == null ? $"it lacks {path}, which {source} has."
                    : copy == null ? $"it has {path}, which {source} lacks."
                    : $"{path} differs from {source}.", null);
        }
        return (null, source);
    }

    /// <summary>Each changed path in the mirror folder: its blob at the pull request's head, or null where the head has no file there.</summary>
    private static Dictionary<string, string?> Contents(IEnumerable<ChangedFile> files, InboxMirror mirror)
    {
        Dictionary<string, string?> contents = new(StringComparer.Ordinal);
        foreach (var file in files)
        {
            if (file.PreviousPath is { } previous && mirror.Contains(previous))
                contents.TryAdd(previous, null);
            if (mirror.Contains(file.Path))
                contents[file.Path] = file.Status == "removed" ? null : file.Sha;
        }
        return contents;
    }
}
