// Licensed under the MIT License.

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using PrCopilot.Inbox;
using Terminal.Gui;

namespace PrCopilot.Viewer;

internal sealed class InboxViewer : IDisposable
{
    private static readonly string[] Views = ["all", "ready", "triage", "active", "watch", "history", "snoozed", "auto"];
    private static readonly string[] ViewLabels =
    [
        "All - includes parked, uncertain, history and snoozed",
        "Ready - should address, not snoozed",
        "Triage - needs triage",
        "Active - items with a current engagement",
        "Watch - parked / watching / waiting external",
        "History - done / dismissed",
        "Snoozed - deferred until a chosen deadline",
        "Auto - automatic reviews pending, awaiting routing, or running"
    ];
    private static readonly string[] Actions =
    [
        "Engage selected item - confirm opening a Copilot tab",
        "Pin / set explicit rank",
        "Unpin",
        "Snooze for a chosen duration",
        "Unsnooze",
        "Mark handled - with reason",
        "Dismiss - with reason",
        "Reopen",
        "Retry failed queue work",
        "Inspect full item evidence",
        "Inspect current worker",
        "Resume worker - confirm opening a tab",
        "Cancel engagement - with reason; does not kill a process",
        "Selected item action history",
        "Inspect an engagement by ID",
        "Open selected source in browser",
        "All queue action history",
        "Sync health / coverage",
        "Refresh manager",
        "Stop monitor - confirmation required",
        "Quit viewer only - leave manager running"
    ];

    private readonly InboxViewerModel _model = new();
    private readonly InboxViewerRpc _rpc;
    private readonly Window _window;
    private readonly Label _health;
    private readonly Label _page;
    private readonly Label _notice;
    private readonly ListView _list;
    private readonly TextView _detail;
    private readonly Button _previous;
    private readonly Button _next;
    private object? _timer;
    private bool _replacingRows;
    private bool _refreshRequested;
    private string _activity = "";

    private InboxViewer(string profileDirectory)
    {
        var client = new InboxRpcClient(profileDirectory);
        _rpc = new InboxViewerRpc(client.SendAsync, Application.Invoke);
        _window = new Window
        {
            Title = "GitHub Inbox - local queue",
            X = 0, Y = 0, Width = Dim.Fill(), Height = Dim.Fill()
        };
        _health = new Label { X = 0, Y = 0, Width = Dim.Fill(), Height = 3 };
        var filter = AddButton(_window, "Filter (F2)", 0, 3, ShowFilter);
        _previous = AddButton(_window, "Previous", Pos.Right(filter) + 1, 3, () => ChangePage(_model.PageNumber - 1));
        _next = AddButton(_window, "Next", Pos.Right(_previous) + 1, 3, () => ChangePage(_model.PageNumber + 1));
        var page = AddButton(_window, "Page...", Pos.Right(_next) + 1, 3, ShowPage);
        AddButton(_window, "Refresh (F5)", Pos.Right(page) + 1, 3, RefreshManager);
        _page = new Label { X = 0, Y = 4, Width = Dim.Fill(), Height = 1 };

        var queue = new FrameView
        {
            Title = "Server order | repo#number / priority / state / age / pending / title",
            X = 0, Y = 5, Width = Dim.Fill(), Height = Dim.Percent(40)
        };
        _list = new ListView { X = 0, Y = 0, Width = Dim.Fill(), Height = Dim.Fill() };
        _list.SetSource(new ObservableCollection<string>());
        _list.SelectedItemChanged += (_, args) =>
        {
            if (!_replacingRows)
            {
                _model.SelectIndex(args.Item);
                RenderDetail();
            }
        };
        _list.OpenSelectedItem += (_, _) => WithSelection(InspectItem);
        queue.Add(_list);
        var details = new FrameView
        {
            Title = "Selected item - exact ID/version below; F3 loads full evidence",
            X = 0, Y = Pos.Bottom(queue), Width = Dim.Fill(), Height = Dim.Fill(3)
        };
        _detail = new TextView
        {
            X = 0, Y = 0, Width = Dim.Fill(), Height = Dim.Fill(),
            ReadOnly = true, WordWrap = true
        };
        details.Add(_detail);
        var actions = AddButton(_window, "Actions (F4)", 0, Pos.AnchorEnd(3), ShowActions);
        var evidence = AddButton(_window, "Evidence", Pos.Right(actions) + 1, Pos.AnchorEnd(3), () => WithSelection(InspectItem));
        var history = AddButton(_window, "History (F7)", Pos.Right(evidence) + 1, Pos.AnchorEnd(3), () => InspectHistory(_model.CaptureSelection()));
        AddButton(_window, "Quit (F10)", Pos.Right(history) + 1, Pos.AnchorEnd(3), Quit);
        _notice = new Label { X = 0, Y = Pos.AnchorEnd(2), Width = Dim.Fill(), Height = 1 };
        var help = new Label
        {
            Text = "F1 Help | Tab/Arrows select | Enter inspects | F4 all actions | F10 quits viewer only",
            X = 0, Y = Pos.AnchorEnd(1), Width = Dim.Fill(), Height = 1
        };
        _window.Add(_health, _page, queue, details, _notice, help);
        _window.KeyDown += (_, key) =>
        {
            if (key == Key.F1) ShowHelp();
            else if (key == Key.F2) ShowFilter();
            else if (key == Key.F3) WithSelection(InspectItem);
            else if (key == Key.F4) ShowActions();
            else if (key == Key.F5) RefreshManager();
            else if (key == Key.F6) WithSelection(InspectWorker);
            else if (key == Key.F7) InspectHistory(_model.CaptureSelection());
            else if (key == Key.F8) WithSelection(OpenSource);
            else if (key == Key.F9) InspectHistory(null);
            else if (key == Key.F10) Quit();
            else return;
            key.Handled = true;
        };
        _window.Ready += (_, _) =>
        {
            if (_timer != null)
                return;
            _timer = Application.AddTimeout(TimeSpan.FromSeconds(2), () =>
            {
                RequestSnapshot();
                return true;
            });
            RequestSnapshot();
        };
        Render();
    }

