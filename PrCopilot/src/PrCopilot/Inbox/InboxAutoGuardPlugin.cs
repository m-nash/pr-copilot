// Licensed under the MIT License.

using System.Text;

namespace PrCopilot.Inbox;

/// <summary>
/// A plugin loaded only into auto review workers (through --plugin-dir) whose hook blocks GitHub writes outside the
/// manager's submission. Defense in depth: the worker still runs with the user's credentials.
/// </summary>
internal static class InboxAutoGuardPlugin
{
    private const string Manifest = """
        {
          "name": "inbox-auto-review-guard",
          "version": "1.0.0",
          "description": "Blocks GitHub writes from unattended inbox auto review workers."
        }
        """;

    private const string Hooks = """
        {
          "version": 1,
          "hooks": {
            "preToolUse": [
              {
                "type": "command",
                "matcher": "powershell|bash|write_powershell|write_bash|github-mcp-server-.*|playwright-.*|workiq-.*|pr-copilot-.*",
                "powershell": "& (Join-Path $env:COPILOT_HOOK_DIR 'guard.ps1')",
                "bash": "pwsh -NoProfile -File \"$COPILOT_HOOK_DIR/guard.ps1\"",
                "timeoutSec": 30
              }
            ]
          }
        }
        """;

    internal const string Script = """
        # Blocks GitHub writes from an inbox auto review worker. A failure denies the call.
        $ErrorActionPreference = 'Stop'

        function Test-GitHubWrite([string]$Command) {
            if ($Command -match '(?i)\bgit\b[^\r\n]*\bpush\b') { return $true }
            # Global flags such as --repo can sit between gh and its subcommand.
            if ($Command -match '(?i)\bgh\b[^\r\n]*?\b(pr|issue)\s+(comment|review|edit|close|reopen|merge|ready|create|lock|unlock|develop|transfer|delete|pin|unpin)\b') { return $true }
            if ($Command -match '(?i)\bgh\b[^\r\n]*?\b(release|label|secret|variable|gist|workflow|run|repo|cache|ruleset|project)\s+(create|edit|delete|upload|run|rerun|cancel|set|remove|archive|rename|fork|sync|enable|disable|close|transfer)\b') { return $true }
            if ($Command -match '(?i)\bgh\b[^\r\n]*?\bapi\b') {
                $graph = $Command -match '(?i)\bapi\s+graphql\b'
                if ($graph -and $Command -match '(?i)\bmutation\b') { return $true }
                if (-not $graph -and $Command -match '(?i)(-X|--method)[\s=]*[''"]?(POST|PATCH|PUT|DELETE)\b') { return $true }
                if (-not $graph -and $Command -match '(?i)\s(-f|-F|--field|--raw-field|--input)(?=[\s=])' -and
                    $Command -notmatch '(?i)(-X|--method)[\s=]*[''"]?GET\b') { return $true }
            }
            if ($Command -match '(?i)(api\.github\.com|github\.com/)' -and $Command -match '(?i)\b(POST|PATCH|PUT|DELETE)\b') { return $true }
            return $false
        }

        try {
            if ($env:PR_COPILOT_INBOX_AUTO -ne '1') { exit 0 }
            $buffer = New-Object System.IO.MemoryStream
            [Console]::OpenStandardInput().CopyTo($buffer)
            $payload = [Text.Encoding]::UTF8.GetString($buffer.ToArray()).TrimStart([char]0xFEFF) | ConvertFrom-Json
            $tool = [string]$payload.toolName
            $toolArgs = $payload.toolArgs
            if ($toolArgs -is [string]) { try { $toolArgs = $toolArgs | ConvertFrom-Json } catch { } }
            $reason = $null
            if ($tool -match '^(powershell|bash|write_powershell|write_bash)$') {
                $command = if ($toolArgs -is [string]) { $toolArgs } elseif ($toolArgs.command) { [string]$toolArgs.command } elseif ($toolArgs.input) { [string]$toolArgs.input } else { '' }
                if (Test-GitHubWrite $command) { $reason = 'Auto review workers cannot write to GitHub from the shell. Submit findings with gh_inbox_submit_auto_review.' }
            }
            elseif ($tool -like 'github-mcp-server-*') {
                if ($tool -notmatch '^github-mcp-server-(get|list|search)_') { $reason = 'Auto review workers may only read from GitHub.' }
            }
            elseif ($tool -like 'playwright-*') { $reason = 'Auto review workers do not use the browser.' }
            elseif ($tool -like 'workiq-*') {
                if ($tool -match '(create_entity|update_entity|delete_entity|do_action)$') { $reason = 'Auto review workers do not send messages.' }
            }
            elseif ($tool -like 'pr-copilot-*') {
                if ($tool -notmatch '^pr-copilot-gh_inbox_(report|auto_context|submit_auto_review|get|history|list)$') { $reason = 'Auto review workers only report and submit through the inbox tools.' }
            }
            if ($reason) { [Console]::Out.Write((@{ permissionDecision = 'deny'; permissionDecisionReason = $reason } | ConvertTo-Json -Compress)) }
            exit 0
        }
        catch {
            [Console]::Out.Write((@{ permissionDecision = 'deny'; permissionDecisionReason = "The auto review guard failed, so this call was blocked: $($_.Exception.Message)" } | ConvertTo-Json -Compress))
            exit 0
        }
        """;

    /// <summary>Writes the plugin into the profile and returns its directory for --plugin-dir.</summary>
    public static string Ensure(string profileDirectory)
    {
        var root = Path.Combine(profileDirectory, "auto-review-guard");
        Write(Path.Combine(root, ".claude-plugin", "plugin.json"), Manifest);
        Write(Path.Combine(root, "hooks", "hooks.json"), Hooks);
        Write(Path.Combine(root, "hooks", "guard.ps1"), Script);
        return root;
    }

    private static void Write(string path, string content)
    {
        content = content.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
        if (File.Exists(path) && File.ReadAllText(path) == content)
            return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new UTF8Encoding(false));
    }
}
