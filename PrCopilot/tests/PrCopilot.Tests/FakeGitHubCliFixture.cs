// Licensed under the MIT License.

using System.Text.Json;

namespace PrCopilot.Tests;

internal sealed class FakeGitHubCliFixture : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"PrCopilot.Tests-{Guid.NewGuid():N}");
    private readonly Dictionary<string, string?> _originalEnvironment = new();
    private readonly string _responseFile;
    private readonly string _captureFile;
    private readonly string _startupDirectory;
    private readonly string _resolveDirectory;
    private readonly string _mergeDirectory;
    private readonly string _routesFile;
    private readonly string _environmentCaptureFile;
    private readonly Dictionary<string, string[]> _routes = new();
    private bool _disposed;

    public FakeGitHubCliFixture()
    {
        var executableDirectory = AppContext.BaseDirectory;
        var executable = Path.Combine(executableDirectory, OperatingSystem.IsWindows() ? "gh.exe" : "gh");
        Assert.True(File.Exists(executable), $"Fake GitHub CLI was not built: {executable}");

        Directory.CreateDirectory(_directory);
        _responseFile = Path.Combine(_directory, "response.json");
        _captureFile = Path.Combine(_directory, "arguments.jsonl");
        _startupDirectory = Path.Combine(_directory, "startup");
        _resolveDirectory = Path.Combine(_directory, "resolve");
        _mergeDirectory = Path.Combine(_directory, "merge");
        _routesFile = Path.Combine(_directory, "routes.json");
        _environmentCaptureFile = Path.Combine(_directory, "environment.jsonl");
        File.WriteAllText(_responseFile, "[]");

        SetEnvironment("PATH", executableDirectory + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"));
        SetEnvironment("PR_COPILOT_TEST_GH_RESPONSE", _responseFile);
        SetEnvironment("PR_COPILOT_TEST_GH_CAPTURE", _captureFile);
        SetEnvironment("PR_COPILOT_TEST_GH_EXIT_CODE", "0");
        SetEnvironment("PR_COPILOT_TEST_GH_START_BARRIER", "");
        SetEnvironment("PR_COPILOT_TEST_GH_START_SUCCESS", "");
        SetEnvironment("PR_COPILOT_TEST_GH_RESOLVE_BARRIER", "");
        SetEnvironment("PR_COPILOT_TEST_GH_RESOLVE_FAIL", "");
        SetEnvironment("PR_COPILOT_TEST_GH_PR_INFO", "");
        SetEnvironment("PR_COPILOT_TEST_GH_MERGE_BARRIER", "");
        SetEnvironment("PR_COPILOT_TEST_GH_ROUTES", "");
        SetEnvironment("PR_COPILOT_TEST_GH_ENV_CAPTURE", _environmentCaptureFile);
    }

    /// <summary>Sets a variable the fake gh inherits, restoring the original value on dispose.</summary>
    public void SetEnvironmentVariable(string name, string? value)
    {
        _originalEnvironment.TryAdd(name, Environment.GetEnvironmentVariable(name));
        Environment.SetEnvironmentVariable(name, value);
    }

    /// <summary>The GH_HOST and token variable names each fake gh call saw, in call order.</summary>
    public IReadOnlyList<(string? Host, string[] Tokens)> ReadEnvironments()
    {
        if (!File.Exists(_environmentCaptureFile))
            return [];

        var environments = new List<(string? Host, string[] Tokens)>();
        foreach (var line in File.ReadAllLines(_environmentCaptureFile))
        {
            using var entry = JsonDocument.Parse(line);
            environments.Add((entry.RootElement.GetProperty("host").GetString(),
                entry.RootElement.GetProperty("tokens").EnumerateArray().Select(token => token.GetString()!).ToArray()));
        }
        return environments;
    }

    public void Respond(string response, int exitCode = 0)
    {
        File.WriteAllText(_responseFile, response);
        Environment.SetEnvironmentVariable("PR_COPILOT_TEST_GH_EXIT_CODE", exitCode.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Serves <paramref name="pages"/> for an API path (query string ignored) the way gh does:
    /// the first page without flags, or every page with --paginate --slurp.
    /// </summary>
    public void RespondToPages(string path, params string[] pages)
    {
        _routes[path] = pages;
        File.WriteAllText(_routesFile, JsonSerializer.Serialize(_routes));
        Environment.SetEnvironmentVariable("PR_COPILOT_TEST_GH_ROUTES", _routesFile);
    }

    public IReadOnlyList<string[]> ReadRequests() =>
        File.Exists(_captureFile)
            ? File.ReadAllLines(_captureFile).Select(line => JsonSerializer.Deserialize<string[]>(line)!).ToArray()
            : [];

    public void PauseStartupRequests()
    {
        Directory.CreateDirectory(_startupDirectory);
        Environment.SetEnvironmentVariable("PR_COPILOT_TEST_GH_START_BARRIER", _startupDirectory);
    }

    public string DirectoryPath => _directory;

    public void CompleteStartupSuccessfully() =>
        Environment.SetEnvironmentVariable("PR_COPILOT_TEST_GH_START_SUCCESS", "1");

    public void RespondToPrInfo(string response)
    {
        var filename = Path.Combine(_directory, "pr-info.json");
        File.WriteAllText(filename, response);
        Environment.SetEnvironmentVariable("PR_COPILOT_TEST_GH_PR_INFO", filename);
    }

    public IReadOnlyList<string[]> ReadStartupRequests() =>
        Directory.GetFiles(_startupDirectory, "*.entered")
            .Select(file =>
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                return JsonSerializer.Deserialize<string[]>(reader.ReadToEnd())!;
            }).ToArray();

    public Task WaitForStartupRequestsAsync(int count, CancellationToken cancellationToken = default) =>
        WaitForRequestsAsync(_startupDirectory, count, cancellationToken);

    public async Task WaitForPrInfoRequestsAsync(string owner, string repo, int count, CancellationToken cancellationToken = default)
    {
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check()
        {
            try
            {
                if (ReadStartupRequests().Count(request => request[1] == $"repos/{owner}/{repo}/pulls/42") >= count)
                    arrived.TrySetResult();
            }
            catch (IOException) { }
            catch (JsonException) { }
        }
        using var watcher = new FileSystemWatcher(_startupDirectory, "*.entered");
        watcher.Created += (_, _) => Check();
        watcher.Renamed += (_, _) => Check();
        watcher.EnableRaisingEvents = true;
        Check();
        try
        {
            await arrived.Task.WaitAsync(TimeSpan.FromSeconds(3), cancellationToken);
        }
        catch (TimeoutException)
        {
            Check();
            if (!arrived.Task.IsCompleted)
                throw;
        }
    }

    public void PauseResolveRequests()
    {
        Directory.CreateDirectory(_resolveDirectory);
        Environment.SetEnvironmentVariable("PR_COPILOT_TEST_GH_RESOLVE_BARRIER", _resolveDirectory);
    }

    public Task WaitForResolveRequestsAsync(int count, CancellationToken cancellationToken = default) =>
        WaitForRequestsAsync(_resolveDirectory, count, cancellationToken);

    public void ReleaseResolveRequests() =>
        File.WriteAllText(Path.Combine(_resolveDirectory, "release"), "");

    public void FailResolveRequests() =>
        Environment.SetEnvironmentVariable("PR_COPILOT_TEST_GH_RESOLVE_FAIL", "1");

    public void PauseMergeRequests()
    {
        Directory.CreateDirectory(_mergeDirectory);
        Environment.SetEnvironmentVariable("PR_COPILOT_TEST_GH_MERGE_BARRIER", _mergeDirectory);
    }

    public Task WaitForMergeRequestsAsync(int count, CancellationToken cancellationToken = default) =>
        WaitForRequestsAsync(_mergeDirectory, count, cancellationToken);

    public void ReleaseMergeRequests() =>
        File.WriteAllText(Path.Combine(_mergeDirectory, "release"), "");

    private static async Task WaitForRequestsAsync(string directory, int count, CancellationToken cancellationToken)
    {
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check()
        {
            try
            {
                if (Directory.GetFiles(directory, "*.entered").Length >= count)
                    arrived.TrySetResult();
            }
            catch (IOException) { }
        }
        using var watcher = new FileSystemWatcher(directory, "*.entered");
        watcher.Created += (_, _) => Check();
        watcher.Renamed += (_, _) => Check();
        watcher.EnableRaisingEvents = true;
        Check();
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
    }

    public void ReleaseStartupRequests() =>
        File.WriteAllText(Path.Combine(_startupDirectory, "release"), "");

    public void Dispose()
    {
        if (_disposed)
            return;
        foreach (var (name, value) in _originalEnvironment)
            Environment.SetEnvironmentVariable(name, value);
        Directory.Delete(_directory, recursive: true);
        _disposed = true;
    }

    private void SetEnvironment(string name, string value)
    {
        _originalEnvironment.Add(name, Environment.GetEnvironmentVariable(name));
        Environment.SetEnvironmentVariable(name, value);
    }
}
