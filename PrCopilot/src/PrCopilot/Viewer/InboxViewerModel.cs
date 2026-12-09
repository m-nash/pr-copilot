// Licensed under the MIT License.

using System.Globalization;
using PrCopilot.Inbox;

namespace PrCopilot.Viewer;

internal sealed class InboxViewerModel
{
    private IReadOnlyList<InboxQueueRow> _rows = Array.Empty<InboxQueueRow>();
    private long _displayedQueryRevision = -1;

    public InboxQuery Query { get; private set; } = new();
    public long QueryRevision { get; private set; }
    public InboxSnapshot? Snapshot { get; private set; }
    public IReadOnlyList<InboxQueueRow> Rows => _rows;
    public string? SelectedId { get; private set; }
    public bool IsConnected { get; private set; }
    public string? SnapshotError { get; private set; } = "Waiting for the manager.";
    public string Notice { get; set; } = "Select an item; viewing never opens a worker.";
    public bool IsCurrentPage => _displayedQueryRevision == QueryRevision;
    public bool IsStale => !IsConnected || SnapshotError != null || !IsCurrentPage;
    public bool CanPreviousPage => Query.Offset > 0;
    public bool CanNextPage => IsCurrentPage && Snapshot != null &&
        (long)Query.Offset + Query.Limit < Snapshot.TotalCount;
    public int PageNumber => Query.Offset / Query.Limit + 1;
    public int PageCount => Math.Max(1, (int)(((long)(Snapshot?.TotalCount ?? 0) + Query.Limit - 1) / Query.Limit));

    public int SelectedIndex
    {
        get
        {
            if (IsCurrentPage && SelectedId != null)
                for (var index = 0; index < _rows.Count; index++)
                    if (string.Equals(_rows[index].Id, SelectedId, StringComparison.Ordinal))
                        return index;
            return -1;
        }
    }

    public InboxRpcRequest SnapshotRequest() => new() { Operation = InboxRpcOperation.Snapshot, Query = Query };

    public bool SetQuery(InboxQuery query)
    {
        query.Validate();
        query = query with { Search = string.IsNullOrWhiteSpace(query.Search) ? null : query.Search.Trim() };
        if (query == Query)
            return false;
        Query = query;
        QueryRevision++;
        SelectedId = null;
        return true;
    }

    public bool SetFilter(string view, string? search, int limit) =>
        SetQuery(new InboxQuery { View = view, Search = search, Limit = limit });

