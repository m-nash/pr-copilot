// Licensed under the MIT License.

using System.ComponentModel;
using System.Diagnostics;

namespace PrCopilot.Inbox;

internal sealed class CopilotInboxWorkerLauncher : IInboxWorkerLauncher
{
    private static readonly char[] CommandShellMetacharacters = ['&', '|', '<', '>', '^', '%'];
    private readonly Func<ProcessStartInfo, Process?> _startProcess;
    private readonly IReadOnlyList<string> _command;

    public CopilotInboxWorkerLauncher(IReadOnlyList<string>? command = null) : this(Process.Start, command)
    {
    }

    internal CopilotInboxWorkerLauncher(Func<ProcessStartInfo, Process?> startProcess, IReadOnlyList<string>? command = null)
    {
        _startProcess = startProcess ?? throw new ArgumentNullException(nameof(startProcess));
        _command = command ?? DefaultCommand;
    }

    public static IReadOnlyList<string> DefaultCommand { get; } = ["copilot"];

    public async Task LaunchAsync(InboxEngagement engagement, CancellationToken cancellationToken)
    {
        var startInfo = CreateStartInfo(engagement, _command);
        cancellationToken.ThrowIfCancellationRequested();
        Process? started;
        try
        {
            started = _startProcess(startInfo);
        }
        catch (Win32Exception ex)
        {
            throw new InvalidOperationException("Could not start Windows Terminal. Ensure wt.exe and the interactive copilot CLI are installed.", ex);
        }
        using var process = started ?? throw new InvalidOperationException("Windows Terminal did not return a started process.");
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
            await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(cancellationToken));
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Windows Terminal worker launch failed with exit code {process.ExitCode}: {(await stderr).Trim()} {(await stdout).Trim()}".TrimEnd());
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) when (process.HasExited)
            {
            }
            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }
    }

    internal static ProcessStartInfo CreateStartInfo(InboxEngagement engagement, IReadOnlyList<string>? command = null,
        Func<string, bool>? usesCommandShell = null)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Inbox worker tabs currently require Windows Terminal on Windows.");
        command ??= DefaultCommand;
        if (command.Count == 0 || string.IsNullOrWhiteSpace(command[0]))
            throw new ArgumentException("The worker command must name an executable or script.", nameof(command));
        InboxHandoffFiles.ValidateEngagement(engagement);
        foreach (var path in new[]
        {
            engagement.ManagerSessionFolder, engagement.WorkerSessionFolder, engagement.ProfileDirectory,
            engagement.HandoffPath, engagement.EnvelopePath, engagement.ResultDirectory
        })
        {
            if (path.Contains(';'))
                throw new ArgumentException("Windows Terminal worker paths cannot contain semicolons.");
        }
        var name = $"inbox-{engagement.Id}";
        var directory = Path.GetDirectoryName(engagement.HandoffPath)!;
        var bootstrap = $"FIRST invoke the gh-inbox skill in worker/handoff mode, NOT manager mode. " +
            $"Read the explicit envelope \"{engagement.EnvelopePath}\" and handoff \"{engagement.HandoffPath}\". " +
            "Before any network access or delegation follow any verbatim NETWORK RESTRICTIONS in the handoff and forward them to subagents. " +
            "Report active using gh_inbox_report(envelopePath, reportJson) with the captured IDs/generation and next sequence before per-item work. " +
            "Then follow the handoff's required pr-review/repo-finder skills and exact-draft posting approval gates. " +
            "Do not start a manager or inherit its conversation. Missing skills/tools must remain visibly blocked.";
        var start = new ProcessStartInfo
        {
            FileName = "wt.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = directory
        };
        var shell = (usesCommandShell ?? UsesCommandShell)(command[0]);
        IEnumerable<string> launch = shell ? ["cmd.exe", "/d", "/c", .. command] : command;
        // The CLI rejects --name when --session-id resolves to a session that already has history, which every resumed worker does.
        IEnumerable<string> session = File.Exists(Path.Combine(engagement.WorkerSessionFolder, "events.jsonl"))
            ? ["--session-id", engagement.WorkerSessionId]
            : ["--session-id", engagement.WorkerSessionId, "--name", name];
        foreach (var argument in new[] { "-w", "0", "new-tab", "--title", name, "--" }.Concat(launch).Concat(session)
            .Concat(["-C", directory, "-i", bootstrap]))
        {
            // Windows Terminal parses semicolons as commands even when the argument was separately quoted.
            if (argument.Contains(';') || argument.Any(char.IsControl))
                throw new ArgumentException("Windows Terminal worker arguments cannot contain semicolons or control characters.");
            // cmd.exe acts on these outside quotes, so a batch-file worker command must never receive them.
            if (shell && argument.IndexOfAny(CommandShellMetacharacters) >= 0)
                throw new ArgumentException("A batch-file worker command cannot receive arguments containing & | < > ^ or %.");
            start.ArgumentList.Add(argument);
        }
        return start;
    }

    /// <summary>
    /// Windows Terminal starts a bare command the way CreateProcess does, which only appends .exe; a name
    /// that resolves only to a batch file (such as a personal copilot wrapper) has to run through cmd.exe.
    /// </summary>
    internal static bool UsesCommandShell(string command)
    {
        var extension = Path.GetExtension(command);
        if (extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase) || extension.Equals(".bat", StringComparison.OrdinalIgnoreCase))
            return true;
        if (extension.Length > 0)
            return false;
        return Find(command + ".exe") == null && (Find(command + ".cmd") ?? Find(command + ".bat")) != null;
    }

    private static string? Find(string file)
    {
        if (Path.IsPathRooted(file) || file.Contains(Path.DirectorySeparatorChar) || file.Contains(Path.AltDirectorySeparatorChar))
            return File.Exists(file) ? file : null;
        return (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(directory => Path.Combine(directory.Trim('"'), file))
            .FirstOrDefault(File.Exists);
    }
}
