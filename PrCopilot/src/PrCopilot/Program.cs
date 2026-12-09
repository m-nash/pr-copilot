// Licensed under the MIT License.

using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using PrCopilot.Inbox;
using PrCopilot.Services;
using PrCopilot.Tools;
using PrCopilot.Viewer;

var isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
var exeName = isWindows ? "PrCopilot.exe" : "PrCopilot";
var oldPattern = isWindows ? "PrCopilot.old*.exe" : "PrCopilot.old*";

// Startup cleanup: try to delete old copies left by install/update rename pattern
// Don't fail — other CLI sessions may still be using older versions.
foreach (var old in Directory.GetFiles(AppContext.BaseDirectory, oldPattern)
    .Where(f => !f.EndsWith(".pdb"))) // avoid matching .old.pdb on unix
{
    try { File.Delete(old); } catch { }
}

// --version: print version and exit
if (args.Contains("--version"))
{
    var version = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown";
    Console.WriteLine($"pr-copilot {version}");
    return;
}

// --update: self-update from latest GitHub release
if (args.Contains("--update"))
{
    Console.WriteLine("🔍 Checking for latest release...");
    var tag = await UpdateService.CheckAndApplyUpdate(msg => Console.WriteLine($"  {msg}"), force: true);
    if (tag != null)
    {
        // Run --setup with the new binary to re-register
        Console.WriteLine("⚙️  Running setup...");
        var newExe = Path.Combine(AppContext.BaseDirectory, exeName);
        var setupProcess = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = newExe,
            Arguments = "--setup",
            UseShellExecute = false
        });
        setupProcess?.WaitForExit();

        Console.WriteLine();
        Console.WriteLine($"✅ Updated to {tag}! Restart your Copilot CLI session.");
    }
    return;
}

// --setup: write SKILL.md + mcp-config.json and exit
if (args.Contains("--setup"))
{
    var exePath = Environment.ProcessPath
        ?? Path.Combine(AppContext.BaseDirectory, exeName);
    var copilotHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".copilot");

    var assembly = Assembly.GetExecutingAssembly();
    foreach (var skillPath in SkillInstaller.Install(assembly, copilotHome))
        Console.WriteLine($"✅ SKILL.md → {skillPath}");

    // 2. Update mcp-config.json
    var configPath = Path.Combine(copilotHome, "mcp-config.json");
    JsonObject root;
    if (File.Exists(configPath))
    {
        root = JsonNode.Parse(File.ReadAllText(configPath))?.AsObject() ?? new JsonObject();
    }
    else
    {
        root = new JsonObject();
    }

    var servers = root["mcpServers"]?.AsObject() ?? new JsonObject();
    root["mcpServers"] = servers;

    servers["pr-copilot"] = new JsonObject
    {
        ["command"] = exePath,
        ["args"] = new JsonArray(),
        ["timeout"] = 3600000
    };

    File.WriteAllText(configPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine($"✅ mcp-config.json → {configPath}");
    Console.WriteLine($"   command: {exePath}");

    // 3. Create pr-copilot-config.json with defaults if it doesn't exist
    ConfigService.EnsureConfigExists();
    Console.WriteLine($"✅ pr-copilot-config.json → {ConfigService.GetConfigPath()}");
    Console.WriteLine();
    Console.WriteLine("💡 Optional: Install Playwright MCP for full CI rerun automation:");
    Console.WriteLine("   copilot -i \"mcp add playwright -- npx -y @playwright/mcp@latest --browser msedge\"");
    return;
}

if (args.Contains("--inbox-check"))
{
    var sessionIndex = Array.IndexOf(args, "--session-folder");
    if (sessionIndex < 0 || sessionIndex + 1 >= args.Length)
        throw new ArgumentException("Usage: PrCopilot --inbox-check --session-folder <Copilot-session-directory>");
    Console.WriteLine(InboxLocalCheck.Run(args[sessionIndex + 1]));
    return;
}

if (args.Contains("--inbox-viewer"))
{
    var profileIndex = Array.IndexOf(args, "--profile");
    if (profileIndex < 0 || profileIndex + 1 >= args.Length)
        throw new ArgumentException("Usage: PrCopilot --inbox-viewer --profile <profile-directory>");
    InboxViewer.Run(InboxPaths.ValidateProfile(args[profileIndex + 1]));
    return;
}

if (args.Contains("--inbox-wait"))
{
    var profileIndex = Array.IndexOf(args, "--profile");
    if (profileIndex < 0 || profileIndex + 1 >= args.Length)
        throw new ArgumentException("Usage: PrCopilot --inbox-wait --profile <profile-directory>");
    Environment.ExitCode = await InboxWaiter.RunAsync(InboxPaths.ValidateProfile(args[profileIndex + 1]), Console.Out,
        CancellationToken.None);
    return;
}

