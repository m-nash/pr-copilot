// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal static class InboxPaths
{
    public static string Root => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".copilot", "gh-inbox");

    public static string Profile(InboxAccount account)
    {
        if (Uri.CheckHostName(account.Host) == UriHostNameType.Unknown ||
            string.IsNullOrWhiteSpace(account.Id) || !account.Id.All(char.IsAsciiDigit))
            throw new ArgumentException("A valid GitHub host and numeric account ID are required.");
        return Path.Combine(Root, account.Host.ToLowerInvariant(), account.Id);
    }

    public static string PipeName(string profileDirectory) =>
        "pr-copilot-inbox-" + InboxJson.Hash(Path.GetFullPath(profileDirectory).ToUpperInvariant())[..32];

    // No longer than PipeName: on macOS pipe names become socket paths, which have a short length limit.
    public static string WaitPipeName(string profileDirectory) =>
        "pr-copilot-inbox-wait-" + InboxJson.Hash(Path.GetFullPath(profileDirectory).ToUpperInvariant())[..24];

    public static string AutoPipeName(string profileDirectory) =>
        "pr-copilot-inbox-auto-" + InboxJson.Hash(Path.GetFullPath(profileDirectory).ToUpperInvariant())[..24];

    public static string ValidateProfile(string profileDirectory)
    {
        var full = Path.GetFullPath(profileDirectory);
        var root = Path.GetFullPath(Root) + Path.DirectorySeparatorChar;
        if (!Path.IsPathFullyQualified(profileDirectory) || !full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The profile must be inside the current user's gh-inbox directory.");
        return full;
    }

    public static string ValidateSession(string sessionFolder)
    {
        var full = Path.GetFullPath(sessionFolder);
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".copilot", "session-state")
            + Path.DirectorySeparatorChar;
        if (!Path.IsPathFullyQualified(sessionFolder) || !full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParse(Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar)), out _))
            throw new ArgumentException("Use the current Copilot session-state UUID directory.");
        return full;
    }
}
