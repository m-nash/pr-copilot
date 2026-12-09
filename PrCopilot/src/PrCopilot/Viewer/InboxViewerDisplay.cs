// Licensed under the MIT License.

using System.Diagnostics;
using System.Globalization;
using System.Text;
using PrCopilot.Inbox;

namespace PrCopilot.Viewer;

internal static class InboxViewerDisplay
{
    public static string Sanitize(string? text, bool multiline = false)
    {
        var result = new StringBuilder();
        foreach (var rune in (text ?? "").EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            if (multiline && rune.Value == '\n')
                result.Append('\n');
            else if (Rune.IsControl(rune) || category is UnicodeCategory.Format or
                     UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                result.Append("\\u").Append(rune.Value.ToString("X4", CultureInfo.InvariantCulture));
            else
                result.Append(rune);
        }
        return result.ToString();
    }

    public static string Row(InboxQueueRow row, DateTimeOffset now)
    {
        var overlays = row.SnoozedUntil > now ? " snoozed" : "";
        if (row.Recommendation == InboxRecommendation.Uncertain)
            overlays += " uncertain";
        if (row.State == InboxItemState.Watching)
            overlays += " parked";
        var rank = row.PinOrder.HasValue ? $" pin={row.PinOrder}" : "";
        return $"{Sanitize(row.Repository)}#{row.Number} | P{row.PriorityTier}{rank} {row.State}{overlays} | " +
            $"age {Age(row.WaitingSince, now)} pending={row.PendingSignalCount} | {Sanitize(row.Title)}";
    }

    public static string Age(DateTimeOffset since, DateTimeOffset now)
    {
        var age = now - since;
        if (age.TotalMinutes < 1)
            return "<1m";
        if (age.TotalHours < 1)
            return $"{(int)age.TotalMinutes}m";
        if (age.TotalDays < 1)
            return $"{(int)age.TotalHours}h";
        return $"{(int)age.TotalDays}d";
    }

    public static string Identity(InboxQueueRow row) =>
        $"{Sanitize(row.Repository)}#{row.Number}: {Sanitize(row.Title)}\nID: {Sanitize(row.Id)}\nCaptured version: {row.Version}";

    public static string Detail(InboxQueueRow row, InboxEngagement? engagement, DateTimeOffset now)
    {
        var text = new StringBuilder(Identity(row))
            .AppendLine()
            .AppendLine($"Type: {(row.IsPullRequest ? "Pull request" : "Issue")} | State: {row.State} | Recommendation: {row.Recommendation?.ToString() ?? "not triaged"}")
            .AppendLine($"Priority: P{row.PriorityTier} | Pin rank: {row.PinOrder?.ToString(CultureInfo.InvariantCulture) ?? "none"}")
            .AppendLine($"Waiting since: {Date(row.WaitingSince)} (age {Age(row.WaitingSince, now)}) | Pending signals: {row.PendingSignalCount}")
            .AppendLine($"Snoozed until: {Date(row.SnoozedUntil)}")
            .AppendLine($"Priority reason: {(row.PinOrder.HasValue ? $"Manual pin at rank {row.PinOrder}. " : "")}" +
                (row.Reasons.Count == 0 ? "No triage reasons returned; the priority tier is supplied by the manager." :
                    string.Join("; ", row.Reasons.Select(reason => Sanitize(reason)))))
            .AppendLine($"Summary: {Sanitize(row.Summary)}")
            .AppendLine($"Error: {Sanitize(row.LastError ?? "none")}")
            .AppendLine($"Source: {Sanitize(row.Url)}")
            .AppendLine($"Engagement ID: {Sanitize(row.ActiveEngagementId ?? "none")}");
        if (engagement != null)
            text.AppendLine(Worker(engagement));
        else
            text.AppendLine(row.ActiveEngagementId == null ? "Worker session: none" : "Worker session: not returned in this snapshot; use Inspect worker.");
        return text.ToString();
    }

    public static string Evidence(InboxQueueRow captured, InboxItem item, InboxEngagement? engagement, DateTimeOffset now)
    {
        var text = new StringBuilder(Detail(InboxQueueRow.FromItem(item), engagement, now))
            .AppendLine($"Evidence loaded for captured ID {Sanitize(captured.Id)}, version {captured.Version}; returned version {item.Version}.")
            .AppendLine($"Author: {Sanitize(item.Evidence.Author)} | Source state: {Sanitize(item.Evidence.State)}")
            .AppendLine($"Evidence complete: {item.Evidence.IsComplete} | Head: {Sanitize(item.Evidence.HeadSha)}")
            .AppendLine($"Generation: {item.Generation} | Acknowledged: {item.AcknowledgedGeneration}")
            .AppendLine($"Local note: {Sanitize(item.Note, multiline: true)}")
            .AppendLine($"Decision confidence: {item.Decision?.Confidence.ToString(CultureInfo.InvariantCulture) ?? "none"} | Urgent: {item.Decision?.Urgent.ToString() ?? "unknown"}")
            .AppendLine($"Personal-signal exception: {Sanitize(item.Decision?.PersonalSignalException, multiline: true)}");
        foreach (var url in item.Decision?.EvidenceUrls ?? [])
            text.AppendLine($"Decision evidence: {Sanitize(url)}");
        foreach (var note in item.Evidence.ContextNotes)
            text.AppendLine($"Context: {Sanitize(note, multiline: true)}");
        text.AppendLine("\nDescription:").AppendLine(Sanitize(item.Evidence.Body, multiline: true));
        foreach (var signal in item.Signals)
            text.AppendLine($"\nSignal {Sanitize(signal.Id)} | {signal.Kind} | {Date(signal.CreatedAt)} | generation {signal.Generation} | active {signal.IsActive}")
                .AppendLine($"Actor: {Sanitize(signal.Actor)} | Target: {Sanitize(signal.Target)} | Code owner: {signal.AsCodeOwner?.ToString() ?? "unknown"}")
                .AppendLine($"Revision: {Sanitize(signal.Revision)} | URL: {Sanitize(signal.Url)}")
                .AppendLine(Sanitize(signal.Body, multiline: true));
        foreach (var review in item.Evidence.Reviews)
            text.AppendLine($"\nReview {Sanitize(review.Id)} | {Sanitize(review.Author)} | {Sanitize(review.State)} | {Date(review.SubmittedAt)}")
                .AppendLine($"Commit: {Sanitize(review.CommitSha)} | URL: {Sanitize(review.Url)}")
                .AppendLine(Sanitize(review.Body, multiline: true));
        return text.ToString();
    }

    public static string Worker(InboxEngagement engagement)
    {
        var text = new StringBuilder()
            .AppendLine($"Worker session: {Sanitize(engagement.WorkerSessionId)} | Status: {engagement.Status}")
            .AppendLine($"Engagement: {Sanitize(engagement.Id)} | Item: {Sanitize(engagement.ItemId)}")
            .AppendLine($"Created: {Date(engagement.CreatedAt)} | Last report: {Date(engagement.LastReportAt)} | Sequence: {engagement.LastSequence}")
            .AppendLine($"Evidence version: {engagement.EvidenceVersion} | Signal generation: {engagement.SignalGeneration}")
            .AppendLine($"Worker summary: {Sanitize(engagement.Summary, multiline: true)}")
            .AppendLine($"Launch error: {Sanitize(engagement.LaunchError ?? "none")}")
            .AppendLine($"Instructions: {Sanitize(engagement.UserInstructions, multiline: true)}")
            .AppendLine($"Worker folder: {Sanitize(engagement.WorkerSessionFolder)}")
            .AppendLine($"Handoff: {Sanitize(engagement.HandoffPath)}");
        foreach (var artifact in engagement.Artifacts)
            text.AppendLine($"Artifact: {Sanitize(artifact)}");
        return text.ToString();
    }

    public static string History(IReadOnlyList<InboxActionRecord> history) =>
        history.Count == 0 ? "No local action history returned." :
            string.Join("\n\n", history.Select(action =>
                $"{Date(action.CreatedAt)} | #{action.Id} {Sanitize(action.Action)} | Item: {Sanitize(action.ItemId)}\n{Sanitize(action.Detail, multiline: true)}"));

    public static string Health(InboxViewerModel model)
    {
        var state = !model.IsConnected ? "DISCONNECTED / STALE" : model.IsStale ? "STALE" : "CONNECTED";
        var snapshot = model.Snapshot;
        if (snapshot == null)
            return $"{state}: {Sanitize(model.SnapshotError)}\nNo snapshot yet. This viewer connects only to the existing manager.";
        var poll = snapshot.Poll;
        return $"{state} | {Sanitize(snapshot.Account.Login)}@{Sanitize(snapshot.Account.Host)} | " +
            $"Monitor {(snapshot.IsRunning ? "running" : "STOPPED")} | Last snapshot: {Date(snapshot.GeneratedAt)}\n" +
            $"{(poll.IsCatchingUp ? "Catching up" : "Synced")} | Imported {poll.ImportedCount} | Last sync: {Date(poll.LastSuccessAt)} | " +
            $"Next: {Date(poll.NextAttemptAt)}\n" +
            (model.SnapshotError != null ? $"Connection/snapshot error: {Sanitize(model.SnapshotError)}" :
                poll.Error != null ? $"Sync error: {Sanitize(poll.Error)}" :
                !model.IsCurrentPage ? "Loading another page/filter; previous rows are not actionable." : Sanitize(poll.Coverage));
    }

    public static string SyncDetail(InboxViewerModel model)
    {
        var poll = model.Snapshot?.Poll;
        return Health(model) + (poll == null ? "" :
            $"\nCoverage: {Sanitize(poll.Coverage)}\nEarliest imported: {Date(poll.EarliestImportedAt)} | Watermark: {Date(poll.Watermark)}" +
            $"\nLast attempt: {Date(poll.LastAttemptAt)} | Poll interval: {poll.PollIntervalSeconds}s\nSync error: {Sanitize(poll.Error ?? "none")}");
    }

    public static ProcessStartInfo BrowserStartInfo(string url)
    {
        if (url.EnumerateRunes().Any(rune => Rune.IsControl(rune) || Rune.IsWhiteSpace(rune) ||
                Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
            string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo))
            throw new ArgumentException("The source must be an absolute HTTP(S) URL without credentials, whitespace, or control characters.", nameof(url));
        return new ProcessStartInfo { FileName = uri.AbsoluteUri, UseShellExecute = true };
    }

    private static string Date(DateTimeOffset? value) =>
        value?.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture) ?? "never";
}
