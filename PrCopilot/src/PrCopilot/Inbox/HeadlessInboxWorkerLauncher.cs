// Licensed under the MIT License.

using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace PrCopilot.Inbox;

/// <summary>Runs auto review workers as hidden, non-interactive Copilot sessions the manager supervises.</summary>
internal sealed class HeadlessInboxWorkerLauncher(IReadOnlyList<string>? command = null, string? pluginDirectory = null)
    : IInboxAutoWorkerLauncher
{
    private static readonly char[] CommandShellMetacharacters = ['&', '|', '<', '>', '^', '%'];
    private readonly IReadOnlyList<string> _command = command ?? CopilotInboxWorkerLauncher.DefaultCommand;

    public InboxAutoWorkerStart Start(InboxEngagement engagement, InboxAutoReviewOptions options) =>
        Launch(CreateStartInfo(engagement, options, _command, pluginDirectory));

    public InboxAutoWorkerStart Resume(InboxEngagement engagement, InboxAutoReviewOptions options) =>
        Launch(CreateStartInfo(engagement, options, _command, pluginDirectory, resume: true));

    private InboxAutoWorkerStart Launch(ProcessStartInfo start)
    {
        var log = Path.Combine(start.WorkingDirectory, "worker.log");
        var writer = new StreamWriter(new FileStream(log, FileMode.Append, FileAccess.Write, FileShare.ReadWrite),
            new UTF8Encoding(false))
        { AutoFlush = true };
        var gate = new object();
        void Write(string? line)
        {
            if (line == null)
                return;
            lock (gate)
            {
                try { writer.WriteLine(line); }
                catch (ObjectDisposedException) { }
            }
        }

        var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) => Write(e.Data);
        process.ErrorDataReceived += (_, e) => Write(e.Data);
        process.Exited += (_, _) =>
        {
            process.WaitForExit();
            lock (gate)
                writer.Dispose();
        };
        try
        {
            if (!process.Start())
                throw new InvalidOperationException("The auto review worker did not start.");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            writer.Dispose();
            process.Dispose();
            throw new InvalidOperationException($"Could not start the auto review worker command '{_command[0]}': {ex.Message}", ex);
        }
        var processId = process.Id;
        DateTimeOffset startedAt;
        try { startedAt = new DateTimeOffset(process.StartTime).ToUniversalTime(); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { startedAt = DateTimeOffset.UtcNow; }
        // The MCP server's own stdio carries the manager's protocol, so the worker must never inherit or read it.
        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return new InboxAutoWorkerStart(processId, startedAt, log);
    }

    public bool IsRunning(int processId, DateTimeOffset startedAt)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited &&
                (new DateTimeOffset(process.StartTime).ToUniversalTime() - startedAt).Duration() < TimeSpan.FromSeconds(2);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    public void Stop(int processId, DateTimeOffset startedAt)
    {
        if (!IsRunning(processId, startedAt))
            return;
        try
        {
            using var process = Process.GetProcessById(processId);
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception) { }
    }

    internal static ProcessStartInfo CreateStartInfo(InboxEngagement engagement, InboxAutoReviewOptions options,
        IReadOnlyList<string> command, string? pluginDirectory, Func<string, bool>? usesCommandShell = null, bool resume = false)
    {
        if (command.Count == 0 || string.IsNullOrWhiteSpace(command[0]))
            throw new ArgumentException("The worker command must name an executable or script.", nameof(command));
        InboxHandoffFiles.ValidateEngagement(engagement);
        if (engagement.Mode != InboxEngagementMode.Auto)
            throw new ArgumentException("Only an auto review engagement runs headless.", nameof(engagement));
        var directory = Path.GetDirectoryName(engagement.HandoffPath)!;
        var shell = OperatingSystem.IsWindows() && (usesCommandShell ?? CopilotInboxWorkerLauncher.UsesCommandShell)(command[0]);
        // cmd.exe /c strips the first and last quote of the whole line when the command itself is quoted.
        if (shell && command[0].Any(char.IsWhiteSpace))
            throw new ArgumentException("A batch-file workerCommand path cannot contain spaces; put the script on PATH and name it instead.");
        var start = new ProcessStartInfo
        {
            FileName = shell ? "cmd.exe" : command[0],
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = directory
        };
        List<string> arguments = shell ? ["/d", "/c", .. command] : [.. command.Skip(1)];
        // A session that already has history continues it; one that never started gets the original bootstrap.
        var continuing = resume && File.Exists(Path.Combine(engagement.WorkerSessionFolder, "events.jsonl"));
        arguments.AddRange(["-p", continuing ? ResumePrompt(engagement) : Bootstrap(engagement), "--session-id", engagement.WorkerSessionId]);
        // The CLI rejects --name for a session that already has history.
        if (!continuing)
            arguments.AddRange(["--name", $"inbox-auto-{engagement.Id}"]);
        // Arguments after the configured command win over defaults a wrapper such as cop supplies, such as its --model.
        if (options.Model != null)
            arguments.AddRange(["--model", options.Model]);
        if (options.ReasoningEffort != null)
            arguments.AddRange(["--reasoning-effort", options.ReasoningEffort]);
        arguments.AddRange(
        [
            "--allow-all-tools", "--allow-all-paths", "--no-ask-user", "-s",
            "--usage-output-file", Path.Combine(directory, continuing
                ? $"usage-resume-{((engagement.Auto?.Resumes ?? 0) + 1).ToString(CultureInfo.InvariantCulture)}.json"
                : "usage.json")
        ]);
        if (options.MaxAiCredits is { } credits)
            arguments.AddRange(["--max-ai-credits", credits.ToString(CultureInfo.InvariantCulture)]);
        if (pluginDirectory != null)
            arguments.AddRange(["--plugin-dir", pluginDirectory]);
        foreach (var argument in arguments)
        {
            if (argument.Any(char.IsControl))
                throw new ArgumentException("Auto review worker arguments cannot contain control characters.");
            // cmd.exe acts on these outside quotes, so a batch-file worker command must never receive them.
            if (shell && argument.IndexOfAny(CommandShellMetacharacters) >= 0)
                throw new ArgumentException("A batch-file worker command cannot receive arguments containing & | < > ^ or %.");
            start.ArgumentList.Add(argument);
        }
        start.Environment["PR_COPILOT_INBOX_AUTO"] = "1";
        return start;
    }

    internal static string Bootstrap(InboxEngagement engagement) =>
        "FIRST invoke the gh-inbox skill in worker mode. This is an unattended AUTO REVIEW engagement and no user is present. " +
        $"Read the envelope `{engagement.EnvelopePath}` and the handoff `{engagement.HandoffPath}`, then follow the handoff exactly: " +
        "any NETWORK RESTRICTIONS it has before any network access, report active with gh_inbox_report, read the conversation with " +
        "gh_inbox_auto_context, follow the handoff's review workflow, and submit only through gh_inbox_submit_auto_review. " +
        "Never write to GitHub any other way. If you are blocked, report failed with the reason and stop.";

    internal static string ResumePrompt(InboxEngagement engagement) =>
        "Continue this unattended AUTO REVIEW from where you stopped. The inbox manager restarted and paused you; it is running " +
        $"again and no user is present. Re-read the handoff `{engagement.HandoffPath}` if you need it. Before touching your " +
        "repository copy, revalidate its ownership through your configured repository-access workflow; if another session " +
        "owns it, use a free copy instead. If you had not reported active yet, report it now with the next " +
        "sequence. Call gh_inbox_auto_context again before submitting, because the conversation may have changed, then submit " +
        "only through gh_inbox_submit_auto_review. Never write to GitHub any other way.";
}
