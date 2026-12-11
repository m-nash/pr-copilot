// Licensed under the MIT License.

using System.Diagnostics;
using System.Text.Json;
using PrCopilot.Services;

namespace PrCopilot.StateMachine;

/// <summary>
/// Executes deterministic GitHub CLI commands that don't require LLM involvement.
/// Used by MonitorFlowTools when the state machine returns action="auto_execute".
/// </summary>
public static class GitHubCliExecutor
{
    /// <summary>
    /// Resolve a review thread via GraphQL mutation.
    /// </summary>
    public static async Task<(bool success, string output)> ResolveThreadAsync(GitHubRepo repo, string threadId)
    {
        var query = $"mutation {{ resolveReviewThread(input: {{threadId: \\\"{threadId}\\\"}}) {{ thread {{ isResolved }} }} }}";
        return await RunGhAsync($"api graphql -f query=\"{query}\"", repo.Host);
    }

    /// <summary>
    /// Re-request a review from a specific user via the GitHub API.
    /// </summary>
    public static async Task<(bool success, string output)> RequestReviewAsync(GitHubRepo repo, int prNumber, string reviewer)
    {
        return await RunGhAsync($"api repos/{repo.Owner}/{repo.Name}/pulls/{prNumber}/requested_reviewers -X POST -f \"reviewers[]={reviewer}\"", repo.Host);
    }

    /// <summary>
    /// Merge a PR using squash merge, only while its head is still the evaluated commit.
    /// </summary>
    public static async Task<(bool success, string output)> MergePrAsync(GitHubRepo repo, int prNumber, string headSha)
    {
        return await RunGhAsync($"pr merge {prNumber} --squash --repo {repo.Owner}/{repo.Name}{MatchHeadCommit(headSha)}", repo.Host);
    }

    // A commit pushed after the PR was evaluated must never be merged unchecked; GitHub rejects the merge if the head moved.
    private static string MatchHeadCommit(string headSha) =>
        string.IsNullOrWhiteSpace(headSha) ? "" : $" --match-head-commit {headSha}";

    /// <summary>
    /// Post a reply to an existing review comment thread via the REST API.
    /// This ensures the reply appears in the correct thread instead of as a top-level PR comment.
    /// </summary>
    public static async Task<(bool success, string output)> PostThreadReplyAsync(
        GitHubRepo repo, int prNumber, long commentId, string body)
    {
        var tempFile = "";
        try
        {
            // Encode as a temp file to avoid shell escaping issues
            tempFile = Path.GetTempFileName();
            var json = System.Text.Json.JsonSerializer.Serialize(new { body });
            await File.WriteAllTextAsync(tempFile, json);
            return await RunGhAsync(
                $"api repos/{repo.Owner}/{repo.Name}/pulls/{prNumber}/comments/{commentId}/replies -X POST --input \"{tempFile}\"", repo.Host);
        }
        catch (Exception ex)
        {
            DebugLogger.Error("GhCli", ex);
            return (false, ex.Message);
        }
        finally
        {
            if (!string.IsNullOrEmpty(tempFile))
                try { File.Delete(tempFile); } catch { }
        }
    }

    /// <summary>
    /// Merge a PR using squash merge with --admin flag to bypass branch protection, only while its head is still the evaluated commit.
    /// </summary>
    public static async Task<(bool success, string output)> MergePrAdminAsync(GitHubRepo repo, int prNumber, string headSha)
    {
        return await RunGhAsync($"pr merge {prNumber} --squash --admin --repo {repo.Owner}/{repo.Name}{MatchHeadCommit(headSha)}", repo.Host);
    }

    /// <summary>
    /// Fetch the content of a file at a specific ref (e.g., PR head branch).
    /// Returns the raw file content, truncated around the target line if specified.
    /// </summary>
    public static async Task<(bool success, string output)> FetchFileContentAsync(
        GitHubRepo repo, string filePath, string @ref, int? aroundLine = null, int contextLines = 50)
    {
        // Escape each path segment individually to preserve '/' separators
        var escapedPath = string.Join("/", filePath.Split('/').Select(Uri.EscapeDataString));
        var (success, content) = await RunGhAsync(
            $"api \"repos/{repo.Owner}/{repo.Name}/contents/{escapedPath}?ref={Uri.EscapeDataString(@ref)}\" --jq .content", repo.Host);
        if (!success)
            return (false, content);

        // Content is base64-encoded
        try
        {
            var decoded = System.Text.Encoding.UTF8.GetString(
                Convert.FromBase64String(content.Trim().Replace("\r", "").Replace("\n", "")));

            if (aroundLine.HasValue && aroundLine.Value > 0)
            {
                var lines = decoded.Split('\n');
                var start = Math.Max(0, aroundLine.Value - contextLines - 1);
                var end = Math.Min(lines.Length, aroundLine.Value + contextLines);
                var numbered = lines[start..end]
                    .Select((line, i) => $"{start + i + 1}: {line}");
                return (true, string.Join("\n", numbered));
            }

            // No specific line requested; truncate large files to keep prompts bounded
            const int maxChars = 8000;
            if (decoded.Length > maxChars)
                decoded = decoded[..maxChars] + "\n... [truncated]";

            return (true, decoded);
        }
        catch
        {
            return (false, "Failed to decode file content");
        }
    }