    public static void Run(string profileDirectory)
    {
        InboxViewerLock viewerLock;
        try
        {
            viewerLock = new InboxViewerLock(profileDirectory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(InboxViewerDisplay.Sanitize(error.Message));
            Environment.ExitCode = 1;
            return;
        }

        using (viewerLock)
        {
            try
            {
                var driver = Environment.GetEnvironmentVariable("PR_COPILOT_TUI_DRIVER");
                if (!string.IsNullOrWhiteSpace(driver))
                    Application.Init(driverName: driver);
                else if (OperatingSystem.IsWindows())
                    Application.Init(driverName: "NetDriver");
                else
                    Application.Init();
                using var viewer = new InboxViewer(profileDirectory);
                Application.Run(viewer._window);
            }
            finally
            {
                Application.Shutdown();
            }
        }
    }

    public void Dispose()
    {
        if (_timer != null)
            Application.RemoveTimeout(_timer);
        _rpc.Dispose();
        _window.Dispose();
    }

    private void RequestSnapshot()
    {
        _refreshRequested = true;
        if (_rpc.IsBusy)
            return;
        var revision = _model.QueryRevision;
        _refreshRequested = false;
        _activity = "Loading the current page from the manager...";
        _rpc.TrySend(_model.SnapshotRequest(), response =>
        {
            var changed = _model.ApplySnapshot(response, revision);
            Render(changed);
            if (_refreshRequested || revision != _model.QueryRevision)
                RequestSnapshot();
        }, error =>
        {
            _model.MarkDisconnected(error);
            Render();
            if (_refreshRequested || revision != _model.QueryRevision)
                RequestSnapshot();
        });
        Render();
    }

    private void SendOperation(InboxRpcRequest request, Action<InboxRpcResponse> accepted)
    {
        _activity = $"Waiting for {request.Command?.Operation.ToString() ?? request.Operation.ToString()}...";
        if (!_rpc.TrySend(request, response =>
        {
            if (!response.Success)
            {
                _model.RecordActionResponse(request, response);
                Render();
                ShowText("Manager rejected request", InboxViewerDisplay.Sanitize(_model.Notice, multiline: true));
            }
            else
            {
                accepted(response);
            }
            RequestSnapshot();
        }, error =>
        {
            _model.MarkDisconnected(error);
            _model.Notice = $"{request.Operation} could not be confirmed: {error} " +
                "The outcome may be unknown. Reloading the snapshot, not retrying the action.";
            Render();
            ShowText("Disconnected / outcome unconfirmed", InboxViewerDisplay.Sanitize(_model.Notice, multiline: true));
            RequestSnapshot();
        }))
        {
            _model.Notice = "Another manager request is still in flight. This action was NOT sent; try again after it completes.";
        }
        Render();
    }

    private void SendAction(InboxRpcRequest request) => SendOperation(request, response =>
    {
        var expectedItem = request.Command?.ItemId ?? request.ItemId;
        var invalidItem = request.Operation == InboxRpcOperation.Command && response.Item?.Id != expectedItem;
        var invalidEngagement = request.Operation is InboxRpcOperation.Engage or InboxRpcOperation.ResumeWorker or InboxRpcOperation.CancelEngagement &&
            (response.Engagement == null || response.Engagement.ItemId != expectedItem ||
                (request.EngagementId != null && response.Engagement.Id != request.EngagementId));
        if (invalidItem || invalidEngagement)
        {
            response = new InboxRpcResponse
            {
                Error = "The manager returned a missing or mismatched action result. The outcome is unconfirmed; inspect the refreshed item before retrying."
            };
        }
        _model.RecordActionResponse(request, response);
        if (response.Engagement is { } engagement)
        {
            _model.Notice += $" Worker session: {engagement.WorkerSessionId}; status: {engagement.Status}.";
            if (engagement.LaunchError != null || engagement.Status == InboxWorkerStatus.Failed)
                _model.Notice += $" Worker needs attention: {engagement.LaunchError ?? engagement.Summary ?? "launch failed"}";
        }
        Render();
        if (!response.Success || response.Engagement is { Status: InboxWorkerStatus.Failed })
            ShowText("Action needs attention", InboxViewerDisplay.Sanitize(_model.Notice, multiline: true));
    });

    private void Render(bool replaceRows = false)
    {
        _health.Text = InboxViewerDisplay.Health(_model);
        var query = _model.Query;
        var range = _model.IsCurrentPage && _model.Snapshot != null
            ? $"page {_model.PageNumber}/{_model.PageCount}, {_model.Rows.Count} rows / {_model.Snapshot.TotalCount} total, offset {query.Offset}"
            : $"page {_model.PageNumber} loading; previous page is not actionable";
        _page.Text = $"View: {query.View} | Search: {InboxViewerDisplay.Sanitize(query.Search ?? "(none)")} | {range}";
        _notice.Text = InboxViewerDisplay.Sanitize(_rpc.IsBusy ? _activity : _model.Notice);
        _previous.Enabled = _model.CanPreviousPage;
        _next.Enabled = _model.CanNextPage;
        _replacingRows = true;
        try
        {
            if (replaceRows)
            {
                var top = _list.TopItem;
                _list.SetSource(new ObservableCollection<string>(_model.Rows.Select(row => InboxViewerDisplay.Row(row, DateTimeOffset.UtcNow))));
                _list.TopItem = Math.Min(top, Math.Max(0, _model.Rows.Count - 1));
            }
            _list.SelectedItem = _model.SelectedIndex;
            _list.Enabled = _model.IsCurrentPage;
            if (_model.SelectedIndex >= 0)
                _list.EnsureSelectedItemVisible();
        }
        finally
        {
            _replacingRows = false;
        }
        RenderDetail();
    }

    private void RenderDetail()
    {
        var row = _model.CaptureSelection();
        var text = row == null
            ? "No item selected. Use Tab and the arrow keys, or click a row.\n" +
                "Selection is cleared when an item leaves this page or the filter/page changes.\n" +
                "F2 exposes all views, search and page size. F4 includes every action and sync health."
            : InboxViewerDisplay.Detail(row, Engagement(row.ActiveEngagementId), DateTimeOffset.UtcNow);
        text += $"\nLast operation: {InboxViewerDisplay.Sanitize(_model.Notice, multiline: true)}";
        if (_model.IsStale)
            text += $"\n\n{InboxViewerDisplay.Health(_model)}";
        if (_detail.Text.ToString() != text)
            _detail.Text = text;
    }

    private InboxEngagement? Engagement(string? id) =>
        id == null ? null : _model.Snapshot?.Engagements.FirstOrDefault(engagement => engagement.Id == id);

    private void WithSelection(Action<InboxQueueRow> action, InboxQueueRow? captured = null)
    {
        var target = captured ?? _model.CaptureSelection();
        if (target == null)
        {
            ShowText("Select an item", "No current item is selected. Choose a row explicitly; no action was sent.");
            return;
        }
        action(target);
    }

    private void ShowActions()
    {
        var target = _model.CaptureSelection();
        var selected = Pick("Inbox actions", target == null ? "No item selected. Global actions are still available." : InboxViewerDisplay.Identity(target), Actions, 0);
        if (selected < 0)
            return;
        if (selected is not (14 or 16 or 17 or 18 or 19 or 20) && target == null)
        {
            ShowText("Select an item", "Select a row before opening its actions menu. No action was sent.");
            return;
        }
        switch (selected)
        {
            case 0: Engage(target!); break;
            case 1: Pin(target!); break;
            case 2: SendAction(InboxViewerModel.QueueRequest(target!, InboxQueueOperation.Unpin)); break;
            case 3: Snooze(target!); break;
            case 4: SendAction(InboxViewerModel.QueueRequest(target!, InboxQueueOperation.Unsnooze)); break;
            case 5: Complete(target!, InboxQueueOperation.MarkDone); break;
            case 6: Complete(target!, InboxQueueOperation.Dismiss); break;
            case 7: SendAction(InboxViewerModel.QueueRequest(target!, InboxQueueOperation.Reopen)); break;
            case 8: SendAction(InboxViewerModel.QueueRequest(target!, InboxQueueOperation.Retry)); break;
            case 9: InspectItem(target!); break;
            case 10: InspectWorker(target!); break;
            case 11: ResumeWorker(target!); break;
            case 12: CancelWorker(target!); break;
            case 13: InspectHistory(target); break;
            case 14: InspectEngagementId(); break;
            case 15: OpenSource(target!); break;
            case 16: InspectHistory(null); break;
            case 17: ShowText("Sync health / coverage", InboxViewerDisplay.SyncDetail(_model)); break;
            case 18: RefreshManager(); break;
            case 19: StopMonitor(); break;
            case 20: Quit(); break;
        }
    }

    private void Engage(InboxQueueRow target)
    {
        if (target.ActiveEngagementId != null)
        {
            ShowText("Existing engagement", InboxViewerDisplay.Identity(target) +
                "\n\nThis item already has an engagement. Inspect it or explicitly Resume worker; viewing never opens another tab.");
            return;
        }
        var instructions = Prompt("Engagement instructions", InboxViewerDisplay.Identity(target) +
            "\n\nOptional instructions. Continuing does not launch anything; confirmation follows.", "", _ => null);
        if (instructions != null && Confirm("Open a Copilot engagement tab?",
                InboxViewerDisplay.Identity(target) + "\n\nOpen a new interactive Copilot tab for exactly this item/version?\n" +
                "This approves the launch only, not any GitHub write.\nInstructions: " + InboxViewerDisplay.Sanitize(instructions),
                "Open tab"))
            SendAction(InboxViewerModel.EngageRequest(target, userApproved: true, instructions));
    }

    private void Pin(InboxQueueRow target)
    {
        var rank = 0;
        var input = Prompt("Pin / set rank", InboxViewerDisplay.Identity(target) +
            "\n\nChoose a nonnegative rank (0 first). The manager supplies the final order. Pinning does not launch or unsnooze anything.",
            target.PinOrder?.ToString(CultureInfo.InvariantCulture) ?? "0",
            text => int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out rank) ? null :
                "Rank must be a nonnegative whole number no larger than 2147483647.");
        if (input != null)
            SendAction(InboxViewerModel.QueueRequest(target, InboxQueueOperation.Pin, pinOrder: rank));
    }

