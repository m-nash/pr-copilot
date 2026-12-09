// Licensed under the MIT License.

using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace PrCopilot.Inbox;

internal sealed class InboxGitHubCliTransport : IInboxGitHubTransport
{
    private readonly TimeSpan _timeout;
    private readonly int _maxResponseCharacters;

    public InboxGitHubCliTransport(TimeSpan? timeout = null, int maxResponseCharacters = 16 * 1024 * 1024)
    {
        _timeout = timeout ?? TimeSpan.FromSeconds(45);
        if (_timeout <= TimeSpan.Zero || _timeout > TimeSpan.FromMinutes(5))
            throw new ArgumentOutOfRangeException(nameof(timeout));
        ArgumentOutOfRangeException.ThrowIfLessThan(maxResponseCharacters, 1);
        _maxResponseCharacters = maxResponseCharacters;
    }

    public static ProcessStartInfo CreateStartInfo(InboxGitHubRequest request)
    {
        var start = new ProcessStartInfo("gh")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in new[]
        {
            "api", "--hostname", request.Host, "--method", request.Query == null ? "GET" : "POST", "--include",
            "--header", "Accept: application/vnd.github+json", "--header", "X-GitHub-Api-Version: 2022-11-28"
        })
            start.ArgumentList.Add(argument);
        foreach (var header in request.Headers)
        {
            start.ArgumentList.Add("--header");
            start.ArgumentList.Add($"{header.Key}: {header.Value}");
        }
        if (request.Query != null)
        {
            start.ArgumentList.Add("--input");
            start.ArgumentList.Add("-");
        }
        start.ArgumentList.Add("--");
        start.ArgumentList.Add(request.Path);

        // Copilot's injected tokens identify its app, not the user's gh keyring account.
        foreach (var key in start.Environment.Keys.Where(key =>
            new[] { "GH_TOKEN", "GITHUB_TOKEN", "GH_ENTERPRISE_TOKEN", "GITHUB_ENTERPRISE_TOKEN", "GH_DEBUG" }
                .Contains(key, StringComparer.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(key);
        start.Environment["GH_HOST"] = request.Host;
        start.Environment["GH_PROMPT_DISABLED"] = "1";
        start.Environment["GH_NO_UPDATE_NOTIFIER"] = "1";
        start.Environment["GH_NO_EXTENSION_UPDATE_NOTIFIER"] = "1";
        start.Environment["GH_PAGER"] = "";
        start.Environment["NO_COLOR"] = "1";
        return start;
    }

    public async Task<InboxGitHubResponse> SendAsync(InboxGitHubRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_timeout);
        using var process = new Process { StartInfo = CreateStartInfo(request) };
        try
        {
            if (!process.Start())
                throw new InboxGitHubException("Unable to start the GitHub CLI.");
        }
        catch (Win32Exception ex)
        {
            throw new InboxGitHubException("Unable to start gh. Install and authenticate the GitHub CLI before using the inbox.",
                innerException: ex);
        }
        try
        {
            var output = ReadBoundedAsync(process.StandardOutput, _maxResponseCharacters, deadline);
            var error = ReadBoundedAsync(process.StandardError, 65536, deadline);
            if (request.StandardInput is { } input)
                await process.StandardInput.WriteAsync(input.AsMemory(), deadline.Token);
            process.StandardInput.Close();
            await Task.WhenAll(output, error, process.WaitForExitAsync(deadline.Token));
            return ParseResponse(await output, process.ExitCode);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InboxGitHubException("The GitHub read exceeded its timeout or response-size limit.");
        }
        catch (IOException ex)
        {
            throw new InboxGitHubException("Unable to read the complete GitHub CLI response.", innerException: ex);
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    public static InboxGitHubResponse ParseResponse(string output, int exitCode)
    {
        var normalized = output.Replace("\r\n", "\n", StringComparison.Ordinal);
        var separator = normalized.IndexOf("\n\n", StringComparison.Ordinal);
        var headerText = separator >= 0 ? normalized[..separator] : normalized.TrimEnd('\n');
        var lines = headerText.Split('\n');
        var status = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (status.Length < 2 || !status[0].StartsWith("HTTP/", StringComparison.Ordinal) ||
            !int.TryParse(status[1], NumberStyles.None, CultureInfo.InvariantCulture, out var statusCode) ||
            statusCode is < 200 or > 599)
            throw new InboxGitHubException($"gh did not return complete HTTP headers (exit {exitCode}). Check gh authentication.");
        // `gh api` exits non-zero for any non-2xx status (including routine 304/redirects our
        // conditional requests expect), so only a 2xx status paired with a nonzero exit is a
        // genuine sign of a truncated/incomplete response.
        if (exitCode != 0 && statusCode is >= 200 and < 300)
            throw new InboxGitHubException($"gh failed after receiving HTTP {statusCode} (exit {exitCode}); the response is incomplete.",
                statusCode);
        Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon < 1)
                throw new InboxGitHubException("gh returned a malformed HTTP header.", statusCode);
            var name = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            headers[name] = headers.TryGetValue(name, out var old) ? $"{old}, {value}" : value;
        }
        return new(statusCode, separator >= 0 ? normalized[(separator + 2)..] : "", headers);
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, int limit, CancellationTokenSource deadline)
    {
        var result = new StringBuilder();
        var buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), deadline.Token)) > 0)
        {
            if (result.Length > limit - read)
            {
                deadline.Cancel();
                throw new IOException("The GitHub response exceeded the size limit.");
            }
            result.Append(buffer, 0, read);
        }
        return result.ToString();
    }
}
