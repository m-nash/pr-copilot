// Licensed under the MIT License.

using System.Diagnostics;

namespace PrCopilot.Inbox;

internal static class InboxDashboardLauncher
{
    public static async Task LaunchAsync(string profileDirectory, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("The inbox dashboard launcher currently requires Windows Terminal.");
        var executable = Path.Combine(AppContext.BaseDirectory, "PrCopilot.exe");
        if (!File.Exists(executable))
            throw new FileNotFoundException("Publish the application before launching its inbox dashboard.", executable);
        if (profileDirectory.Contains(';') || executable.Contains(';'))
            throw new ArgumentException("Windows Terminal command paths cannot contain semicolons.");

        var start = new ProcessStartInfo
        {
            FileName = "wt.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in new[] { "-w", "0", "new-tab", "--title", "GitHub Inbox", "--", executable, "--inbox-viewer", "--profile", profileDirectory })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Windows Terminal did not start.");
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(cancellationToken));
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Windows Terminal failed ({process.ExitCode}): {await stderr}");
    }
}