    private void Snooze(InboxQueueRow target)
    {
        var until = default(DateTimeOffset);
        var input = Prompt("Snooze selected item", InboxViewerDisplay.Identity(target) +
            "\n\nChoose a duration: 30m, 2h, 1d or 1w; up to 365 days. New signals remain pending.", "1d",
            text => InboxViewerModel.TrySnoozeDuration(text, DateTimeOffset.UtcNow, out until, out var error) ? null : error);
        if (input != null)
            SendAction(InboxViewerModel.QueueRequest(target, InboxQueueOperation.Snooze, snoozedUntil: until));
    }

    private void Complete(InboxQueueRow target, InboxQueueOperation operation)
    {
        var reason = Prompt(operation == InboxQueueOperation.MarkDone ? "Mark handled" : "Dismiss",
            InboxViewerDisplay.Identity(target) + "\n\nRequired reason for this local queue change. This does not mark a GitHub notification read.",
            "", RequiredReason);
        if (reason != null)
            SendAction(InboxViewerModel.QueueRequest(target, operation, note: reason.Trim()));
    }

    private void InspectItem(InboxQueueRow target)
    {
        var revision = _model.QueryRevision;
        SendOperation(new InboxRpcRequest { Operation = InboxRpcOperation.GetItem, ItemId = target.Id }, response =>
        {
            if (response.Item == null || response.Item.Id != target.Id)
            {
                ShowText("Invalid item response", "The manager returned a missing or mismatched item. No details were applied.");
                return;
            }
            if (_model.SelectedId != target.Id || _model.QueryRevision != revision)
            {
                _model.Notice = $"Details arrived for {target.Id} after selection changed; select it again to inspect.";
                return;
            }
            ShowText("Full item evidence", InboxViewerDisplay.Evidence(target, response.Item,
                Engagement(response.Item.ActiveEngagementId), DateTimeOffset.UtcNow));
        });
    }