    public bool GoToPage(int page)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
        var offset = (long)(page - 1) * Query.Limit;
        if (offset > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(page), "The requested page is too large.");
        return SetQuery(Query with { Offset = (int)offset });
    }

    public bool SelectIndex(int index)
    {
        SelectedId = IsCurrentPage && index >= 0 && index < _rows.Count ? _rows[index].Id : null;
        return SelectedId != null;
    }

    public InboxQueueRow? CaptureSelection()
    {
        var index = SelectedIndex;
        return index < 0 ? null : _rows[index];
    }

    public bool ApplySnapshot(InboxRpcResponse response, long queryRevision)
    {
        if (queryRevision != QueryRevision)
            return false;

        IsConnected = true;
        if (!response.Success)
        {
            SnapshotError = ResponseError(response);
            return false;
        }

        var snapshot = response.Snapshot;
        if (snapshot == null || snapshot.Offset != Query.Offset || snapshot.TotalCount < 0 ||
            snapshot.Items.Count > Query.Limit ||
            snapshot.Items.Count > Math.Max(0L, (long)snapshot.TotalCount - snapshot.Offset) ||
            snapshot.Items.Any(row => string.IsNullOrWhiteSpace(row.Id) || row.Version < 1) ||
            snapshot.Items.Select(row => row.Id).Distinct(StringComparer.Ordinal).Count() != snapshot.Items.Count)
        {
            SnapshotError = "The manager returned an invalid or missing snapshot. The last page has been retained.";
            return false;
        }

        Snapshot = snapshot;
        _rows = Array.AsReadOnly(snapshot.Items.ToArray());
        _displayedQueryRevision = queryRevision;
        SnapshotError = null;
        if (!_rows.Any(row => string.Equals(row.Id, SelectedId, StringComparison.Ordinal)))
            SelectedId = null;
        return true;
    }

    public void MarkDisconnected(string error)
    {
        IsConnected = false;
        SnapshotError = error;
    }

    public void RecordActionResponse(InboxRpcRequest request, InboxRpcResponse response)
    {
        var target = request.Command?.ItemId ?? request.ItemId ?? request.EngagementId ?? "manager";
        var operation = request.Command?.Operation.ToString() ?? request.Operation.ToString();
        Notice = response.Success
            ? $"{operation} accepted for {target}. Reloading the current page."
            : $"{operation} failed for {target}: {ResponseError(response)} Snapshot refresh requested; the action was not retried.";
    }

    public static string ResponseError(InboxRpcResponse response) =>
        string.IsNullOrWhiteSpace(response.Error) ? "The manager rejected the request without an error message." : response.Error;

    public static InboxRpcRequest QueueRequest(InboxQueueRow target, InboxQueueOperation operation,
        string? note = null, int? pinOrder = null, DateTimeOffset? snoozedUntil = null, DateTimeOffset? now = null)
    {
        ValidateTarget(target);
        if (operation is InboxQueueOperation.Dismiss or InboxQueueOperation.MarkDone)
            ArgumentException.ThrowIfNullOrWhiteSpace(note);
        if (operation == InboxQueueOperation.Pin && (!pinOrder.HasValue || pinOrder < 0))
            throw new ArgumentException("Pin rank must be a nonnegative whole number.", nameof(pinOrder));
        if (operation == InboxQueueOperation.Snooze && (!snoozedUntil.HasValue || snoozedUntil <= (now ?? DateTimeOffset.UtcNow)))
            throw new ArgumentException("The snooze deadline must be in the future.", nameof(snoozedUntil));
        return new InboxRpcRequest
        {
            Operation = InboxRpcOperation.Command,
            Command = new InboxQueueCommand
            {
                ItemId = target.Id,
                ExpectedVersion = target.Version,
                Operation = operation,
                Note = note,
                PinOrder = pinOrder,
                SnoozedUntil = snoozedUntil
            }
        };
    }

    public static InboxRpcRequest EngageRequest(InboxQueueRow target, bool userApproved, string? instructions = null)
    {
        ValidateTarget(target);
        if (!userApproved)
            throw new InvalidOperationException("Explicit confirmation is required before opening a Copilot tab.");
        return new InboxRpcRequest
        {
            Operation = InboxRpcOperation.Engage,
            ItemId = target.Id,
            ExpectedVersion = target.Version,
            UserApproved = true,
            Instructions = instructions
        };
    }

    public static InboxRpcRequest WorkerRequest(InboxQueueRow target, InboxRpcOperation operation,
        bool userApproved = false, string? reason = null)
    {
        ValidateTarget(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(target.ActiveEngagementId);
        if (operation is not (InboxRpcOperation.GetEngagement or InboxRpcOperation.ResumeWorker or InboxRpcOperation.CancelEngagement))
            throw new ArgumentException("Choose inspect, resume, or cancel for a worker.", nameof(operation));
        if (operation != InboxRpcOperation.GetEngagement && !userApproved)
            throw new InvalidOperationException("Explicit confirmation is required for this worker action.");
        if (operation == InboxRpcOperation.CancelEngagement)
            ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new InboxRpcRequest
        {
            Operation = operation,
            ItemId = target.Id,
            ExpectedVersion = target.Version,
            EngagementId = target.ActiveEngagementId,
            UserApproved = userApproved,
            Instructions = reason
        };
    }

    public static bool TrySnoozeDuration(string text, DateTimeOffset now, out DateTimeOffset until, out string error)
    {
        until = default;
        error = "Use a positive whole duration such as 30m, 2h, 1d or 1w (maximum 365 days).";
        text = text.Trim();
        if (text.Length < 2 || !long.TryParse(text.AsSpan(0, text.Length - 1), NumberStyles.None,
                CultureInfo.InvariantCulture, out var amount) || amount < 1)
            return false;
        var minutes = char.ToLowerInvariant(text[^1]) switch { 'm' => 1, 'h' => 60, 'd' => 1440, 'w' => 10080, _ => 0 };
        if (minutes == 0 || amount > 525600 / minutes ||
            (DateTimeOffset.MaxValue - now).TotalMinutes < amount * minutes)
            return false;
        until = now.AddMinutes(amount * minutes);
        error = "";
        return true;
    }

    private static void ValidateTarget(InboxQueueRow target)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(target.Id);
        ArgumentOutOfRangeException.ThrowIfLessThan(target.Version, 1);
    }
}
