// Licensed under the MIT License.

using System.Net;
using System.Text.Json;
using PrCopilot.Services;

namespace PrCopilot.Inbox;

internal sealed partial class InboxCoordinator
{
    internal const string TeamsWritesFolder = "teams-writes";
    private const string ReactionKind = "reaction";
    private const string ReplyKind = "reply";
    private const int MaximumTeamsWriteFailures = 3;
    // A call handed out without a result may still be in the manager's hands, so it waits this long before going out again.
    private static readonly TimeSpan TeamsWriteRetry = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan TeamsRequestWindow = TimeSpan.FromDays(14);
    private static readonly TimeSpan PreapprovalLifetime = TimeSpan.FromHours(24);
    private string? _teamsError;

    /// <summary>
    /// Records what happened to the Teams calls the manager was handed. Returns the IDs the inbox never handed out and the
    /// calls it stopped trying after repeated failures, for the manager to mention.
    /// </summary>
    public (int Recorded, List<string> Unknown, List<string> GaveUp) RecordTeamsWrites(IReadOnlyList<InboxTeamsWriteResult> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        var now = _clock.GetUtcNow();
        var recorded = 0;
        List<string> unknown = [];
        List<string> gaveUp = [];
        foreach (var result in results)
        {
            var write = IsWriteId(result.Id) ? _store.RecordTeamsWrite(result.Id, result.Ok, result.Error, now) : null;
            if (write == null)
            {
                unknown.Add(result.Id);
                continue;
            }
            recorded++;
            DeletePreapproval(result.Id);
            if (write.DoneAt == null && write.Failures >= MaximumTeamsWriteFailures)
                gaveUp.Add($"{write.About}: {write.Error}");
        }
        Changed();
        return (recorded, unknown, gaveUp);
    }

    /// <summary>
    /// The Teams calls owed for channel requests: 👀 on the post once an engagement takes the request, then a short reply in its
    /// thread once an engagement finishes it.
    /// </summary>
    private List<InboxTeamsWrite> DueTeamsWrites(IReadOnlyList<InboxItem> items, IReadOnlyList<InboxEngagement> jobs,
        DateTimeOffset now)
    {
        var rules = _autoSettings.Rules.Where(r => r.Channel != null).ToList();
        if (rules.Count == 0)
            return [];
        var states = _store.TeamsWrites();
        List<InboxTeamsWrite> due = [];
        foreach (var item in items)
        {
            foreach (var signal in item.Signals.Where(s => s.Kind == InboxSignalKind.ChannelRequest && s.IsActive &&
                s.CreatedAt > now - TeamsRequestWindow))
            {
                var rule = rules.FirstOrDefault(r => string.Equals(r.Name, signal.Target, StringComparison.OrdinalIgnoreCase));
                var messageId = rule == null ? null : ChannelMessageId(signal, rule.Name);
                var taken = jobs.Where(j => j.ItemId == item.Id && j.SignalGeneration >= signal.Generation)
                    .OrderBy(j => j.CreatedAt).ToList();
                if (messageId == null || taken.Count == 0)
                    continue;
                var post = $"/teams/{rule!.Channel!.TeamId}/channels/{rule.Channel.ChannelId}/messages/{messageId}";
                var request = $"{signal.Actor}'s request for {item.Evidence.Repository}#{item.Evidence.Number}";
                Owe(new InboxTeamsWrite
                {
                    Id = WriteId(signal, ReactionKind),
                    Tool = "workiq-do_action",
                    ActionUrl = post + "/setReaction",
                    JsonBody = JsonSerializer.SerializeToElement(new { reactionType = "👀" }),
                    About = $"👀 on {request}",
                    ItemId = item.Id,
                    SignalId = signal.Id,
                    Kind = ReactionKind
                });
                if (taken.FirstOrDefault(FinishedRequest) is { } finished)
                    Owe(new InboxTeamsWrite
                    {
                        Id = WriteId(signal, ReplyKind),
                        Tool = "workiq-create_entity",
                        ParentUrl = post + "/replies",
                        JsonBody = JsonSerializer.SerializeToElement(new { body = new { contentType = "html", content = ReplyHtml(item, finished) } }),
                        About = $"reply to {request}",
                        CheckUrl = post + "/replies?$select=id,from,body",
                        ItemId = item.Id,
                        SignalId = signal.Id,
                        Kind = ReplyKind
                    });
            }
        }
        return due;

        void Owe(InboxTeamsWrite write)
        {
            var state = states.GetValueOrDefault(write.Id);
            if (state != null && (state.DoneAt != null || state.Failures >= MaximumTeamsWriteFailures ||
                state.IssuedAt is { } issued && now - issued < TeamsWriteRetry))
                return;
            // A reply handed out without a result may already be posted, so the manager looks before posting it again.
            var checkFirst = write.Kind == ReplyKind && state != null && state.Issues > state.Failures;
            due.Add(write with { CheckFirst = checkFirst, CheckUrl = checkFirst ? write.CheckUrl : null });
        }
    }