    private bool HasWorker(InboxQueueRow target)
    {
        if (target.ActiveEngagementId != null)
            return true;
        ShowText("No current worker", InboxViewerDisplay.Identity(target) +
            "\n\nNo current engagement ID was returned. Inspect action history or use Inspect an engagement by ID.");
        return false;
    }

    private void InspectWorker(InboxQueueRow target)
    {
        if (!HasWorker(target))
            return;
        SendOperation(InboxViewerModel.WorkerRequest(target, InboxRpcOperation.GetEngagement), response =>
        {
            if (response.Engagement is not { } engagement || engagement.Id != target.ActiveEngagementId || engagement.ItemId != target.Id)
                ShowText("Invalid worker response", "The manager returned a missing or mismatched engagement.");
            else
                ShowText("Worker inspection", InboxViewerDisplay.Identity(target) + "\n\n" + InboxViewerDisplay.Worker(engagement));
        });
    }

    private void InspectEngagementId()
    {
        var id = Prompt("Inspect engagement by ID", "Enter an exact engagement ID from local action history. Inspection cannot launch or resume it.",
            "", text => string.IsNullOrWhiteSpace(text) ? "An engagement ID is required." : null);
        if (id == null)
            return;
        id = id.Trim();
        SendOperation(new InboxRpcRequest { Operation = InboxRpcOperation.GetEngagement, EngagementId = id }, response =>
        {
            if (response.Engagement is not { } engagement || engagement.Id != id)
                ShowText("Invalid worker response", "The manager returned a missing or mismatched engagement.");
            else
                ShowText("Worker inspection", InboxViewerDisplay.Worker(engagement));
        });
    }

