// Licensed under the MIT License.

using System.ComponentModel;
using System.Diagnostics;
using PrCopilot.Inbox;

namespace PrCopilot.Tests;

public class InboxLauncherTests
{
    [Fact]
    public void ExplicitIsolatedSessionAndNormalPermissionsUseOnlyArgumentList()
    {
        using var workspace = new InboxTestWorkspace();
        var engagement = InboxHandoffTests.Reserve(workspace);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Throws<PlatformNotSupportedException>(() => CopilotInboxWorkerLauncher.CreateStartInfo(engagement));
            return;
        }
        var start = CopilotInboxWorkerLauncher.CreateStartInfo(engagement);
        var arguments = start.ArgumentList.ToList();
        Assert.Equal("wt.exe", start.FileName);
        Assert.False(start.UseShellExecute);
        Assert.True(start.RedirectStandardOutput);
        Assert.True(start.RedirectStandardError);
        Assert.Equal("", start.Arguments);
        Assert.Equal(["-w", "0", "new-tab", "--title"], arguments.Take(4));
        Assert.Equal("--", arguments[5]);
        Assert.Equal("copilot", arguments[6]);
        Assert.Equal(engagement.WorkerSessionId, arguments[arguments.IndexOf("--session-id") + 1]);
        Assert.Equal($"inbox-{engagement.Id}", arguments[arguments.IndexOf("--name") + 1]);
        Assert.Equal(Path.GetDirectoryName(engagement.HandoffPath), arguments[arguments.IndexOf("-C") + 1]);
        Assert.Equal(Path.GetDirectoryName(engagement.HandoffPath), start.WorkingDirectory);
        foreach (var prohibited in new[] { "--allow-all", "--no-ask-user", "--continue", "--resume", "-p", "--prompt", "cmd.exe", "powershell.exe" })
            Assert.DoesNotContain(prohibited, arguments);
        Assert.DoesNotContain(arguments, argument => argument.Contains(';'));
    }

    [Fact]
    public void BootstrapStartsWorkerSkillAndCarriesOnlyExplicitHandoffReferences()
    {
        using var workspace = new InboxTestWorkspace();
        var engagement = InboxHandoffTests.Reserve(workspace) with
        {
            UserInstructions = "INJECTED TITLE \"; new-tab -- cmd.exe /c echo broken & $(bad)"
        };
        if (!OperatingSystem.IsWindows())
        {
            Assert.Throws<PlatformNotSupportedException>(() => CopilotInboxWorkerLauncher.CreateStartInfo(engagement));
            return;
        }
        var start = CopilotInboxWorkerLauncher.CreateStartInfo(engagement);
        var bootstrap = start.ArgumentList[^1];
        Assert.StartsWith("FIRST invoke the gh-inbox skill in worker/handoff mode, NOT manager mode.", bootstrap);
        Assert.Contains(engagement.EnvelopePath, bootstrap);
        Assert.Contains(engagement.HandoffPath, bootstrap);
        Assert.Contains("verbatim NETWORK RESTRICTIONS", bootstrap);
        Assert.Contains("forward them to subagents", bootstrap);
        Assert.Contains("gh_inbox_report(envelopePath, reportJson)", bootstrap);
        Assert.Contains("captured IDs/generation and next sequence before per-item work", bootstrap);
        Assert.Contains("review workflow", bootstrap);
        Assert.DoesNotContain("pr-review", bootstrap);
        Assert.DoesNotContain("repo-finder", bootstrap);
        Assert.Contains("exact-draft posting approval gates", bootstrap);
        Assert.DoesNotContain("INJECTED TITLE", string.Join(" ", start.ArgumentList));
        Assert.DoesNotContain('\n', bootstrap);
        Assert.DoesNotContain(';', bootstrap);
    }

    [Theory]
    [InlineData("semi;colon")]
    [InlineData("literal; new-tab -- cmd")]
    public void WindowsTerminalSeparatorsInAnyReservedPathAreRejected(string component)
    {
        using var workspace = new InboxTestWorkspace();
        var engagement = InboxHandoffTests.Reserve(workspace, sessionsName: component);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Throws<PlatformNotSupportedException>(() => CopilotInboxWorkerLauncher.CreateStartInfo(engagement));
            return;
        }
        Assert.Throws<ArgumentException>(() => CopilotInboxWorkerLauncher.CreateStartInfo(engagement));
        var profile = InboxHandoffTests.Reserve(workspace) with { ProfileDirectory = Path.Combine(workspace.DirectoryPath, component) };
        Assert.Throws<ArgumentException>(() => CopilotInboxWorkerLauncher.CreateStartInfo(profile));
    }

    [Theory]
    [InlineData("bad\"quote")]
    [InlineData("pipe|path")]
    [InlineData("new\nline")]
    [InlineData("tab\tpath")]
    [InlineData("bad<path")]
    [InlineData("trailing.")]
    [InlineData("trailing ")]
    [InlineData("CON")]
    [InlineData("nul")]
    [InlineData("COM1.txt")]
    [InlineData("LPT9")]
    public void UnsafeWindowsPathComponentsNeverBecomeArguments(string component)
    {
        using var workspace = new InboxTestWorkspace();
        if (!OperatingSystem.IsWindows())
            return;
        Assert.Throws<ArgumentException>(() => InboxHandoffTests.Reserve(workspace, sessionsName: component));
    }

    [Fact]
    public void ConfiguredWorkerCommandAndArgumentsPrecedeTheEngagementArguments()
    {
        using var workspace = new InboxTestWorkspace();
        var engagement = InboxHandoffTests.Reserve(workspace);
        if (!OperatingSystem.IsWindows())
            return;
        var arguments = CopilotInboxWorkerLauncher.CreateStartInfo(engagement,
            ["copilot", "--allow-all-tools", "--model", "claude-opus-5.5"], _ => false).ArgumentList.ToList();
        Assert.Equal(["copilot", "--allow-all-tools", "--model", "claude-opus-5.5", "--session-id"],
            arguments.Skip(arguments.IndexOf("--") + 1).Take(5));
        Assert.DoesNotContain("cmd.exe", arguments);
    }

    [Fact]
    public void BatchFileWorkerCommandRunsThroughCommandShellWithoutShellMetacharacters()
    {
        using var workspace = new InboxTestWorkspace();
        var engagement = InboxHandoffTests.Reserve(workspace, sessionsName: "sessions");
        if (!OperatingSystem.IsWindows())
            return;
        var arguments = CopilotInboxWorkerLauncher.CreateStartInfo(engagement, ["cop"], _ => true).ArgumentList.ToList();
        Assert.Equal(["cmd.exe", "/d", "/c", "cop", "--session-id"], arguments.Skip(arguments.IndexOf("--") + 1).Take(5));
        Assert.StartsWith("FIRST invoke the gh-inbox skill", arguments[^1]);
        Assert.Throws<ArgumentException>(() => CopilotInboxWorkerLauncher.CreateStartInfo(engagement, ["cop", "--flag=a&b"], _ => true));
        Assert.Throws<ArgumentException>(() => CopilotInboxWorkerLauncher.CreateStartInfo(InboxHandoffTests.Reserve(workspace), ["cop"], _ => true));
        Assert.Contains("a&b", CopilotInboxWorkerLauncher.CreateStartInfo(engagement, ["copilot", "a&b"], _ => false).ArgumentList);
    }

    [Fact]
    public void ResumingAnExistingWorkerSessionOmitsNameWhichTheCliRejects()
    {
        using var workspace = new InboxTestWorkspace();
        var engagement = InboxHandoffTests.Reserve(workspace);
        if (!OperatingSystem.IsWindows())
            return;
        var name = $"inbox-{engagement.Id}";
        var fresh = CopilotInboxWorkerLauncher.CreateStartInfo(engagement, usesCommandShell: _ => false).ArgumentList.ToList();
        Assert.Equal(name, fresh[fresh.IndexOf("--name") + 1]);
        Directory.CreateDirectory(engagement.WorkerSessionFolder);
        File.WriteAllText(Path.Combine(engagement.WorkerSessionFolder, "events.jsonl"), "{}\n");
        var resumed = CopilotInboxWorkerLauncher.CreateStartInfo(engagement, usesCommandShell: _ => false).ArgumentList.ToList();
        Assert.DoesNotContain("--name", resumed);
        Assert.Equal(engagement.WorkerSessionId, resumed[resumed.IndexOf("--session-id") + 1]);
        Assert.Equal(name, resumed[resumed.IndexOf("--title") + 1]);
        Assert.StartsWith("FIRST invoke the gh-inbox skill", resumed[^1]);
    }

    [Fact]
    public void BareCommandsUseTheShellOnlyWhenNoExecutableExists()
    {
        using var workspace = new InboxTestWorkspace();
        var wrapper = Path.Combine(workspace.DirectoryPath, "wrapper");
        File.WriteAllText(wrapper + ".cmd", "@echo off");
        var tool = Path.Combine(workspace.DirectoryPath, "tool");
        File.WriteAllText(tool + ".cmd", "@echo off");
        File.WriteAllText(tool + ".exe", "");
        Assert.True(CopilotInboxWorkerLauncher.UsesCommandShell(wrapper));
        Assert.False(CopilotInboxWorkerLauncher.UsesCommandShell(tool));
        Assert.True(CopilotInboxWorkerLauncher.UsesCommandShell(tool + ".cmd"));
        Assert.False(CopilotInboxWorkerLauncher.UsesCommandShell(tool + ".exe"));
        Assert.False(CopilotInboxWorkerLauncher.UsesCommandShell(Path.Combine(workspace.DirectoryPath, "missing")));
    }

    [Fact]
    public async Task CancellationBeforeLaunchNeverStartsAProcess()
    {
        using var workspace = new InboxTestWorkspace();
        var called = false;
        var launcher = new CopilotInboxWorkerLauncher(_ => { called = true; return null; });
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        if (OperatingSystem.IsWindows())
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => launcher.LaunchAsync(InboxHandoffTests.Reserve(workspace), cancellation.Token));
        else
            await Assert.ThrowsAsync<PlatformNotSupportedException>(() => launcher.LaunchAsync(InboxHandoffTests.Reserve(workspace), cancellation.Token));
        Assert.False(called);
    }

    [Fact]
    public async Task MissingProcessAndMissingExecutableAreVisibleLaunchFailures()
    {
        using var workspace = new InboxTestWorkspace();
        var engagement = InboxHandoffTests.Reserve(workspace);
        var launcher = new CopilotInboxWorkerLauncher(_ => null);
        if (!OperatingSystem.IsWindows())
        {
            await Assert.ThrowsAsync<PlatformNotSupportedException>(() => launcher.LaunchAsync(engagement, CancellationToken.None));
            return;
        }
        Assert.Contains("did not return", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            launcher.LaunchAsync(engagement, CancellationToken.None))).Message);
        launcher = new CopilotInboxWorkerLauncher(_ => throw new Win32Exception(2));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => launcher.LaunchAsync(engagement, CancellationToken.None));
        Assert.Contains("Ensure wt.exe", error.Message);
        Assert.IsType<Win32Exception>(error.InnerException);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(23)]
    public async Task WaitsForTerminalExitWithoutTreatingSuccessAsWorkerAcknowledgment(int exitCode)
    {
        using var workspace = new InboxTestWorkspace();
        var engagement = InboxHandoffTests.Reserve(workspace);
        if (!OperatingSystem.IsWindows())
            return;
        var launcher = new CopilotInboxWorkerLauncher(_ => StartFake(workspace, "cmd.exe",
            ["/d", "/c", $"echo simulated-output & echo simulated-error 1>&2 & exit /b {exitCode}"]));
        if (exitCode == 0)
            await launcher.LaunchAsync(engagement, CancellationToken.None);
        else
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => launcher.LaunchAsync(engagement, CancellationToken.None));
            Assert.Contains("exit code 23", error.Message);
            Assert.Contains("simulated-error", error.Message);
        }
        Assert.Equal(InboxWorkerStatus.Launching, engagement.Status);
        Assert.Equal(0, engagement.LastSequence);
    }

    [Fact]
    public async Task CancellationStopsOnlyTheStartedFakeProcess()
    {
        using var workspace = new InboxTestWorkspace();
        if (!OperatingSystem.IsWindows())
            return;
        var processId = 0;
        var launcher = new CopilotInboxWorkerLauncher(_ =>
        {
            var process = StartFake(workspace, Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
                ["-NoLogo", "-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 60"]);
            processId = process.Id;
            return process;
        });
        using var cancellation = new CancellationTokenSource();
        var launch = launcher.LaunchAsync(InboxHandoffTests.Reserve(workspace), cancellation.Token);
        Assert.True(processId > 0);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => launch);
        Assert.Throws<ArgumentException>(() => Process.GetProcessById(processId));
    }

    private static Process StartFake(InboxTestWorkspace workspace, string executable, IEnumerable<string> arguments)
    {
        var start = new ProcessStartInfo
        {
            FileName = executable, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = workspace.DirectoryPath
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new InvalidOperationException("The isolated test process did not start.");
    }
}
