// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;

namespace PrCopilot.Inbox;

internal sealed record InboxRule
{
    public const string AutoReviewAction = "autoReview";
    public const string IgnoreAction = "ignore";
    private static readonly string[] Actions = [AutoReviewAction, IgnoreAction];
    private static readonly ConcurrentDictionary<string, Regex> Patterns = new(StringComparer.Ordinal);
    private static readonly Regex Login = new(@"\A[A-Za-z0-9][A-Za-z0-9-]{0,38}\z", RegexOptions.None, TimeSpan.FromSeconds(1));

    public required string Name { get; init; }
    public string? Action { get; init; }
    public List<string> Authors { get; init; } = [];
    public string? TitlePattern { get; init; }
    public List<string> Repositories { get; init; } = [];

    /// <summary>For ignore rules: only ignore pull requests whose changes are exact copies of this source.</summary>
    public InboxMirror? MirrorOf { get; init; }

    /// <summary>Instead of authors and a title, matches pull requests someone asks to have reviewed in this Teams channel.</summary>
    public InboxRuleChannel? Channel { get; init; }

    /// <summary>For autoReview rules: a pull request changing a file these globs match opens an interactive engagement instead.</summary>
    public List<string> EngagePaths { get; init; } = [];

    public bool Matches(string repository, string author, string title) =>
        Channel == null && Covers(repository) && Authors.Any(a => SameLogin(a, author)) && TitleMatches(title);

    public bool Covers(string repository) =>
        Repositories.Any(r => string.Equals(r, repository, StringComparison.OrdinalIgnoreCase));

    public bool TitleMatches(string title)
    {
        if (TitlePattern == null)
            return false;
        try { return Title.IsMatch(title); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    /// <summary>The changed paths that make a pull request an interactive engagement rather than an unattended review.</summary>
    public List<string> EngagingPaths(IEnumerable<string> paths) =>
        paths.Where(path => EngagePaths.Any(glob => InboxPathGlob.Matches(glob, path))).ToList();

    /// <summary>The source pull request named by the title pattern's <c>pr</c> group, if it has one.</summary>
    public int? SourcePullRequest(string title)
    {
        if (TitlePattern == null)
            return null;
        try
        {
            var group = Title.Match(title).Groups["pr"];
            return group.Success && int.TryParse(group.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0
                ? number : null;
        }
        catch (RegexMatchTimeoutException) { return null; }
    }

    private Regex Title => Patterns.GetOrAdd(TitlePattern!,
        pattern => new Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250)));

    // GraphQL names an app's bot without the [bot] suffix that REST uses, and search addresses it as app/<name>.
    public static bool SameLogin(string a, string b) =>
        string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);

    public static string Normalize(string login)
    {
        var value = login.Trim();
        if (value.StartsWith("app/", StringComparison.OrdinalIgnoreCase))
            value = value[4..];
        if (value.EndsWith("[bot]", StringComparison.OrdinalIgnoreCase))
            value = value[..^5];
        return value;
    }

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Any(char.IsControl))
            throw new ArgumentException("Every rule needs a name.");
        if (Action != null && !Actions.Contains(Action, StringComparer.Ordinal))
            throw new ArgumentException($"Rule '{Name}' has unknown action '{Action}'. Use {string.Join(" or ", Actions)}.");
        if (Channel != null)
        {
            if (Action != AutoReviewAction)
                throw new ArgumentException($"Rule '{Name}' watches a channel, so it needs action {AutoReviewAction}.");
            if (Authors is { Count: > 0 } || TitlePattern != null)
                throw new ArgumentException($"Rule '{Name}' matches a channel's requests, so it can't also have authors or a titlePattern.");
            Channel.Validate(Name);
        }
        else
        {
            if (Authors is not { Count: > 0 } || Authors.Any(a => string.IsNullOrWhiteSpace(a) || !Login.IsMatch(Normalize(a))))
                throw new ArgumentException($"Rule '{Name}' needs GitHub login authors.");
            if (string.IsNullOrWhiteSpace(TitlePattern) ||
                !(TitlePattern.StartsWith('^') || TitlePattern.StartsWith(@"\A", StringComparison.Ordinal)))
                throw new ArgumentException($"Rule '{Name}' needs a titlePattern anchored with ^.");
            try { _ = Title; }
            catch (ArgumentException ex)
            {
                throw new ArgumentException($"Rule '{Name}' has an invalid titlePattern: {ex.Message}", ex);
            }
        }
        if (Repositories is not { Count: > 0 })
            throw new ArgumentException($"Rule '{Name}' needs at least one owner/repo repository.");
        foreach (var repository in Repositories)
            InboxGitHubEndpoint.RepositoryParts(repository);
        if (EngagePaths is null || EngagePaths.Count > 0 && Action is not (null or AutoReviewAction))
            throw new ArgumentException($"Rule '{Name}' can use engagePaths only with action {AutoReviewAction}.");
        foreach (var glob in EngagePaths)
            InboxPathGlob.Validate(Name, glob);
        if (MirrorOf != null)
        {
            if (Action != IgnoreAction)
                throw new ArgumentException($"Rule '{Name}' can use mirrorOf only with action {IgnoreAction}.");
            MirrorOf.Validate(Name);
        }
    }
}