    private void ResumeWorker(InboxQueueRow target)
    {
        if (HasWorker(target) && Confirm("Resume this worker?",
                InboxViewerDisplay.Identity(target) + $"\nEngagement: {InboxViewerDisplay.Sanitize(target.ActiveEngagementId)}\n\n" +
                "Use the existing worker tab if it is still open. Resume asks the manager to open a tab for the same worker session; " +
                "it must not be used to create a duplicate interactive session. This does not approve GitHub writes.", "Resume tab"))
            SendAction(InboxViewerModel.WorkerRequest(target, InboxRpcOperation.ResumeWorker, userApproved: true));
    }

    private void CancelWorker(InboxQueueRow target)
    {
        if (!HasWorker(target))
            return;
        var reason = Prompt("Cancel engagement", InboxViewerDisplay.Identity(target) +
            "\n\nRequired reason. This records cancellation only; it does NOT kill the process or close the worker tab.", "", RequiredReason);
        if (reason != null && Confirm("Record engagement cancellation?", InboxViewerDisplay.Identity(target) +
                $"\nEngagement: {InboxViewerDisplay.Sanitize(target.ActiveEngagementId)}\n\nReason: {InboxViewerDisplay.Sanitize(reason)}\n" +
                "The worker process will NOT be killed. Stop or close its tab separately if necessary.", "Record cancellation"))
            SendAction(InboxViewerModel.WorkerRequest(target, InboxRpcOperation.CancelEngagement, userApproved: true, reason: reason.Trim()));
    }