    /// <summary>
    /// Hands Teams calls to the manager. Each call gets a pre-approval file the user's Work IQ guard can match, and is recorded
    /// as handed out so it doesn't go out again while the manager makes it. Returns the calls it could hand out.
    /// </summary>
    private List<InboxTeamsWrite> IssueTeamsWrites(IReadOnlyList<InboxTeamsWrite> writes)
    {
        if (writes.Count == 0)
            return [];
        var now = _clock.GetUtcNow();
        List<InboxTeamsWrite> issued = [];
        try
        {
            var folder = Directory.CreateDirectory(Path.Combine(ProfileDirectory, TeamsWritesFolder)).FullName;
            foreach (var write in writes)
            {
                var path = Path.Combine(folder, write.Id + ".json");
                File.WriteAllText(path + ".tmp", InboxJson.Serialize(new InboxTeamsPreapproval
                {
                    Id = write.Id,
                    Operation = write.ActionUrl != null ? "do_action" : "create_entity",
                    Path = write.ActionUrl ?? write.ParentUrl!,
                    Body = write.JsonBody,
                    ExpiresAt = now + PreapprovalLifetime,
                    About = write.About
                }));
                File.Move(path + ".tmp", path, overwrite: true);
                issued.Add(write);
            }
            _teamsError = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DebugLogger.Error("InboxTeamsWrites", ex);
            _teamsError = $"Could not prepare Teams updates: {ex.Message}";
        }
        if (issued.Count > 0)
            _store.IssueTeamsWrites(issued.ToDictionary(w => w.Id, w => new InboxTeamsWriteState
            {
                ItemId = w.ItemId,
                SignalId = w.SignalId,
                Kind = w.Kind,
                About = w.About
            }), now);
        return issued;
    }

    private void DeletePreapproval(string id)
    {
        try
        {
            File.Delete(Path.Combine(ProfileDirectory, TeamsWritesFolder, id + ".json"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DebugLogger.Error("InboxTeamsWrites", ex);
        }
    }

    private static bool FinishedRequest(InboxEngagement job) => job.Mode == InboxEngagementMode.Auto
        ? job.Auto?.Outcome is InboxAutoOutcome.Posted or InboxAutoOutcome.NoFindings or InboxAutoOutcome.Waiting
        : job.Status is InboxWorkerStatus.Completed or InboxWorkerStatus.NoActionNeeded or InboxWorkerStatus.WaitingExternal;

    private string ReplyHtml(InboxItem item, InboxEngagement job)
    {
        var auto = job.Auto;
        var posted = auto?.Outcome == InboxAutoOutcome.Posted;
        var comments = posted ? auto!.CommentCount + auto.GeneralCount : 0;
        var tail = auto?.Outcome switch
        {
            InboxAutoOutcome.Posted when comments == 1 => ", left 1 comment",
            InboxAutoOutcome.Posted when comments > 1 => $", left {comments} comments",
            InboxAutoOutcome.NoFindings or InboxAutoOutcome.Waiting => ", no comments from me",
            _ => ""
        };
        var link = posted && auto!.ReviewUrl != null ? auto.ReviewUrl : item.Evidence.Url;
        var pull = $"{item.Evidence.Repository}#{item.Evidence.Number}";
        return $"Reviewed <a href=\"{WebUtility.HtmlEncode(link)}\">{WebUtility.HtmlEncode(pull)}</a>{tail}.<br><br>{FooterText}";
    }

    /// <summary>The post a channel request came from; the request's signal ID is "channel:{rule}:{messageId}:{pull}".</summary>
    private static string? ChannelMessageId(InboxSignal signal, string rule)
    {
        var prefix = $"channel:{rule}:";
        if (!signal.Id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return null;
        var rest = signal.Id[prefix.Length..];
        var end = rest.IndexOf(':');
        return end > 0 && InboxChannelRequest.IsMessageId(rest[..end]) ? rest[..end] : null;
    }

    private static string WriteId(InboxSignal signal, string kind) => InboxJson.Hash($"{signal.Id}\n{kind}")[..32];

    private static bool IsWriteId(string? id) => id is { Length: 32 } && id.All(char.IsAsciiHexDigitLower);
}
