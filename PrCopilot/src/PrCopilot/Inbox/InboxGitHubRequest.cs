// Licensed under the MIT License.

using System.Collections.ObjectModel;
using System.Text.Json;

namespace PrCopilot.Inbox;

internal sealed class InboxGitHubRequest
{
    private InboxGitHubRequest(string host, string path, InboxGitHubQuery? query,
        Dictionary<string, object?> variables, Dictionary<string, string> headers)
    {
        Host = InboxGitHubEndpoint.ValidateHost(host);
        Path = path;
        Query = query;
        Variables = new ReadOnlyDictionary<string, object?>(variables);
        Headers = new ReadOnlyDictionary<string, string>(headers);
    }

    public string Host { get; }
    public string Path { get; }
    public InboxGitHubQuery? Query { get; }
    public IReadOnlyDictionary<string, object?> Variables { get; }
    public IReadOnlyDictionary<string, string> Headers { get; }
    public string? StandardInput => Query is { } query
        ? JsonSerializer.Serialize(new { query = InboxGitHubQueries.Document(query), variables = Variables })
        : null;

    public static InboxGitHubRequest Get(string host, string path, string? ifModifiedSince = null)
    {
        InboxGitHubEndpoint.ValidateReadPath(path);
        Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);
        if (ifModifiedSince != null)
        {
            if (!DateTimeOffset.TryParseExact(ifModifiedSince, "r", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out _))
                throw new ArgumentException("If-Modified-Since must be an HTTP date.", nameof(ifModifiedSince));
            headers.Add("If-Modified-Since", ifModifiedSince);
        }
        return new(host, path, null, [], headers);
    }

    public static InboxGitHubRequest Graph(string host, InboxGitHubQuery query, string repository, int number,
        string? after = null)
    {
        var parts = InboxGitHubEndpoint.RepositoryParts(repository);
        ArgumentOutOfRangeException.ThrowIfLessThan(number, 1);
        if (!Enum.IsDefined(query) || query == InboxGitHubQuery.ReviewCommentEdits)
            throw new ArgumentOutOfRangeException(nameof(query));
        if (after?.Length > 4096)
            throw new ArgumentException("The GraphQL cursor is too long.", nameof(after));
        Dictionary<string, object?> variables = new()
        {
            ["owner"] = parts[0],
            ["name"] = parts[1],
            ["number"] = number
        };
        if (query != InboxGitHubQuery.Subject)
            variables.Add("after", after);
        return new(host, "graphql", query, variables, []);
    }

    public static InboxGitHubRequest ReviewCommentEdits(string host, IEnumerable<string> ids)
    {
        var nodes = ids.ToArray();
        if (nodes.Length is < 1 or > 100 || nodes.Any(id => string.IsNullOrWhiteSpace(id) || id.Length > 1024) ||
            nodes.Distinct(StringComparer.Ordinal).Count() != nodes.Length)
            throw new ArgumentException("Review-comment reads require 1 to 100 distinct node IDs.", nameof(ids));
        return new(host, "graphql", InboxGitHubQuery.ReviewCommentEdits, new() { ["ids"] = nodes }, []);
    }
}
