// Licensed under the MIT License.

using System.Diagnostics;
using System.Text;
using PrCopilot.Inbox;

namespace PrCopilot.Tests;

public class InboxHandoffValidationTests
{
    [Fact]
    public async Task MismatchedItemIdentityVersionAndGenerationAreRejectedBeforeWriting()
    {
        using var workspace = new InboxTestWorkspace();
        var item = InboxHandoffTests.Item();
        var engagement = InboxHandoffTests.Reserve(workspace, item);
        foreach (var changed in new[]
        {
            item with { Id = "different" }, item with { Version = item.Version + 1 }, item with { Generation = item.Generation + 1 }
        })
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                InboxHandoffFiles.WriteAsync(engagement, changed, InboxHandoffTests.Account, [], CancellationToken.None));
        Assert.False(Directory.Exists(engagement.ManagerSessionFolder));
    }

    [Fact]
    public async Task OutsideAndTraversingReservedPathsAreRejectedForWritesAndReads()
    {
        using var workspace = new InboxTestWorkspace();
        var item = InboxHandoffTests.Item();
        var engagement = InboxHandoffTests.Reserve(workspace, item);
        var outside = Path.Combine(workspace.DirectoryPath, "outside");
        foreach (var changed in new[]
        {
            engagement with { HandoffPath = Path.Combine(outside, "handoff.md") },
            engagement with { EnvelopePath = Path.Combine(outside, "envelope.json") },
            engagement with { WorkerSessionFolder = outside },
            engagement with { ResultDirectory = outside },
            engagement with { WorkerSessionId = "../worker" },
            engagement with { Id = "../engagement" }
        })
        {
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                InboxHandoffFiles.WriteAsync(changed, item, InboxHandoffTests.Account, [], CancellationToken.None));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                InboxHandoffFiles.PersistReportAsync(changed, InboxHandoffTests.Report(engagement), CancellationToken.None));
            Assert.Throws<InvalidDataException>(() => InboxHandoffFiles.ReadReports(changed, 0));
        }
        var traversal = engagement with { ResultDirectory = Path.Combine(engagement.ResultDirectory, "..", engagement.Id) };
        await Assert.ThrowsAsync<ArgumentException>(() =>
            InboxHandoffFiles.PersistReportAsync(traversal, InboxHandoffTests.Report(engagement), CancellationToken.None));
        Assert.False(Directory.Exists(outside));
    }

    [Fact]
    public async Task WrongReportIdentityGenerationAndUnknownStatusCannotPersist()
    {
        using var workspace = new InboxTestWorkspace();
        var engagement = InboxHandoffTests.Reserve(workspace);
        var report = InboxHandoffTests.Report(engagement);
        foreach (var invalid in new[]
        {
            report with { EngagementId = Guid.NewGuid().ToString("D") },
            report with { WorkerSessionId = Guid.NewGuid().ToString("D") },
            report with { SignalGeneration = report.SignalGeneration + 1 },
            report with { SignalGeneration = -1 },
            report with { Status = (InboxWorkerStatus)999 }
        })
            await Assert.ThrowsAsync<InvalidDataException>(() => InboxHandoffFiles.PersistReportAsync(engagement, invalid, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            InboxHandoffFiles.PersistReportAsync(engagement, report with { Status = InboxWorkerStatus.Launching }, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            InboxHandoffFiles.PersistReportAsync(engagement, report with { Sequence = 0 }, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            InboxHandoffFiles.PersistReportAsync(engagement, report with { SchemaVersion = 2 }, CancellationToken.None));
        Assert.False(Directory.Exists(engagement.WorkerSessionFolder));
    }

    [Fact]
    public async Task NullArtifactListsAndEmptySummariesAreInvalidReports()
    {
        using var workspace = new InboxTestWorkspace();
        var engagement = InboxHandoffTests.Reserve(workspace);
        var report = InboxHandoffTests.Report(engagement);
        var nullArtifacts = InboxJson.Deserialize<InboxWorkerReport>(InboxJson.Serialize(report).Replace("\"artifacts\":[]", "\"artifacts\":null"));
        await Assert.ThrowsAsync<InvalidDataException>(() => InboxHandoffFiles.PersistReportAsync(engagement, nullArtifacts, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            InboxHandoffFiles.PersistReportAsync(engagement, report with { Summary = " " }, CancellationToken.None));
    }

    [Fact]
    public async Task CorruptAlreadyAcknowledgedReportIsNotSilentlySkipped()
    {
        using var workspace = new InboxTestWorkspace();
        var engagement = InboxHandoffTests.Reserve(workspace);
        var path = await InboxHandoffFiles.PersistReportAsync(engagement, InboxHandoffTests.Report(engagement), CancellationToken.None);
        await File.WriteAllTextAsync(path, "{ invalid", new UTF8Encoding(false));
        var error = Assert.Throws<InvalidDataException>(() => InboxHandoffFiles.ReadReports(engagement, 99));
        Assert.Contains(path, error.Message);
        Assert.Contains("invalid InboxWorkerReport JSON", error.Message);
    }

    [Theory]
    [InlineData("1.json")]
    [InlineData("00000000000000000000.json")]
    [InlineData("00000000000000000001.JSON")]
    [InlineData("99999999999999999999.json")]
    [InlineData("unexpected.txt")]
    public void UnexpectedFilesInsideKnownResultDirectoryAreVisibleErrors(string name)
    {
        using var workspace = new InboxTestWorkspace();
        var engagement = InboxHandoffTests.Reserve(workspace);
        Directory.CreateDirectory(engagement.ResultDirectory);
        File.WriteAllText(Path.Combine(engagement.ResultDirectory, name), "{}");
        Assert.Throws<InvalidDataException>(() => InboxHandoffFiles.ReadReports(engagement, 0));
    }

    [Fact]
    public async Task ReportFilenameMustMatchContentAndOtherSessionsAreNotScanned()
    {
        using var workspace = new InboxTestWorkspace();
        var engagement = InboxHandoffTests.Reserve(workspace);
        var other = InboxHandoffTests.Reserve(workspace);
        Directory.CreateDirectory(other.ResultDirectory);
        File.WriteAllText(Path.Combine(other.ResultDirectory, "corrupt.json"), "{ invalid");
        Assert.Empty(InboxHandoffFiles.ReadReports(engagement, 0));
        var path = await InboxHandoffFiles.PersistReportAsync(engagement, InboxHandoffTests.Report(engagement), CancellationToken.None);
        File.Move(path, Path.Combine(engagement.ResultDirectory, "00000000000000000002.json"));
        Assert.Contains("filename sequence", Assert.Throws<InvalidDataException>(() => InboxHandoffFiles.ReadReports(engagement, 0)).Message);
    }

    [Fact]
    public void FileInAnExpectedDirectoryCannotMasqueradeAsNoWorkerReports()
    {
        using var workspace = new InboxTestWorkspace();
        var engagement = InboxHandoffTests.Reserve(workspace);
        Directory.CreateDirectory(Path.GetDirectoryName(engagement.WorkerSessionFolder)!);
        File.WriteAllText(engagement.WorkerSessionFolder, "This is not a session directory.");
        var error = Assert.Throws<InvalidDataException>(() => InboxHandoffFiles.ReadReports(engagement, 0));
        Assert.Contains(engagement.WorkerSessionFolder, error.Message);
    }

    [Fact]
    public async Task ReparsePointCannotRedirectReportPersistenceOrRecovery()
    {
        using var workspace = new InboxTestWorkspace();
        var engagement = InboxHandoffTests.Reserve(workspace);
        var target = Path.Combine(workspace.DirectoryPath, "unrelated-directory");
        Directory.CreateDirectory(target);
        Directory.CreateDirectory(Path.GetDirectoryName(engagement.ResultDirectory)!);
        if (OperatingSystem.IsWindows())
        {
            var start = new ProcessStartInfo("cmd.exe")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var argument in new[] { "/d", "/c", "mklink", "/J", engagement.ResultDirectory, target })
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not create the test junction.");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await Task.WhenAll(stdout, stderr, process.WaitForExitAsync());
            Assert.True(process.ExitCode == 0, $"{await stdout}\n{await stderr}");
        }
        else
        {
            Directory.CreateSymbolicLink(engagement.ResultDirectory, target);
        }
        try
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => InboxHandoffFiles.PersistReportAsync(
                engagement, InboxHandoffTests.Report(engagement), CancellationToken.None));
            Assert.Throws<InvalidDataException>(() => InboxHandoffFiles.ReadReports(engagement, 0));
            Assert.Empty(Directory.EnumerateFileSystemEntries(target));
        }
        finally
        {
            Directory.Delete(engagement.ResultDirectory);
        }
    }

    [Fact]
    public async Task ConcurrentDifferingReportsKeepExactlyOneImmutableWinner()
    {
        using var workspace = new InboxTestWorkspace();
        var engagement = InboxHandoffTests.Reserve(workspace);
        var first = InboxHandoffTests.Report(engagement);
        var attempts = new[] { first, first with { Summary = "A different report at the same sequence." } }.Select(async report =>
        {
            try
            {
                await InboxHandoffFiles.PersistReportAsync(engagement, report, CancellationToken.None);
                return true;
            }
            catch (InvalidDataException)
            {
                return false;
            }
        });
        Assert.Single(await Task.WhenAll(attempts), success => success);
        Assert.Single(InboxHandoffFiles.ReadReports(engagement, 0));
        Assert.Empty(Directory.EnumerateFiles(workspace.DirectoryPath, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task EnvelopeMustBeReadAtItsReservedPathAndMatchItsHandoffHash()
    {
        using var workspace = new InboxTestWorkspace();
        var item = InboxHandoffTests.Item();
        var written = await InboxHandoffFiles.WriteAsync(InboxHandoffTests.Reserve(workspace, item), item,
            InboxHandoffTests.Account, [], CancellationToken.None);
        var outside = Path.Combine(workspace.DirectoryPath, "envelope.json");
        File.Copy(written.EnvelopePath, outside);
        Assert.Throws<InvalidDataException>(() => InboxHandoffFiles.ReadEnvelope(outside));
        await File.AppendAllTextAsync(written.HandoffPath, "tampered\n", new UTF8Encoding(false));
        Assert.Contains("hash does not match", Assert.Throws<InvalidDataException>(() =>
            InboxHandoffFiles.ReadEnvelope(written.EnvelopePath)).Message);
    }

    [Theory]
    [InlineData("""{"schemaVersion":1}""")]
    [InlineData("""{"notAnEnvelope":true}""")]
    [InlineData("null")]
    [InlineData("{")]
    public void InvalidEnvelopeJsonIsAnExplicitPathQualifiedError(string json)
    {
        using var workspace = new InboxTestWorkspace();
        var path = Path.Combine(workspace.DirectoryPath, "envelope.json");
        File.WriteAllText(path, json, new UTF8Encoding(false));
        var error = Assert.Throws<InvalidDataException>(() => InboxHandoffFiles.ReadEnvelope(path));
        Assert.Contains(path, error.Message);
    }

    [Fact]
    public async Task EnvelopeIdentityAndPathsAreValidatedAfterDeserialization()
    {
        using var workspace = new InboxTestWorkspace();
        var item = InboxHandoffTests.Item();
        var written = await InboxHandoffFiles.WriteAsync(InboxHandoffTests.Reserve(workspace, item), item,
            InboxHandoffTests.Account, [], CancellationToken.None);
        var envelope = InboxHandoffFiles.ReadEnvelope(written.EnvelopePath);
        foreach (var invalid in new[]
        {
            envelope with { SchemaVersion = 2 },
            envelope with { Item = item with { Generation = item.Generation + 1 } },
            envelope with { Engagement = written with { HandoffHash = null } },
            envelope with { Engagement = written with { ResultDirectory = Path.Combine(workspace.DirectoryPath, "outside") } },
            envelope with { History = [written] },
            envelope with { Account = InboxHandoffTests.Account with { Id = "../wrong" } }
        })
        {
            File.WriteAllText(written.EnvelopePath, InboxJson.Serialize(invalid), new UTF8Encoding(false));
            Assert.Throws<InvalidDataException>(() => InboxHandoffFiles.ReadEnvelope(written.EnvelopePath));
        }
    }

    [Theory]
    [InlineData("bom")]
    [InlineData("crlf")]
    [InlineData("invalid-utf8")]
    public async Task NoncanonicalFileEncodingIsRejected(string kind)
    {
        using var workspace = new InboxTestWorkspace();
        var engagement = InboxHandoffTests.Reserve(workspace);
        var path = await InboxHandoffFiles.PersistReportAsync(engagement, InboxHandoffTests.Report(engagement), CancellationToken.None);
        var bytes = File.ReadAllBytes(path);
        File.WriteAllBytes(path, kind switch
        {
            "bom" => [0xef, 0xbb, 0xbf, .. bytes],
            "crlf" => [.. bytes, 13, 10],
            _ => [0xff, 0xfe, 0xfd]
        });
        Assert.Throws<InvalidDataException>(() => InboxHandoffFiles.ReadReports(engagement, 0));
    }

    [Fact]
    public async Task OversizedReportsAndUnsafeEvidenceLinksFailBeforeWriting()
    {
        using var workspace = new InboxTestWorkspace();
        var item = InboxHandoffTests.Item();
        var engagement = InboxHandoffTests.Reserve(workspace, item);
        await Assert.ThrowsAsync<InvalidDataException>(() => InboxHandoffFiles.PersistReportAsync(
            engagement, InboxHandoffTests.Report(engagement) with { Summary = new string('a', 65536) }, CancellationToken.None));
        foreach (var url in new[] { "file:///secret", "javascript:post()", "https://other.example/issue/1", "https://secret@github.com/issue/1" })
        {
            var invalid = item with { Evidence = item.Evidence with { Url = url } };
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                InboxHandoffFiles.WriteAsync(engagement, invalid, InboxHandoffTests.Account, [], CancellationToken.None));
        }
        Assert.False(Directory.Exists(engagement.WorkerSessionFolder));
        Assert.False(Directory.Exists(engagement.ManagerSessionFolder));
    }
}