    private void InspectHistory(InboxQueueRow? target) => SendOperation(
        new InboxRpcRequest { Operation = InboxRpcOperation.History, ItemId = target?.Id }, response =>
        {
            if (response.History == null)
                ShowText("Invalid history response", "The manager returned no history payload.");
            else
                ShowText(target == null ? "All local action history" : "Selected item action history",
                    (target == null ? "" : InboxViewerDisplay.Identity(target) + "\n\n") + InboxViewerDisplay.History(response.History));
        });

    private void OpenSource(InboxQueueRow target)
    {
        try
        {
            using var process = Process.Start(InboxViewerDisplay.BrowserStartInfo(target.Url));
            _model.Notice = $"Sent the validated source URL for {target.Id} to the default browser.";
            Render();
        }
        catch (Exception error) when (error is ArgumentException or Win32Exception or InvalidOperationException or NotSupportedException)
        {
            _model.Notice = $"Could not open the source: {error.Message}";
            Render();
            ShowText("Browser launch failed", InboxViewerDisplay.Sanitize(_model.Notice));
        }
    }

    private void RefreshManager() => SendAction(new InboxRpcRequest { Operation = InboxRpcOperation.Refresh });

    private void StopMonitor()
    {
        if (Confirm("Stop the inbox monitor?",
                "Stop this profile's background ingestion/triage monitor? The durable queue is retained. " +
                "This does not kill worker processes. To leave the monitor running, Cancel and use Quit viewer instead.", "Stop monitor"))
            SendAction(new InboxRpcRequest { Operation = InboxRpcOperation.Stop });
    }

    private void Quit() => Application.RequestStop(_window);

