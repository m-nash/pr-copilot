# pr-copilot

An MCP server that monitors GitHub pull requests through GitHub Copilot CLI. It provides a state machine-driven monitoring loop with an optional TUI dashboard viewer.

## Features

- **Automated PR monitoring** — polls PR status (CI checks, reviews, comments, merge conflicts)
- **State machine architecture** — deterministic C# logic drives all decisions; the LLM agent is a thin executor
- **TUI dashboard** — live Terminal.Gui viewer with CI status, comments, approvals, progress bars, and deep links
- **Comment handling** — address, explain, or ignore review comments one-by-one or in batch
- **Auto mode** — handles comments, CI failures, merge conflicts, and merging without prompting; decides each comment from evidence and hands back anything it can't settle or verify
- **CI failure investigation** — analyze failed check logs, suggest fixes, rerun failed jobs via Azure DevOps
- **Merge conflict handling** — fetches and merges the latest target branch into the PR branch with git-workflow approvals and a normal push; no rebasing or force-pushes
- **Auto-merge** — squash merge when approved + CI green (with admin override option)
- **Stale approval reminders** — optionally message prior approvers when CI is green after new commits, using any messaging capability available to the agent
- **After-hours awareness** — pauses polling during off-hours, resumes automatically
- **GitHub engagement inbox** — durable notification triage for other people's PRs and issue mentions, with a priority queue and explicitly approved per-item Copilot tabs

## Requirements

