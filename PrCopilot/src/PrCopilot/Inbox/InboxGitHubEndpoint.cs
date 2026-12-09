// Licensed under the MIT License.

using System.Globalization;
using System.Text.RegularExpressions;

namespace PrCopilot.Inbox;

internal static class InboxGitHubEndpoint
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    public static string ValidateHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host) || host != host.Trim() ||
            Uri.CheckHostName(host) != UriHostNameType.Dns || host.Contains(':') ||
            host.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '.' && c != '-') ||
            host.StartsWith('.') || host.EndsWith('.'))
            throw new ArgumentException("Use a GitHub hostname without a scheme, port, path, or credentials.", nameof(host));
        return host.ToLowerInvariant();
    }

    public static void ValidateAccount(InboxAccount account)
    {
        ValidateHost(account.Host);
        if (!long.TryParse(account.Id, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0 ||
            !Regex.IsMatch(account.Login, @"\A[A-Za-z0-9][A-Za-z0-9_-]{0,99}\z", RegexOptions.None, RegexTimeout))
            throw new ArgumentException("A positive numeric account ID and a valid GitHub login are required.", nameof(account));
    }

    public static string[] RepositoryParts(string repository)
    {
        if (string.IsNullOrEmpty(repository) ||
            !Regex.IsMatch(repository, @"\A[A-Za-z0-9][A-Za-z0-9_-]*/[A-Za-z0-9_.-]+\z", RegexOptions.None, RegexTimeout))
            throw new ArgumentException("A repository must be an owner/name pair.", nameof(repository));
        var parts = repository.Split('/');
        if (parts[1] is "." or "..")
            throw new ArgumentException("Invalid repository name.", nameof(repository));
        return parts;
    }

    public static string ApiRoot(string host)
    {
        host = ValidateHost(host);
        if (host == "github.com")
            return "https://api.github.com";
        return host.EndsWith(".ghe.com", StringComparison.Ordinal)
            ? $"https://api.{host}"
            : $"https://{host}/api/v3";
    }

    public static void ValidateReadPath(string path)
    {
        // "/repositories/{id}/pulls/{n}/comments" is GitHub's alternate, equivalent form of the
        // owner/repo comments endpoint — its own pagination Link headers can return it (see
        // EndpointsMatch) — so the allowlist must accept it too, or the follow-up page request
        // the same pagination logic builds would be rejected here.
        if (!Regex.IsMatch(path,
            @"\A/(?:user(?:/teams)?|notifications|orgs/[A-Za-z0-9][A-Za-z0-9-]*/teams/[A-Za-z0-9][A-Za-z0-9_.-]*|(?:repos/[A-Za-z0-9][A-Za-z0-9_-]*/[A-Za-z0-9_.-]+|repositories/[1-9][0-9]*)/pulls/[1-9][0-9]*/comments)(?:\?[^#\s\\]*)?\z",
            RegexOptions.None, RegexTimeout))
            throw new ArgumentException("The inbox transport only accepts its read-only API endpoints.", nameof(path));
        if (path.Any(char.IsControl))
            throw new ArgumentException("An API path cannot contain control characters.", nameof(path));
    }

    public static string ApiPath(string host, string url)
    {
        var root = new Uri(ApiRoot(host) + "/");
        var uri = SafeUri(url);
        if (!string.Equals(uri.Host, root.Host, StringComparison.OrdinalIgnoreCase) ||
            uri.Port != root.Port || !uri.AbsolutePath.StartsWith(root.AbsolutePath, StringComparison.Ordinal))
            throw new InboxGitHubException("GitHub supplied an API URL outside the selected host and API root.");
        return "/" + uri.AbsolutePath[root.AbsolutePath.Length..] + uri.Query;
    }

    public static void ValidateWebUrl(string host, string url, string repository, int number, bool isPullRequest)
    {
        var uri = SafeUri(url);
        var expected = $"/{repository}/{(isPullRequest ? "pull" : "issues")}/{number.ToString(CultureInfo.InvariantCulture)}";
        if (!string.Equals(uri.Host, ValidateHost(host), StringComparison.OrdinalIgnoreCase) ||
            uri.Port != 443 || !uri.AbsolutePath.Equals(expected, StringComparison.OrdinalIgnoreCase) || uri.Query.Length != 0)
            throw new InboxGitHubException("GitHub supplied a subject URL inconsistent with its repository and host.");
    }

    public static void ValidateContentUrl(string host, string url, string repository, int number, bool isPullRequest)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            throw new InboxGitHubException("GitHub supplied an invalid conversation URL.");
        ValidateWebUrl(host, uri.GetLeftPart(UriPartial.Path), repository, number, isPullRequest);
        if (uri.Query.Length != 0 || uri.UserInfo.Length != 0 || uri.Scheme != Uri.UriSchemeHttps)
            throw new InboxGitHubException("GitHub supplied an invalid conversation URL.");
    }

    public static Dictionary<string, string> Query(string path)
    {
        Dictionary<string, string> result = new(StringComparer.Ordinal);
        var split = path.IndexOf('?');
        if (split < 0)
            return result;
        foreach (var pair in path[(split + 1)..].Split('&'))
        {
            var equals = pair.IndexOf('=');
            if (equals <= 0)
                throw new InboxGitHubException("Malformed GitHub pagination query.");
            var key = Uri.UnescapeDataString(pair[..equals]);
            var value = Uri.UnescapeDataString(pair[(equals + 1)..]);
            if (!result.TryAdd(key, value) || key.Any(char.IsControl) || value.Any(char.IsControl))
                throw new InboxGitHubException("Duplicate or invalid GitHub pagination parameters.");
        }
        return result;
    }

    public static string? NextPage(InboxGitHubResponse response, string host, string currentPath)
    {
        var link = response.Header("Link");
        if (link == null)
            return null;
        if (link.Length > 32768)
            throw new InboxGitHubException("GitHub pagination headers exceed the supported size.");
        string? next = null;
        foreach (var part in link.Split(','))
        {
            var match = Regex.Match(part.Trim(), """\A<([^>]+)>;\s*rel="([^"]+)"(?:;.*)?\z""",
                RegexOptions.None, RegexTimeout);
            if (!match.Success)
                throw new InboxGitHubException("Malformed GitHub Link header.");
            if (!match.Groups[2].Value.Split(' ').Contains("next", StringComparer.Ordinal))
                continue;
            if (next != null)
                throw new InboxGitHubException("GitHub returned multiple next-page links.");
            next = ApiPath(host, match.Groups[1].Value);
            ValidatePage(currentPath, next);
        }
        return next;
    }

    private static readonly Regex RepoPrefixPattern = new(@"\A/repos/[^/]+/[^/]+", RegexOptions.None, RegexTimeout);
    private static readonly Regex RepositoryIdPrefixPattern = new(@"\A/repositories/[0-9]+", RegexOptions.None, RegexTimeout);

    public static void ValidatePage(string firstPath, string candidatePath)
    {
        if (!EndpointsMatch(firstPath.Split('?')[0], candidatePath.Split('?')[0]))
            throw new InboxGitHubException("A GitHub pagination link changed the API endpoint.");
        var expected = Query(firstPath);
        var candidate = Query(candidatePath);
        var oldPage = PageNumber(expected);
        var newPage = PageNumber(candidate);
        expected.Remove("page");
        candidate.Remove("page");
        if (newPage <= oldPage || expected.Count != candidate.Count ||
            expected.Any(pair => !candidate.TryGetValue(pair.Key, out var value) || value != pair.Value))
            throw new InboxGitHubException("A GitHub pagination link changed filters or did not advance.");
    }

    private static bool EndpointsMatch(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.Ordinal))
            return true;
        // GitHub's REST pagination sometimes rewrites "/repos/{owner}/{repo}/..." as the
        // equivalent "/repositories/{id}/..." form for the exact same resource within the
        // same paginated request; accept that substitution only when the remaining suffix
        // (e.g. "/pulls/42/comments") is identical, so a link to a different repository or
        // endpoint still fails validation.
        return RepositoryIdEquivalent(a, b) || RepositoryIdEquivalent(b, a);
    }

    private static bool RepositoryIdEquivalent(string repoForm, string idForm)
    {
        var repoMatch = RepoPrefixPattern.Match(repoForm);
        var idMatch = RepositoryIdPrefixPattern.Match(idForm);
        return repoMatch.Success && idMatch.Success &&
            string.Equals(repoForm[repoMatch.Length..], idForm[idMatch.Length..], StringComparison.Ordinal);
    }

    public static int SubjectNumber(string host, InboxNotification notification)
    {
        RepositoryParts(notification.Repository);
        var kind = notification.SubjectType switch
        {
            "PullRequest" => "pulls",
            "Issue" => "issues",
            _ => throw new ArgumentException("Only pull requests and issues are supported.", nameof(notification))
        };
        var prefix = $"/repos/{notification.Repository}/{kind}/";
        var path = ApiPath(host, notification.SubjectApiUrl);
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !int.TryParse(path[prefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var number) ||
            number < 1)
            throw new InboxGitHubException("A notification subject URL does not match its repository and subject type.");
        return number;
    }

    private static int PageNumber(Dictionary<string, string> parameters)
    {
        if (!parameters.TryGetValue("page", out var value))
            return 1;
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var page) || page < 1)
            throw new InboxGitHubException("Invalid GitHub pagination page number.");
        return page;
    }

    private static Uri SafeUri(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 ||
            url.Any(char.IsControl) || url.Contains('\\') || url.Split('?', 2)[0].Contains('%') ||
            Regex.IsMatch(url, @"/\.{1,2}(?:/|\?|$)", RegexOptions.None, RegexTimeout))
            throw new InboxGitHubException("GitHub supplied an unsafe URL.");
        return uri;
    }
}
