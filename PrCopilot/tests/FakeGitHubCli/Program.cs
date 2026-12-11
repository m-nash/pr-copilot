// Licensed under the MIT License.

using System.Globalization;
using System.Text;
using System.Text.Json;

// gh writes UTF-8 whatever the console code page is.
Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true });
Console.SetError(new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true });

var captureFile = Environment.GetEnvironmentVariable("PR_COPILOT_TEST_GH_CAPTURE")
    ?? throw new InvalidOperationException("Missing test argument capture file.");
var startupDirectory = Environment.GetEnvironmentVariable("PR_COPILOT_TEST_GH_START_BARRIER");
if (!string.IsNullOrEmpty(startupDirectory) &&
    args is ["api", var startupEndpoint, "--jq", _] &&
    startupEndpoint.EndsWith("/pulls/42", StringComparison.Ordinal))
{
    var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var watcher = new FileSystemWatcher(startupDirectory, "release");
    watcher.Created += (_, _) => released.TrySetResult();
    watcher.EnableRaisingEvents = true;
    var entered = Path.Combine(startupDirectory, Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + ".entered");
    File.WriteAllText(entered + ".tmp", JsonSerializer.Serialize(args));
    File.Move(entered + ".tmp", entered);
    if (File.Exists(Path.Combine(startupDirectory, "release")))
        released.TrySetResult();
    await released.Task.WaitAsync(TimeSpan.FromSeconds(20));
    if (Environment.GetEnvironmentVariable("PR_COPILOT_TEST_GH_START_SUCCESS") == "1")
    {
        var prInfoFile = Environment.GetEnvironmentVariable("PR_COPILOT_TEST_GH_PR_INFO");
        Console.Write(!string.IsNullOrEmpty(prInfoFile)
            ? File.ReadAllText(prInfoFile)
            : """{"title":"Fixture PR","body":"","sha":"fixture-sha","head_branch":"fixture","base_branch":"","url":"https://github.com/owner/repo/pull/42","author":"fixture-author","mergeable":true,"mergeable_state":"clean","state":"open","merged":false}""");
        return 0;
    }
    Console.Error.WriteLine("fixture startup failure");
    return 1;
}

File.AppendAllText(captureFile, JsonSerializer.Serialize(args) + Environment.NewLine);

// Records the host gh was pointed at and which token variables it could read; never the token values.
var environmentCaptureFile = Environment.GetEnvironmentVariable("PR_COPILOT_TEST_GH_ENV_CAPTURE");
if (!string.IsNullOrEmpty(environmentCaptureFile))
{
    string[] tokenVariables = ["GH_TOKEN", "GITHUB_TOKEN", "GH_ENTERPRISE_TOKEN", "GITHUB_ENTERPRISE_TOKEN"];
    File.AppendAllText(environmentCaptureFile, JsonSerializer.Serialize(new
    {
        host = Environment.GetEnvironmentVariable("GH_HOST"),
        tokens = tokenVariables.Where(name => Environment.GetEnvironmentVariable(name) != null).ToArray()
    }) + Environment.NewLine);
}

var routesFile = Environment.GetEnvironmentVariable("PR_COPILOT_TEST_GH_ROUTES");
if (!string.IsNullOrEmpty(routesFile) && args is ["api", var routedEndpoint, .. var routeOptions])
{
    var routes = JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(routesFile))!;
    if (routes.TryGetValue(routedEndpoint.Split('?')[0], out var pages))
    {
        var query = routeOptions is [.., "-f", var field] && field.StartsWith("query=", StringComparison.Ordinal) ? field : null;
        var flags = query == null ? routeOptions : routeOptions[..^2];
        // A route for a --jq call holds gh's already-filtered output.
        if (flags is [] or ["--jq", _])
        {
            Console.Write(pages[0]);
            return 0;
        }

        // gh only follows GraphQL pages when the query declares and uses $endCursor and selects pageInfo.
        if (flags is ["--paginate", "--slurp"] &&
            (query == null || (query.Contains("$endCursor: String", StringComparison.Ordinal) &&
                               query.Contains("after: $endCursor", StringComparison.Ordinal) &&
                               query.Contains("pageInfo", StringComparison.Ordinal))))
        {
            Console.Write("[" + string.Join(",", pages) + "]");
            return 0;
        }

        Console.Error.WriteLine($"Fake gh cannot serve {routedEndpoint} with [{string.Join(' ', flags)}]; " +
            "it supports no flags, --jq, or --paginate --slurp, and GraphQL paging needs $endCursor and pageInfo.");
        return 1;
    }
}