- [GitHub CLI (`gh`)](https://cli.github.com/) — authenticated with repo access. To monitor PRs on another GitHub host, such as GitHub Enterprise Cloud (`msft.ghe.com`) or GitHub Enterprise Server, also run `gh auth login --hostname <host>`.
- [GitHub Copilot CLI](https://docs.github.com/en/copilot/github-copilot-in-the-cli)

### Platform support

| Platform | MCP Server | TUI Viewer |
|----------|-----------|------------|
| Windows (x64) | ✅ | ✅ Requires [Windows Terminal](https://aka.ms/terminal) |
| macOS (x64) | ✅ | ✅ Launches in iTerm (if installed) or Terminal.app |
| macOS (Apple Silicon) | ✅ | ✅ Launches in iTerm (if installed) or Terminal.app |

The MCP server and all PR monitoring features work on both platforms. The TUI dashboard viewer opens in a separate terminal window (Windows Terminal on Windows, iTerm/Terminal.app on macOS).

### For building from source

- [Stable .NET 10 SDK](https://dotnet.microsoft.com/download)

### Optional

- **Playwright MCP server** — enables clicking "Rerun failed jobs" in Azure DevOps UI. Without it, the tool falls back to triggering new builds via empty commits.

## Installation

### Quick install (PowerShell 7+)

```powershell
# Downloads the correct binary for your platform and runs --setup
irm https://raw.githubusercontent.com/m-nash/pr-copilot/main/install.ps1 | iex
```

### From published binary

Download the latest release for your platform from [GitHub Releases](https://github.com/m-nash/pr-copilot/releases), extract it, then run setup:

```powershell
# Windows
PrCopilot.exe --setup

# macOS
chmod +x PrCopilot
./PrCopilot --setup
```

`--setup` will:
1. Install the `pr-monitor` and `gh-inbox` skills under `~/.copilot/skills/`
2. Register the MCP server in `~/.copilot/mcp-config.json`

### From source

```bash
git clone https://github.com/m-nash/pr-copilot.git
cd pr-copilot

# Build and install using the dev script (auto-detects platform)
./Install-Debug.ps1
```

Or manually:

```powershell
# Windows
dotnet publish PrCopilot/src/PrCopilot/PrCopilot.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o ~/.copilot/mcp-servers/pr-copilot

# macOS (Apple Silicon)
dotnet publish PrCopilot/src/PrCopilot/PrCopilot.csproj -c Release -r osx-arm64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o ~/.copilot/mcp-servers/pr-copilot

# Then run setup
~/.copilot/mcp-servers/pr-copilot/PrCopilot --setup
```

### Optional: Playwright MCP

For full CI rerun automation (clicking "Rerun failed jobs" in Azure DevOps):

```powershell
copilot -i "mcp add playwright -- npx -y @playwright/mcp@latest --browser msedge"
```

## Usage

In any Copilot CLI session with a PR checked out:

```
> monitor the pr
> monitor this pr https://github.com/owner/repo/pull/123
> monitor pr 456
> monitor the pr in auto mode
```

The `pr-monitor` skill activates automatically on:
- `git push` to a branch with an open PR
- "monitor the PR", "watch the PR", "check PR status", etc.
- A direct PR link or PR number (assumes the current repo)

PRs on other GitHub hosts work the same way; the agent passes the PR URL's hostname as `host`. "Monitor all my PRs" covers github.com only. Every `gh` call for a PR is pinned to its host, and outside github.com pr-copilot removes token environment variables (`GH_TOKEN`, `GITHUB_TOKEN`, `GH_ENTERPRISE_TOKEN`, `GITHUB_ENTERPRISE_TOKEN`) so `gh` uses only the credentials stored for that host. This keeps the github.com token the Copilot CLI injects from being sent anywhere else.

### What happens

1. **pr_monitor_start** — fetches PR info, launches the TUI viewer, begins polling
2. **Polling loop** — checks CI status, reviews, comments every 30–120 seconds. Comments from CI bots are skipped, except review threads from GitHub Actions workflows (posted as `github-actions[bot]`), such as an automated re-review.
3. **Terminal state detected** — the state machine presents choices to you:
   - 💬 New comment → Address / Explain / Handle myself
   - ❌ CI failure → Investigate / Re-run failed / Handle myself
   - ✅ Approved + CI green → Merge / Wait for more approvals
   - ⚠️ Merge conflict → Handle myself

   Every prompt also offers **Other (type your request)**, which opens a text box for anything else.
4. **After your action** — monitoring resumes automatically. A merge re-reads the PR first; if anything changed since the prompt, such as a new review thread, you get a prompt for the PR as it is now instead of the merge.

### Auto mode

Auto mode is for leaving a PR unattended. Ask for it when you start monitoring, or pick **Switch to auto mode** in any monitor prompt. Turning it on gives standing approval, for that PR, to commit, push (never force-push), open follow-up issues, post and resolve review replies, re-request reviews, and merge. Turning it off revokes that approval for unfinished work, and comment results it hasn't posted wait for your confirmation. If your Copilot instructions require approval for those actions, add an exception for auto mode.

- **Comments** — one agent task handles every new comment, with one commit per fix and a single push. The agent checks each comment against the code before choosing an action: it fixes problems it confirms belong in the PR, pushes back on non-issues, opens a linked follow-up issue for legitimate out-of-scope requests, and answers questions. Every decision must cite evidence (a test result, build or analyzer output, or a pinned permalink or doc), and comments the evidence doesn't settle come back to you. Before posting, the server confirms each decision includes evidence, each fix commit is on the PR, and each follow-up issue exists. Anything that fails comes back to you as a normal prompt with the reason.
- **CI failures** — the agent investigates, then auto mode applies the suggested code fix, reruns infrastructure failures, or starts a fresh build.
- **Merge conflicts** — merges the latest target branch, without rebasing.
- **Approved and green** — squash-merges once no reviewer still owes a reply to auto mode's pushback. If a branch policy rejects the merge, auto mode retries after approvals, checks, or commits change, and every 15 minutes otherwise; it never uses `--admin`.
- **Stale approvals** — re-requests review on GitHub instead of sending a message.

Each CI or conflict action runs at most once per commit, and after two automatic pushes in a row without green CI, auto mode asks you. It acts only on threads from the repository's owners, members, and collaborators (and Copilot's reviewer), because anyone can comment on a public PR; other threads come back to you. That includes threads from GitHub Actions workflows, which can restate anyone's comment. It stops replying on a thread after two replies and hands it to you. It doesn't re-request reviews from bots, which would loop. Threads it hands back stay with you until someone replies on them.

Starting monitoring again reconnects to an active session but initializes a fresh session after a monitor has stopped. Before `ready` shows a pending prompt again, it re-reads the PR: a prompt that still describes the PR is re-presented, and otherwise you get a prompt for the PR as it is now. A prompt in the middle of a comment or CI flow counts as changed only when the thread or failing checks it is about changed, so the flow's own replies and pushes don't discard it. A pending task returns `resume_pending_task` with the original action and reconciliation instructions; `ready` never marks work complete or automatically repeats a GitHub write. This also applies to multi-PR monitoring. After pushing a fix, reconnect and report the original task's completion event rather than resetting the monitor or reapplying completed work. Pending actions are retained for the lifetime of the MCP server, not across server restarts.

Concurrent starts for the same PR share one initialization with independently cancelable waits. Canceling a wait does not abort the shared startup, while an already-canceled request creates no work. Reviewer-comment explanations fetch the matching file patch across all PR file pages and use a 4,096-token sampling budget, with one 8,192-token retry if the response JSON is incomplete or invalid. If neither attempt yields a usable explanation, the agent receives the `explain_comment` task instead of an error prompt.

### CLI flags

| Flag | Description |
|------|-------------|
| `--setup` | Install SKILL.md and register MCP server |
| `--update` | Self-update to the latest GitHub release |
| `--version` | Print version and exit |
| `--viewer --pr N --log PATH --trigger PATH` | Launch TUI viewer (internal use) |
| `--inbox-viewer --profile PATH` | Open an existing inbox dashboard without starting monitoring |
| `--inbox-wait --profile PATH` | Wait until the inbox manager has new work, then exit; the `gh-inbox` skill runs it as a background shell |
| `--inbox-check --session-folder PATH` | Verify inbox SQLite persistence and embedded skills in session-local fixtures, without GitHub access |

## GitHub engagement inbox

The `gh-inbox` skill manages requests for **your engagement**, rather than PRs you authored:

```text
start monitoring my GitHub inbox
show the full inbox queue
show parked review requests
pop inbox
engage the item for owner/repo#123
stop inbox monitoring
```

The manager imports available notifications, including read ones. Merged or closed items without a recent personal mention go straight to history, and the rest are triaged in compact batches of up to eight. Personal mentions and new re-review requests after your earlier review rank highly. Current CODEOWNERS provenance, context, urgency, and outstanding age inform other priorities. Uncertainty remains visible instead of silently discarding requests.

**Triage never launches work automatically.** Select any item in the live dashboard or manager conversation and approve engagement. A durable handoff opens a separate interactive Copilot session in Windows Terminal; the manager stays focused on its queue. Workers use the local review skill for PR feedback or issue guidelines and report their outcomes back to the queue. Launch approval is not approval to post to GitHub.

The one exception is opt-in **auto review**: pull requests that match a rule you configure (an exact bot author, an anchored title pattern, and a repository) get an unattended GA-readiness review in a hidden worker, and the manager posts its non-duplicate findings as one `COMMENT` review. A review with no findings goes to your ready queue for approval instead, once no review thread on the pull request is unresolved. See [auto review](docs/inbox.md#auto-review).

Your own rules live in your inbox profile, not in the code: matching rules in `options.json`, which can auto review pull requests, review the ones people ask for in a Teams channel, or ignore them (for example, sync pull requests verified as exact copies of their source), judgment-based triage guidance in `triage-rules.md`, and personal review/repository-access steps in `review-instructions.md`. No channels or contacts are enabled by default. Ask the manager to add a rule. See [rules](docs/configuration.md#rules).

SQLite state survives manager restarts. Monitoring runs only while the owning manager is open; a resumed manager reconciles worker results and catches up. Queue actions do not mark GitHub notifications read or unsubscribe from threads. Your own PRs remain the responsibility of `pr-monitor`.

The inbox dashboard and engagement launcher currently require Windows Terminal. Existing PR-monitor platform support is unchanged. See [inbox usage and recovery](docs/inbox.md) and [configuration](docs/configuration.md).

### Configuration

pr-copilot supports optional configuration through the `args` array in `mcp-config.json`. See [docs/configuration.md](docs/configuration.md) for available options.

## Architecture

```
+---------------+    MCP/JSON-RPC     +--------------------+
|  Copilot CLI  |<------------------->|   PrCopilot.exe    |
|   (Agent)     |                     |   (MCP Server)     |
+---------------+                     +--------------------+
                                      |   State Machine    |
                                      |  (C# transitions)  |
                                      +--------------------+
                                      |  GitHub CLI (gh)   |
                                      |   (API calls)      |
                                      +---------+----------+
                                                | log file
                                      +---------v----------+
                                      |    TUI Viewer      |
                                      |   (Terminal.Gui)   |
                                      +--------------------+
```

The state machine (`MonitorTransitions`) makes all decisions deterministically. The LLM agent only:
- Understands code (to address comments)
- Writes replies (to PR threads)
- Analyzes logs (to investigate CI failures)
- Follows instructions (execute what the state machine says)

## Updating

```powershell
# Self-update to the latest release (no need to kill running instances)
PrCopilot --update      # macOS
PrCopilot.exe --update  # Windows
```

The update renames the running binary, extracts the new version, and cleans up on next startup.

## Development

```bash
# Build
dotnet build PrCopilot/PrCopilot.slnx

# Run tests
dotnet test PrCopilot/PrCopilot.slnx
```

### Local install for testing

```powershell
# Build and install without killing running instances (auto-detects platform)
./Install-Debug.ps1
# Then restart your Copilot CLI session
```

### Manual macOS viewer QA (iTerm)

```bash
chmod +x scripts/manual-viewer-mac-test.sh
./scripts/manual-viewer-mac-test.sh
```

The script launches the viewer and feeds realistic `STATUS|`, `TERMINAL|`, `RESUMING|`, and `STOPPED|` log lines so a human can validate live UI updates, section resizing/color changes, terminal-state freeze behavior, and auto-close on stop.