    /// <summary>
    /// Fetch the diff for a specific file in a PR.
    /// </summary>
    public static async Task<(bool success, string output)> FetchPrFileDiffAsync(
        GitHubRepo repo, int prNumber, string filePath)
    {
        var (success, response) = await RunGhAsync(
            $"api \"repos/{repo.Owner}/{repo.Name}/pulls/{prNumber}/files?per_page=100\" --paginate --slurp", repo.Host);
        if (!success)
            return (false, response);

        try
        {
            using var document = JsonDocument.Parse(response);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                throw new JsonException("Expected an array of PR file pages.");

            var files = document.RootElement.EnumerateArray().SelectMany(page =>
            {
                if (page.ValueKind != JsonValueKind.Array)
                    throw new JsonException("Expected each PR file page to be an array.");
                return page.EnumerateArray();
            }).ToArray();
            if (files.Any(file => file.ValueKind != JsonValueKind.Object))
                throw new JsonException("Expected each PR file to be an object.");

            bool MatchesPath(JsonElement file, string propertyName) =>
                file.TryGetProperty(propertyName, out var name) &&
                name.ValueKind == JsonValueKind.String &&
                name.GetString() == filePath;

            var file = files.FirstOrDefault(file => MatchesPath(file, "filename"));
            if (file.ValueKind == JsonValueKind.Undefined)
                file = files.FirstOrDefault(file => MatchesPath(file, "previous_filename"));

            var diff = file.ValueKind != JsonValueKind.Undefined &&
                file.TryGetProperty("patch", out var patch) &&
                patch.ValueKind == JsonValueKind.String
                    ? patch.GetString()
                    : null;
            if (string.IsNullOrEmpty(diff))
            {
                var message = $"No textual patch available for {filePath} in PR #{prNumber}.";
                DebugLogger.Log("GhCli", message);
                return (false, message);
            }

            if (diff.Length > 5000)
                diff = diff[..5000] + "\n... [truncated]";

            return (true, diff);
        }
        catch (JsonException ex)
        {
            DebugLogger.Error("GhCli", ex);
            return (false, $"Failed to parse PR file diffs: {ex.Message}");
        }
    }

    /// <summary>
    /// Push an empty commit to the PR's head branch via Git Data API.
    /// This triggers a fresh CI run without any code changes.
    /// </summary>
    public static async Task<(bool success, string output)> PushEmptyCommitAsync(GitHubRepo repo, string branch, string headSha)
    {
        // 1. Get the tree SHA from the current HEAD commit
        var (treeSuccess, treeJson) = await RunGhAsync(
            $"api repos/{repo.Owner}/{repo.Name}/git/commits/{headSha} --jq .tree.sha", repo.Host);
        if (!treeSuccess)
            return (false, $"Failed to get tree SHA: {treeJson}");

        var treeSha = treeJson.Trim();

        // 2. Create a new commit with the same tree (empty commit)
        var (commitSuccess, commitJson) = await RunGhAsync(
            $"api repos/{repo.Owner}/{repo.Name}/git/commits -X POST " +
            $"-f \"message=Trigger new CI run\" " +
            $"-f \"tree={treeSha}\" " +
            $"-f \"parents[]={headSha}\"", repo.Host);
        if (!commitSuccess)
            return (false, $"Failed to create commit: {commitJson}");

        // Parse new commit SHA
        string newSha;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(commitJson);
            newSha = doc.RootElement.GetProperty("sha").GetString() ?? "";
        }
        catch
        {
            return (false, $"Failed to parse commit response: {commitJson}");
        }

        // 3. Update the branch ref to point to the new commit
        var (updateSuccess, updateJson) = await RunGhAsync(
            $"api repos/{repo.Owner}/{repo.Name}/git/refs/heads/{branch} -X PATCH -f \"sha={newSha}\"", repo.Host);
        if (!updateSuccess)
            return (false, $"Failed to update branch ref: {updateJson}");

        return (true, $"Empty commit {newSha[..7]} pushed to {branch}");
    }

    private static async Task<(bool success, string output)> RunGhAsync(string arguments, string host)
    {
        DebugLogger.Log("GhCli", $"Running: gh {arguments} (host: {host})");
        try
        {
            var psi = GitHubCli.CreateStartInfo(arguments, host);

            using var process = Process.Start(psi);
            if (process == null)
                return (false, "Failed to start gh process");

            process.StandardInput.Close(); // signal EOF so gh doesn't wait on stdin

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var stdoutTask = process.StandardOutput.ReadToEndAsync(cts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(cts.Token);

            try
            {
                await Task.WhenAll(stdoutTask, stderrTask);
                await process.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                DebugLogger.Error("GhCli", $"TIMEOUT after 30s: gh {arguments}");
                try { process.Kill(); } catch { }
                return (false, $"gh CLI timed out after 30s");
            }

            var stdout = stdoutTask.Result;
            var stderr = stderrTask.Result;

            var success = process.ExitCode == 0;
            var output = success ? stdout.Trim() : $"{stderr.Trim()} {stdout.Trim()}".Trim();
            DebugLogger.Log("GhCli", $"Exit={process.ExitCode}, output={Truncate(output, 200)}");
            return (success, output);
        }
        catch (Exception ex)
        {
            DebugLogger.Error("GhCli", ex);
            return (false, ex.Message);
        }
    }

    private static string Truncate(string text, int maxLength) =>
        text.Truncate(maxLength);
}
