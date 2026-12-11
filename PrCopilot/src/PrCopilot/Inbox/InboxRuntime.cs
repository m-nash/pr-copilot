// Licensed under the MIT License.

using System.Collections.Concurrent;
using PrCopilot.Services;

namespace PrCopilot.Inbox;

internal static class InboxRuntime
{
    private static readonly ConcurrentDictionary<string, InboxHost> Hosts = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim StartGate = new(1, 1);

    public static async Task<InboxStartResult> StartAsync(string host, string sessionFolder, bool showViewer,
        CancellationToken cancellationToken)
    {
        sessionFolder = InboxPaths.ValidateSession(sessionFolder);
        await StartGate.WaitAsync(cancellationToken);
        try
        {
            var github = new InboxGitHubClient();
            var account = await github.GetAccountAsync(host, cancellationToken);
            var profile = InboxPaths.Profile(account);
            if (Hosts.TryGetValue(profile, out var old) && old.IsClosed)
            {
                Hosts.TryRemove(profile, out _);
                await old.DisposeAsync();
            }

            if (!Hosts.ContainsKey(profile))
            {
                var store = new InboxStore(profile, account);
                var optionsPath = Path.Combine(profile, "options.json");
                InboxOptions options;
                try
                {
                    options = File.Exists(optionsPath) ? InboxJson.Deserialize<InboxOptions>(File.ReadAllText(optionsPath)) : new();
                    options.Validate();
                }
                catch
                {
                    store.Dispose();
                    throw;
                }
                var coordinator = new InboxCoordinator(store, github, new CopilotInboxWorkerLauncher(options.WorkerCommand), sessionFolder, options,
                    autoGitHub: new InboxAutoReviewGitHub(),
                    autoLauncher: new HeadlessInboxWorkerLauncher(options.WorkerCommand, InboxAutoGuardPlugin.Ensure(profile)),
                    autoSettings: new InboxAutoReviewSettings(options.EffectiveAutoReview(), optionsPath, options.Rules));
                InboxHost? owner = null;
                try
                {
                    owner = new InboxHost(coordinator);
                }
                catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33)
                {
                    await coordinator.DisposeAsync();
                }
                if (owner != null)
                {
                    try
                    {
                        owner.Start();
                        Hosts[profile] = owner;
                    }
                    catch
                    {
                        await owner.DisposeAsync();
                        throw;
                    }
                }
            }

            var response = await new InboxRpcClient(profile).SendAsync(
                new InboxRpcRequest { Operation = InboxRpcOperation.Snapshot, Query = new InboxQuery { View = "ready", Limit = 10 } },
                cancellationToken);
            if (!response.Success || response.Snapshot == null)
                throw new InvalidOperationException(response.Error ?? "The inbox manager did not return a snapshot.");
            var ownsManager = Hosts.TryGetValue(profile, out var active) && !active.IsClosed &&
                string.Equals(active.Coordinator.ManagerSessionFolder, sessionFolder, StringComparison.OrdinalIgnoreCase);
            string? viewerError = null;
            if (showViewer)
            {
                try { await InboxDashboardLauncher.LaunchAsync(profile, cancellationToken); }
                catch (Exception ex)
                {
                    DebugLogger.Error("InboxViewer", ex);
                    viewerError = ex.Message;
                }
            }
            return new InboxStartResult(ownsManager, profile, response.Snapshot, viewerError,
                ownsManager ? SessionHistoryWarning(sessionFolder) : null);
        }
        finally
        {
            StartGate.Release();
        }
    }

    /// <summary>
    /// Every manager model call resends the session history, so a manager resumed in an already-long session
    /// pays for that history on each triage batch.
    /// </summary>
    internal static string? SessionHistoryWarning(string sessionFolder, long thresholdBytes = 50L * 1024 * 1024)
    {
        var events = new FileInfo(Path.Combine(sessionFolder, "events.jsonl"));
        return events.Exists && events.Length > thresholdBytes
            ? "This Copilot session already has a long history that every manager call resends. Stop here and start the inbox " +
              "manager in a fresh session; default reasoning effort is enough for triage."
            : null;
    }

    public static InboxCoordinator OwnedCoordinator(string profileDirectory)
    {
        var profile = InboxPaths.ValidateProfile(profileDirectory);
        if (!Hosts.TryGetValue(profile, out var host))
            throw new InvalidOperationException("This session does not own the inbox manager. Use queue commands or return to its manager session.");
        return host.Coordinator;
    }

    public static Task<InboxRpcResponse> SendAsync(string profile, InboxRpcRequest request, CancellationToken cancellationToken) =>
        new InboxRpcClient(InboxPaths.ValidateProfile(profile)).SendAsync(request, cancellationToken);

    public static void NotifyShutdown()
    {
        foreach (var entry in Hosts)
        {
            try { entry.Value.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            catch (Exception ex) { DebugLogger.Error("InboxShutdown", ex); }
        }
        Hosts.Clear();
    }
}