    private void ShowFilter()
    {
        var view = Pick("Inbox view", "The manager filters and sorts every page. All includes uncertain and parked items; no local ranking is applied.",
            ViewLabels, Array.IndexOf(Views, _model.Query.View));
        if (view < 0)
            return;
        var search = Prompt("Search the inbox", "Search item ID, repository, #number, title or triage summary. Empty means no search filter.",
            _model.Query.Search ?? "", _ => null);
        if (search == null)
            return;
        var limit = _model.Query.Limit;
        var size = Prompt("Page size", "Choose 1 through 500 rows per page. Changing filters starts at page 1.",
            limit.ToString(CultureInfo.InvariantCulture),
            text => int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out limit) && limit is >= 1 and <= 500
                ? null : "Page size must be a whole number from 1 through 500.");
        if (size != null)
        {
            _model.SetFilter(Views[view], search, limit);
            Render();
            RequestSnapshot();
        }
    }

    private void ShowPage()
    {
        var page = _model.PageNumber;
        var input = Prompt("Go to page", $"Current page: {_model.PageNumber}. Last displayed total: {_model.Snapshot?.TotalCount ?? 0} items. " +
            "Use page 1 to return to the beginning; pages can become empty while the live queue changes.",
            page.ToString(CultureInfo.InvariantCulture),
            text => int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out page) && page >= 1 &&
                (long)(page - 1) * _model.Query.Limit <= int.MaxValue ? null : "Enter a positive page number within the supported offset range.");
        if (input != null)
            ChangePage(page);
    }

    private void ChangePage(int page)
    {
        if (page < 1)
            return;
        _model.GoToPage(page);
        Render();
        RequestSnapshot();
    }

    private void ShowHelp() => ShowText("Inbox dashboard help",
        "Tab moves focus; arrows/click select an item. Enter or F3 inspects full evidence, never launches.\n" +
        "F2: all/ready/triage/active/watch/history/snoozed/auto views, search, page size. Previous/Next/Page reach every page.\n" +
        "F4: every local queue action, explicit pin rank, snooze duration, handled/dismiss reason, reopen, unsnooze, retry, worker actions, health and stop.\n" +
        "F5: ask the existing manager to refresh. The viewer also reloads snapshots every two seconds; it never polls GitHub itself.\n" +
        "F6: inspect the selected worker. F7: selected item history (all if none selected). F9: all local action history.\n" +
        "F8: open a validated HTTP(S) source URL. F10: quit this viewer without stopping the manager.\n\n" +
        "Engage and Resume require explicit confirmation. Use an existing worker tab instead of Resume if it is still open. " +
        "Cancel records cancellation only and cannot kill the worker. Queue actions do not authorize GitHub writes.\n\n" +
        "Actions use the ID and version captured when their dialog opened, even if rows reorder while you decide. " +
        "A stale-version error reloads the snapshot without repeating the action. If the item leaves the page, selection clears rather than moving to a different item.\n\n" +
        "Disconnected or rejected snapshots retain the last display, visibly marked stale. Missing data is never an empty-success queue. " +
        "All includes parked, uncertain, done, dismissed and snoozed items. Priority/order come from the manager.");

    private static string? RequiredReason(string text) => string.IsNullOrWhiteSpace(text) ? "A reason is required." : null;

    private static Button AddButton(View parent, string text, Pos x, Pos y, Action action)
    {
        var button = Button(text, action);
        button.X = x;
        button.Y = y;
        parent.Add(button);
        return button;
    }

    private static Button Button(string text, Action action)
    {
        var button = new Button { Text = text };
        button.Accepting += (_, args) =>
        {
            args.Cancel = true;
            action();
        };
        return button;
    }

    private static void ShowText(string title, string text)
    {
        using var dialog = new Dialog { Title = title, Width = Dim.Percent(90), Height = Dim.Percent(90) };
        dialog.Add(new TextView { X = 0, Y = 0, Width = Dim.Fill(), Height = Dim.Fill(2), ReadOnly = true, WordWrap = true, Text = text });
        dialog.AddButton(Button("Close", () => Application.RequestStop(dialog)));
        Application.Run(dialog);
    }

    private static bool Confirm(string title, string message, string approveText)
    {
        var approved = false;
        using var dialog = new Dialog { Title = title, Width = Dim.Percent(90), Height = Dim.Percent(80) };
        dialog.Add(new TextView { X = 0, Y = 0, Width = Dim.Fill(), Height = Dim.Fill(2), ReadOnly = true, WordWrap = true, Text = message });
        var cancel = Button("Cancel", () => Application.RequestStop(dialog));
        cancel.IsDefault = true;
        dialog.AddButton(cancel);
        dialog.AddButton(Button(approveText, () =>
        {
            approved = true;
            Application.RequestStop(dialog);
        }));
        Application.Run(dialog);
        return approved;
    }

    private static string? Prompt(string title, string message, string initial, Func<string, string?> validate)
    {
        string? result = null;
        using var dialog = new Dialog { Title = title, Width = Dim.Percent(90), Height = Dim.Percent(85) };
        var description = new TextView
        {
            X = 0, Y = 0, Width = Dim.Fill(), Height = Dim.Fill(6), ReadOnly = true, WordWrap = true, Text = message
        };
        var input = new TextField { X = 0, Y = Pos.Bottom(description), Width = Dim.Fill(), Text = initial };
        var error = new Label { X = 0, Y = Pos.Bottom(input), Width = Dim.Fill(), Height = 2 };
        dialog.Add(description, input, error);
        dialog.AddButton(Button("Cancel", () => Application.RequestStop(dialog)));
        dialog.AddButton(Button("Continue", () =>
        {
            var text = input.Text.ToString();
            var problem = validate(text);
            if (problem != null)
            {
                error.Text = problem;
                return;
            }
            result = text;
            Application.RequestStop(dialog);
        }));
        dialog.Ready += (_, _) => input.SetFocus();
        Application.Run(dialog);
        return result;
    }

    private static int Pick(string title, string message, IReadOnlyList<string> choices, int initial)
    {
        var result = -1;
        using var dialog = new Dialog { Title = title, Width = Dim.Percent(90), Height = Dim.Percent(90) };
        var description = new TextView { X = 0, Y = 0, Width = Dim.Fill(), Height = 4, ReadOnly = true, WordWrap = true, Text = message };
        var list = new ListView { X = 0, Y = Pos.Bottom(description), Width = Dim.Fill(), Height = Dim.Fill(2) };
        list.SetSource(new ObservableCollection<string>(choices));
        list.SelectedItem = Math.Max(0, initial);
        void Choose()
        {
            result = list.SelectedItem;
            Application.RequestStop(dialog);
        }
        list.OpenSelectedItem += (_, _) => Choose();
        dialog.Add(description, list);
        dialog.AddButton(Button("Cancel", () => Application.RequestStop(dialog)));
        dialog.AddButton(Button("Choose", Choose));
        dialog.Ready += (_, _) => list.SetFocus();
        Application.Run(dialog);
        return result;
    }
}
