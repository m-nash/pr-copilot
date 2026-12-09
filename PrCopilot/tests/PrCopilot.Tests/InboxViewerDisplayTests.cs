// Licensed under the MIT License.

using System.Globalization;
using System.Text;
using PrCopilot.Inbox;
using PrCopilot.Viewer;

namespace PrCopilot.Tests;

public class InboxViewerDisplayTests
{
    [Fact]
    public void DisplayEscapesAllTerminalControlsAndDirectionalFormatting()
    {
        var controls = new string(Enumerable.Range(0, 32).Concat(Enumerable.Range(127, 33)).Select(value => (char)value).ToArray());
        var display = InboxViewerDisplay.Sanitize(controls + "\u202e\u2066\u2028\u2029");

        Assert.All(display.EnumerateRunes(), rune =>
        {
            Assert.False(Rune.IsControl(rune));
            Assert.NotEqual(UnicodeCategory.Format, Rune.GetUnicodeCategory(rune));
        });
        Assert.Contains("\\u001B", display);
        Assert.Contains("\\u009B", display);
        Assert.Contains("\\u202E", display);
        Assert.Contains("\\u2028", display);
    }

    [Fact]
    public void MultilineEvidencePreservesOnlySafeNewlines()
    {
        var display = InboxViewerDisplay.Sanitize("first\nsecond\r\t\u001b[2J\u009b31m", multiline: true);
        Assert.StartsWith("first\nsecond", display);
        Assert.Contains("\\u000D\\u0009\\u001B[2J\\u009B31m", display);
        Assert.DoesNotContain('\r', display);
        Assert.DoesNotContain('\u001b', display);
    }

    [Fact]
    public void PrintableUnicodeAndMalformedSurrogatesRemainDisplayable()
    {
        Assert.Equal("caf\u00e9 \U0001f600", InboxViewerDisplay.Sanitize("caf\u00e9 \U0001f600"));
        Assert.Equal("bad \ufffd end", InboxViewerDisplay.Sanitize("bad \ud800 end"));
    }

    [Fact]
    public void RowIncludesIdentityTitleStatePriorityAgeAndPendingSignals()
    {
        var row = InboxViewerModelTests.Row("chosen") with
        {
            State = InboxItemState.Watching,
            Recommendation = InboxRecommendation.Uncertain,
            Title = "Unsafe\u001b]0;renamed\u0007 title",
            PinOrder = 5,
            PriorityTier = 0,
            SnoozedUntil = InboxViewerModelTests.Now.AddDays(1)
        };

        var text = InboxViewerDisplay.Row(row, InboxViewerModelTests.Now);

        Assert.Contains("owner/repo#42", text);
        Assert.Contains("P0 pin=5 Watching", text);
        Assert.Contains("snoozed uncertain parked", text);
        Assert.Contains("age 3h pending=2", text);
        Assert.Contains("Unsafe\\u001B]0;renamed\\u0007 title", text);
        Assert.DoesNotContain('\u001b', text);
    }

    [Theory]
    [InlineData(-1, "<1m")]
    [InlineData(0, "<1m")]
    [InlineData(1, "1m")]
    [InlineData(59, "59m")]
    [InlineData(60, "1h")]
    [InlineData(1439, "23h")]
    [InlineData(1440, "1d")]
    public void AgeUsesTheOldestWaitingTimeWithoutNegativeAges(int minutes, string expected)
    {
        Assert.Equal(expected, InboxViewerDisplay.Age(InboxViewerModelTests.Now.AddMinutes(-minutes), InboxViewerModelTests.Now));
    }

    [Fact]
    public void SelectedDetailContainsExactVersionPriorityReasonsErrorsAndWorkerSession()
    {
        var row = InboxViewerModelTests.Row("precise-id", version: 42) with
        {
            ActiveEngagementId = "engagement-id",
            Reasons = ["Risk requires judgment\u001b[31m"],
            LastError = "Failed\u0007"
        };
        var worker = InboxViewerModelTests.Worker("precise-id") with { LaunchError = "Worker\u009b unavailable" };

        var detail = InboxViewerDisplay.Detail(row, worker, InboxViewerModelTests.Now);

        Assert.Contains("ID: precise-id", detail);
        Assert.Contains("Captured version: 42", detail);
        Assert.Contains("Priority: P2", detail);
        Assert.Contains("Risk requires judgment\\u001B[31m", detail);
        Assert.Contains("Error: Failed\\u0007", detail);
        Assert.Contains("Worker session: session-uuid", detail);
        Assert.Contains("AwaitingUser", detail);
        Assert.Contains("Worker\\u009B unavailable", detail);
        Assert.DoesNotContain('\u001b', detail);
    }

    [Fact]
    public void MissingWorkerDataIsExplicitRatherThanClaimingNoWorker()
    {
        var row = InboxViewerModelTests.Row("chosen") with { ActiveEngagementId = "pending-worker" };
        Assert.Contains("not returned in this snapshot", InboxViewerDisplay.Detail(row, null, InboxViewerModelTests.Now));
        Assert.Contains("Worker session: none", InboxViewerDisplay.Detail(row with { ActiveEngagementId = null }, null, InboxViewerModelTests.Now));
    }

