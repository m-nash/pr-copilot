// Licensed under the MIT License.

using System.Buffers.Binary;
using PrCopilot.Inbox;
using PrCopilot.Services;
using PrCopilot.Tools;

namespace PrCopilot.Tests;

public class InboxInfrastructureTests
{
    [Fact]
    public async Task FramedProtocolRoundTripsUnicodeWithoutLineDelimiters()
    {
        using var stream = new MemoryStream();
        var request = new InboxRpcRequest { Operation = InboxRpcOperation.History, ItemId = "日本語\nitem" };
        await InboxPipeFrames.WriteAsync(stream, request, CancellationToken.None);
        stream.Position = 0;
        Assert.Equal(request, await InboxPipeFrames.ReadAsync<InboxRpcRequest>(stream, CancellationToken.None));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(InboxPipeFrames.MaximumBytes + 1)]
    public async Task RejectsInvalidFrameSizesBeforeAllocatingBody(int length)
    {
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, length);
        using var stream = new MemoryStream(header);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            InboxPipeFrames.ReadAsync<InboxRpcRequest>(stream, CancellationToken.None));
    }

    [Fact]
    public void InstallerExtractsBothExactSkillsWithoutChangingUnrelatedFiles()
    {
        using var workspace = new InboxTestWorkspace();
        var keep = Path.Combine(workspace.DirectoryPath, "keep.txt");
        File.WriteAllText(keep, "retain");
        var assembly = typeof(InboxFlowTools).Assembly;
        var paths = SkillInstaller.Install(assembly, workspace.DirectoryPath);
        Assert.Equal(2, paths.Count);
        foreach (var (name, resource) in new[]
        {
            ("pr-monitor", "PrCopilot.Skills.PrMonitor.md"),
            ("gh-inbox", "PrCopilot.Skills.GhInbox.md")
        })
        {
            using var source = assembly.GetManifestResourceStream(resource)!;
            using var memory = new MemoryStream();
            source.CopyTo(memory);
            Assert.Equal(memory.ToArray(), File.ReadAllBytes(Path.Combine(workspace.DirectoryPath, "skills", name, "SKILL.md")));
        }
        Assert.Equal("retain", File.ReadAllText(keep));
    }

    [Fact]
    public void QueryRejectsUnboundedOrNegativePageRequests()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new InboxQuery { Limit = 0 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new InboxQuery { Offset = -1 }.Validate());
        Assert.Throws<ArgumentException>(() => new InboxQuery { View = "hidden" }.Validate());
    }

    [Fact]
    public void LongManagerSessionHistoryRecommendsAFreshSession()
    {
        using var workspace = new InboxTestWorkspace();
        var session = Path.Combine(workspace.DirectoryPath, "session");
        Directory.CreateDirectory(session);
        Assert.Null(InboxRuntime.SessionHistoryWarning(session, 10));
        File.WriteAllText(Path.Combine(session, "events.jsonl"), new string('x', 11));
        Assert.Contains("fresh session", InboxRuntime.SessionHistoryWarning(session, 10));
    }

    [Fact]
    public void ClosedMentionWindowCanBeDisabledButNotNegative()
    {
        Assert.Null(new InboxOptions { ClosedMentionWindowDays = 0 }.ClosedMentionWindow);
        Assert.Equal(TimeSpan.FromDays(30), new InboxOptions().ClosedMentionWindow);
        Assert.Throws<ArgumentOutOfRangeException>(() => new InboxOptions { ClosedMentionWindowDays = -1 }.Validate());
    }

    [Fact]
    public void WorkerCommandDefaultsToCopilotAndRejectsUnsafeValues()
    {
        Assert.Equal(["copilot"], new InboxOptions().WorkerCommand);
        Assert.Equal(["cop"], InboxJson.Deserialize<InboxOptions>("""{"workerCommand":["cop"]}""").WorkerCommand);
        foreach (var bad in new List<string>[] { [], [""], ["cop;x"], ["cop", "a\nb"] })
            Assert.Throws<ArgumentException>(() => new InboxOptions { WorkerCommand = bad }.Validate());
    }

    [Fact]
    public void LocalCheckUsesOnlyItsSuppliedDirectory()
    {
        using var workspace = new InboxTestWorkspace();
        using var result = System.Text.Json.JsonDocument.Parse(InboxLocalCheck.RunInDirectory(workspace.DirectoryPath));
        Assert.Equal(1, result.RootElement.GetProperty("persistedItems").GetInt32());
        Assert.Equal(2, result.RootElement.GetProperty("installedSkills").GetArrayLength());
        Assert.False(string.IsNullOrEmpty(result.RootElement.GetProperty("sqliteVersion").GetString()));
        Assert.True(File.Exists(Path.Combine(workspace.DirectoryPath, "profile", "queue.db")));
    }
}
