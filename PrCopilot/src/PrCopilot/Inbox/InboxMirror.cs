// Licensed under the MIT License.

namespace PrCopilot.Inbox;

/// <summary>Where an ignore rule's pull requests copy their files from: a folder in another repository.</summary>
internal sealed record InboxMirror
{
    public required string Repository { get; init; }
    public required string Path { get; init; }

    // A method, not a property, so serializing a rule back into options.json never writes it.
    public string Prefix() => Path.EndsWith('/') ? Path : Path + "/";

    public bool Contains(string path) => path.StartsWith(Prefix(), StringComparison.Ordinal);

    public void Validate(string rule)
    {
        InboxGitHubEndpoint.RepositoryParts(Repository);
        if (string.IsNullOrWhiteSpace(Path) || Path.StartsWith('/') || Path.Contains('\\') || Path.Any(char.IsControl) ||
            Path.TrimEnd('/').Split('/').Any(segment => segment is "" or "." or ".."))
            throw new ArgumentException($"Rule '{rule}' needs mirrorOf.path to be a folder in the repository, such as eng/common/.");
    }
}
