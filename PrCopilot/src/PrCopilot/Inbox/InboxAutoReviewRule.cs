// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace PrCopilot.Inbox;

internal sealed record InboxAutoReviewRule
{
    private static readonly ConcurrentDictionary<string, Regex> Patterns = new(StringComparer.Ordinal);
    private static readonly Regex Login = new(@"\A[A-Za-z0-9][A-Za-z0-9-]{0,38}\z", RegexOptions.None, TimeSpan.FromSeconds(1));

    public required string Name { get; init; }
    public List<string> Authors { get; init; } = [];
    public required string TitlePattern { get; init; }
    public List<string> Repositories { get; init; } = [];

    public bool Matches(string repository, string author, string title) =>
        Repositories.Any(r => string.Equals(r, repository, StringComparison.OrdinalIgnoreCase)) &&
        Authors.Any(a => SameLogin(a, author)) && TitleMatches(title);

    public bool TitleMatches(string title)
    {
        try { return Title.IsMatch(title); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    private Regex Title => Patterns.GetOrAdd(TitlePattern,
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
            throw new ArgumentException("Every autoReview rule needs a name.");
        if (Authors is not { Count: > 0 } || Authors.Any(a => string.IsNullOrWhiteSpace(a) || !Login.IsMatch(Normalize(a))))
            throw new ArgumentException($"Auto review rule '{Name}' needs GitHub login authors.");
        if (string.IsNullOrWhiteSpace(TitlePattern) ||
            !(TitlePattern.StartsWith('^') || TitlePattern.StartsWith(@"\A", StringComparison.Ordinal)))
            throw new ArgumentException($"Auto review rule '{Name}' needs a titlePattern anchored with ^.");
        try { _ = Title; }
        catch (ArgumentException ex)
        {
            throw new ArgumentException($"Auto review rule '{Name}' has an invalid titlePattern: {ex.Message}", ex);
        }
        if (Repositories is not { Count: > 0 })
            throw new ArgumentException($"Auto review rule '{Name}' needs at least one owner/repo repository.");
        foreach (var repository in Repositories)
            InboxGitHubEndpoint.RepositoryParts(repository);
    }
}