var mergeDirectory = Environment.GetEnvironmentVariable("PR_COPILOT_TEST_GH_MERGE_BARRIER");
if (!string.IsNullOrEmpty(mergeDirectory) && args is ["pr", "merge", "42", "--squash", "--repo", _, ..])
{
    var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var watcher = new FileSystemWatcher(mergeDirectory, "release");
    watcher.Created += (_, _) => released.TrySetResult();
    watcher.EnableRaisingEvents = true;
    var entered = Path.Combine(mergeDirectory, Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + ".entered");
    File.WriteAllText(entered + ".tmp", JsonSerializer.Serialize(args));
    File.Move(entered + ".tmp", entered);
    if (File.Exists(Path.Combine(mergeDirectory, "release")))
        released.TrySetResult();
    await released.Task.WaitAsync(TimeSpan.FromSeconds(20));
    Console.Write("Fixture PR merged.");
    return 0;
}

var resolveDirectory = Environment.GetEnvironmentVariable("PR_COPILOT_TEST_GH_RESOLVE_BARRIER");
if (!string.IsNullOrEmpty(resolveDirectory))
{
    if (args is ["api", "graphql", "-f", var query] && query.Contains("resolveReviewThread", StringComparison.Ordinal))
    {
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watcher = new FileSystemWatcher(resolveDirectory, "release");
        watcher.Created += (_, _) => released.TrySetResult();
        watcher.EnableRaisingEvents = true;
        File.WriteAllText(Path.Combine(resolveDirectory, Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + ".entered"),
            JsonSerializer.Serialize(args));
        if (File.Exists(Path.Combine(resolveDirectory, "release")))
            released.TrySetResult();
        await released.Task.WaitAsync(TimeSpan.FromSeconds(20));
        if (Environment.GetEnvironmentVariable("PR_COPILOT_TEST_GH_RESOLVE_FAIL") == "1")
        {
            Console.Error.WriteLine("fixture resolve failure");
            return 1;
        }
        Console.Write("""{"data":{"resolveReviewThread":{"thread":{"isResolved":true}}}}""");
        return 0;
    }

    if (args is ["api", var replyEndpoint, "-X", "POST", "--input", _] &&
        replyEndpoint.EndsWith("/replies", StringComparison.Ordinal))
    {
        Console.Write("{}");
        return 0;
    }
}

if (Environment.GetEnvironmentVariable("PR_COPILOT_TEST_GH_START_SUCCESS") == "1" &&
    args.Length >= 2 && args[0] == "api")
{
    var response = args[1] switch
    {
        var queryEndpoint when queryEndpoint.EndsWith("/check-runs?per_page=100", StringComparison.Ordinal) => """[{"check_runs":[]}]""",
        var queryEndpoint when queryEndpoint.EndsWith("/status?per_page=100", StringComparison.Ordinal) => """[{"statuses":[]}]""",
        var queryEndpoint when queryEndpoint.EndsWith("/reviews?per_page=100", StringComparison.Ordinal) => """[[{"user":{"login":"Copilot"},"state":"COMMENTED","commit_id":"fixture-sha"}]]""",
        "graphql" => """[{"data":{"repository":{"pullRequest":{"reviewThreads":{"nodes":[]}}}}}]""",
        "user" => "fixture-author",
        _ => null
    };
    if (response != null)
    {
        Console.Write(response);
        return 0;
    }
}

if (args is ["api", var endpoint, "--paginate", "--slurp"] &&
    endpoint.EndsWith("/files?per_page=100", StringComparison.Ordinal))
{
    var responseFile = Environment.GetEnvironmentVariable("PR_COPILOT_TEST_GH_RESPONSE")
        ?? throw new InvalidOperationException("Missing test response file.");
    var exitCode = int.Parse(Environment.GetEnvironmentVariable("PR_COPILOT_TEST_GH_EXIT_CODE") ?? "0", CultureInfo.InvariantCulture);
    var writer = exitCode == 0 ? Console.Out : Console.Error;
    writer.Write(File.ReadAllText(responseFile));
    return exitCode;
}

Console.Error.WriteLine(args is ["pr", "diff", ..]
    ? "accepts at most 1 arg(s), received 2"
    : "Unexpected GitHub CLI command in offline test.");
return 1;