if (args.Contains("--inbox-cleanup-signal-bodies"))
{
    var profileIndex = Array.IndexOf(args, "--profile");
    if (profileIndex < 0 || profileIndex + 1 >= args.Length)
        throw new ArgumentException("Usage: PrCopilot --inbox-cleanup-signal-bodies --profile <profile-directory>");
    var profile = InboxPaths.ValidateProfile(args[profileIndex + 1]);
    var account = InboxStore.ReadStoredAccount(profile);
    using var store = new InboxStore(profile, account);
    var dbPath = Path.Combine(profile, "queue.db");
    var beforeFileBytes = new FileInfo(dbPath).Length;
    var results = store.DeduplicateSignalBodies();
    if (results.Count > 0)
        store.Vacuum();
    Console.WriteLine(InboxJson.Serialize(new
    {
        profile,
        itemsChanged = results.Count,
        beforeBytes = results.Sum(r => (long)r.BeforeBytes),
        afterBytes = results.Sum(r => (long)r.AfterBytes),
        beforeFileBytes,
        afterFileBytes = new FileInfo(dbPath).Length,
        items = results
    }));
    return;
}

// Check for --viewer mode
if (args.Contains("--viewer"))
{
    var prIdx = Array.IndexOf(args, "--pr");
    var logIdx = Array.IndexOf(args, "--log");
    var triggerIdx = Array.IndexOf(args, "--trigger");

    if (prIdx < 0 || logIdx < 0 || triggerIdx < 0 ||
        prIdx + 1 >= args.Length || logIdx + 1 >= args.Length || triggerIdx + 1 >= args.Length)
    {
        Console.Error.WriteLine("Usage: PrCopilot --viewer --pr <number> --log <path> --trigger <path>");
        return;
    }

    var prNumber = int.Parse(args[prIdx + 1]);
    var logFile = args[logIdx + 1];
    var triggerFile = args[triggerIdx + 1];
    try { Console.Title = $"PrCopilot Viewer #{prNumber}"; } catch { }

    // Write PID file so the MCP server can detect this viewer is running
    var pidFile = logFile + ".viewer.pid";
    File.WriteAllText(pidFile, Environment.ProcessId.ToString());

    var debugIdx = Array.IndexOf(args, "--debug");
    var debugFile = (debugIdx >= 0 && debugIdx + 1 < args.Length) ? args[debugIdx + 1] : null;

    try
    {
        MonitorViewer.Run(prNumber, logFile, triggerFile, debugFile);
    }
    finally
    {
        try { File.Delete(pidFile); } catch { }
    }
    return;
}

// Normal MCP server mode
try { Console.Title = "PrCopilot MCP Server"; } catch { }

// Set up fallback crash log before anything else
var copilotDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".copilot");
DebugLogger.SetFallbackPath(Path.Combine(copilotDir, "pr-copilot-server.log"));
DebugLogger.Log("Startup", "MCP server starting");

// --auto-update: check for updates in the background (non-blocking)
if (args.Contains("--auto-update") || ConfigService.AutoUpdate)
{
    _ = Task.Run(async () =>
    {
        try
        {
            DebugLogger.Log("AutoUpdate", "Checking for updates...");
            var tag = await UpdateService.CheckAndApplyUpdate(
                msg => DebugLogger.Log("AutoUpdate", msg));
            if (tag != null)
                DebugLogger.Log("AutoUpdate", $"Updated to {tag} — will take effect on next restart");
            else
                DebugLogger.Log("AutoUpdate", "No update available");
        }
        catch (Exception ex)
        {
            DebugLogger.Log("AutoUpdate", $"Update check failed: {ex}");
        }
    });
}

// Global exception handlers — write to log before process dies
AppDomain.CurrentDomain.UnhandledException += (sender, e) =>
{
    DebugLogger.Error("FATAL", (Exception)e.ExceptionObject);
};
TaskScheduler.UnobservedTaskException += (sender, e) =>
{
    DebugLogger.Error("UnobservedTask", e.Exception);
    e.SetObserved();
};

try
{
    var builder = Host.CreateApplicationBuilder(args);

    builder.Logging.ClearProviders();
    builder.Logging.AddConsole(options =>
        options.LogToStandardErrorThreshold = LogLevel.Trace);

    builder.Services.AddMcpServer()
        .WithStdioServerTransport()
        .WithToolsFromAssembly();

    // Declare logging capability so clients accept our notifications/message heartbeats
    builder.Services.Configure<McpServerOptions>(options =>
    {
        options.Capabilities ??= new();
        options.Capabilities.Logging ??= new();
    });

    var app = builder.Build();

    // On shutdown, write STOPPED to all active monitor logs so viewers close gracefully
    var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
    lifetime.ApplicationStopping.Register(() =>
    {
        DebugLogger.Log("Shutdown", "MCP server stopping, notifying viewers");
        MonitorFlowTools.NotifyShutdown();
        InboxRuntime.NotifyShutdown();
    });

    await app.RunAsync();
}
catch (Exception ex)
{
    DebugLogger.Error("Startup", ex);
    throw;
}