    [Fact]
    public void FullEvidenceIncludesBodiesSignalsReviewReferencesAndReturnedVersion()
    {
        var row = InboxViewerModelTests.Row("chosen", version: 4);
        var item = new InboxItem
        {
            Id = "chosen",
            Version = 5,
            Evidence = new InboxEvidence
            {
                Id = "chosen", Repository = "owner/repo", Number = 42, IsPullRequest = true,
                Title = "Evidence title", Url = row.Url, Author = "author", UpdatedAt = InboxViewerModelTests.Now,
                Body = "Original\nbody\u001b",
                IsComplete = false,
                ContextNotes = ["Missing timeline coverage"],
                Reviews =
                [
                    new InboxReviewReference
                    {
                        Id = "review-1", Author = "reviewer", Url = row.Url, SubmittedAt = InboxViewerModelTests.Now,
                        Body = "Prior review\u0007", State = "COMMENTED"
                    }
                ]
            },
            FirstSeenAt = InboxViewerModelTests.Now,
            LastSeenAt = InboxViewerModelTests.Now,
            Signals =
            [
                new InboxSignal
                {
                    Id = "signal-1", Revision = "revision-1", Kind = InboxSignalKind.PersonalMention,
                    CreatedAt = InboxViewerModelTests.Now, Url = row.Url, Body = "Please inspect\u009b", Generation = 2
                }
            ],
            Note = "Local reason",
            Generation = 2,
            AcknowledgedGeneration = 1
        };

        var text = InboxViewerDisplay.Evidence(row, item, null, InboxViewerModelTests.Now);

        Assert.Contains("version 4; returned version 5", text);
        Assert.Contains("Evidence complete: False", text);
        Assert.Contains("Missing timeline coverage", text);
        Assert.Contains("Original\nbody\\u001B", text);
        Assert.Contains("signal-1", text);
        Assert.Contains("Please inspect\\u009B", text);
        Assert.Contains("review-1", text);
        Assert.Contains("Prior review\\u0007", text);
        Assert.Contains("Generation: 2 | Acknowledged: 1", text);
        Assert.Contains("Local reason", text);
    }

    [Fact]
    public void ConnectionHealthRetainsSnapshotTimestampAndShowsSyncErrorsAndCoverage()
    {
        var model = new InboxViewerModel();
        var snapshot = InboxViewerModelTests.Snapshot(InboxViewerModelTests.Row("retained")) with
        {
            IsRunning = false,
            Poll = new InboxPollState
            {
                IsCatchingUp = true, ImportedCount = 125, Error = "Rate limit\u001b",
                Coverage = "Only available notifications", LastSuccessAt = InboxViewerModelTests.Now.AddMinutes(-10)
            }
        };
        model.ApplySnapshot(new InboxRpcResponse { Success = true, Snapshot = snapshot }, model.QueryRevision);

        var connected = InboxViewerDisplay.Health(model);
        Assert.Contains("CONNECTED", connected);
        Assert.Contains("Monitor STOPPED", connected);
        Assert.Contains("Catching up | Imported 125", connected);
        Assert.Contains("Sync error: Rate limit\\u001B", connected);
        Assert.Contains("Coverage: Only available notifications", InboxViewerDisplay.SyncDetail(model));
        model.MarkDisconnected("No manager");
        var offline = InboxViewerDisplay.Health(model);
        Assert.Contains("DISCONNECTED / STALE", offline);
        Assert.Contains("Last snapshot: 2026-09-10 22:00:00 UTC", offline);
        Assert.Contains("No manager", offline);
        Assert.Single(model.Rows);
    }

    [Fact]
    public void EmptyHistoryAndRemoteErrorWithoutAMessageAreExplicit()
    {
        Assert.Equal("No local action history returned.", InboxViewerDisplay.History([]));
        Assert.Contains("without an error message", InboxViewerModel.ResponseError(new InboxRpcResponse()));
    }

    [Fact]
    public void HistoryEscapesSourceTextWhileKeepingExactItemAndAction()
    {
        var text = InboxViewerDisplay.History(
        [
            new InboxActionRecord(7, "exact-item", "dismiss", "Reason\nworker-id\u001b", InboxViewerModelTests.Now)
        ]);
        Assert.Contains("#7 dismiss | Item: exact-item", text);
        Assert.Contains("Reason\nworker-id\\u001B", text);
        Assert.DoesNotContain('\u001b', text);
    }

    [Theory]
    [InlineData("https://github.com/owner/repo/pull/42?x=1&y=2")]
    [InlineData("http://github.example/owner/repo/issues/1")]
    [InlineData("https://github.com/owner/repo/issues/1?q=%22;not-a-command")]
    public void BrowserUsesOnlyValidatedUrlAsFileNameWithoutShellArguments(string url)
    {
        var start = InboxViewerDisplay.BrowserStartInfo(url);
        Assert.True(start.UseShellExecute);
        Assert.Equal(new Uri(url).AbsoluteUri, start.FileName);
        Assert.Empty(start.Arguments);
        Assert.Empty(start.ArgumentList);
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///C:/Windows/notepad.exe")]
    [InlineData("ftp://example.org")]
    [InlineData("https://user:password@github.com/owner/repo")]
    [InlineData("https://github.com/owner/repo\n&calc")]
    [InlineData("https://github.com/\u001b[31m")]
    [InlineData("https://github.com/\u202eitem")]
    [InlineData(" https://github.com/")]
    [InlineData("https://github.com/a b")]
    [InlineData("owner/repo#42")]
    [InlineData("\\\\server\\share\\program.exe")]
    public void NonHttpAndControlContainingUrlsAreRejectedWithoutLaunching(string url)
    {
        Assert.Throws<ArgumentException>(() => InboxViewerDisplay.BrowserStartInfo(url));
    }
}
