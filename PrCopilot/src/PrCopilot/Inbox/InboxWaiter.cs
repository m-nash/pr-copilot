// Licensed under the MIT License.

using System.IO.Pipes;
using System.Text;

namespace PrCopilot.Inbox;

/// <summary>
/// The background waiter the manager runs as an async shell (<c>PrCopilot --inbox-wait</c>). It blocks until the
/// inbox manager has work the manager has not received, so the manager's model is woken by the shell's completion
/// notification instead of polling.
/// </summary>
internal static class InboxWaiter
{
    public const int WorkReady = 0;
    public const int NoManager = 2;
    public const int ConnectionLost = 3;
    public const int TooManyWaiters = 4;

    public static async Task<int> RunAsync(string profileDirectory, TextWriter output, CancellationToken cancellationToken,
        int connectTimeoutMilliseconds = 5000)
    {
        await using var pipe = new NamedPipeClientStream(".", InboxPaths.WaitPipeName(profileDirectory), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(connectTimeoutMilliseconds, cancellationToken);
        }
        catch (TimeoutException)
        {
            await output.WriteLineAsync("gh-inbox: no inbox manager is running for this profile. Call gh_inbox_start to resume monitoring.");
            return NoManager;
        }

        InboxWaitResult result;
        try
        {
            await InboxPipeFrames.WriteAsync(pipe, new InboxWaitRequest(), cancellationToken);
            result = await InboxPipeFrames.ReadAsync<InboxWaitResult>(pipe, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            await output.WriteLineAsync("gh-inbox: lost the connection to the inbox manager; its Copilot session or MCP server ended. " +
                "Call gh_inbox_start to resume monitoring.");
            return ConnectionLost;
        }

        if (result.Error != null)
        {
            await output.WriteLineAsync($"gh-inbox: {result.Error}");
            return TooManyWaiters;
        }
        if (!result.IsRunning)
        {
            await output.WriteLineAsync("gh-inbox: monitoring stopped. Call gh_inbox_next_step.");
            return WorkReady;
        }
        List<string> reasons = [];
        if (result.Triage > 0)
            reasons.Add($"{result.Triage} to triage");
        if (result.NewAttention > 0)
            reasons.Add($"{result.NewAttention} newly ready");
        if (result.Engagements > 0)
            reasons.Add($"{result.Engagements} engagement update(s)");
        if (result.PollFailing)
            reasons.Add("GitHub polling keeps failing");
        if (result.ChannelChecks > 0)
            reasons.Add($"{result.ChannelChecks} review channel(s) to check");
        if (result.TeamsWrites > 0)
            reasons.Add($"{result.TeamsWrites} Teams update(s) to send");
        await output.WriteLineAsync(
            $"gh-inbox: {(reasons.Count > 0 ? string.Join(", ", reasons) : "the queue changed")}. Call gh_inbox_next_step.");
        return WorkReady;
    }

    /// <summary>A PowerShell command line that runs the waiter with the given server executable.</summary>
    public static string PowerShellCommand(string executablePath, string profileDirectory) =>
        $"& {SingleQuoted(executablePath)} --inbox-wait --profile {SingleQuoted(profileDirectory)}";

    // PowerShell treats typographic single quotes like ASCII ones, so all of them are doubled inside the literal.
    private static string SingleQuoted(string value)
    {
        var builder = new StringBuilder("'");
        foreach (var c in value)
        {
            builder.Append(c);
            if (c is '\'' or '\u2018' or '\u2019' or '\u201A' or '\u201B')
                builder.Append(c);
        }
        return builder.Append('\'').ToString();
    }
}
