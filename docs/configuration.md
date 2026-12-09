# Configuration

pr-copilot uses a JSON config file at `~/.copilot/pr-copilot-config.json` for settings. The `--setup` command creates this file automatically with sensible defaults.

## Config File

```json
{
  "autoUpdate": true
}
```

**Location:** `~/.copilot/pr-copilot-config.json`

The file is created automatically by `--setup` if it doesn't exist. Edit it by hand to change settings.

## Available Options

### `autoUpdate` (default: `true`)

Checks for a newer release on GitHub in the background each time the MCP server starts. If a newer version is found:

1. The new binary is downloaded and installed without interrupting the current session
2. The TUI viewer (if running) shows an upgrade banner: `⬆ X.Y.Z available — restart to update`
3. The new version takes effect on next MCP server restart

Auto-update is **enabled by default** — no extra flags needed during install.

**Disable auto-update:**

Edit `~/.copilot/pr-copilot-config.json`:
```json
{
  "autoUpdate": false
}
```

**Re-enable auto-update:**

Set `autoUpdate` back to `true`, or delete the config file (it will be recreated with defaults on next `--setup`).

## Legacy

The `--auto-update` CLI flag is still supported for backward compatibility but is no longer needed. The config file takes precedence for new installs.

## GitHub inbox

Inbox configuration and state are isolated from PR-author monitoring. Each GitHub host/account has its own profile under:

```text
%USERPROFILE%\.copilot\gh-inbox\<host>\<account-id>\
```

The start tool returns the resolved `profileDirectory`. Its `queue.db` stores queue state; do not edit it by hand. An optional `options.json` in the same directory accepts:

```json
{
  "triageConcurrency": 8,
  "pollIntervalSeconds": 60,
  "launchAcknowledgmentSeconds": 120,
  "closedMentionWindowDays": 30,
  "workerCommand": ["copilot"]
}
```

`triageConcurrency` bounds concurrent read-only enrichment and the size of manager triage batches. It does **not** limit the number of different engagement tabs you explicitly approve.

`pollIntervalSeconds` is the local polling interval. A larger GitHub `X-Poll-Interval` or retry/backoff requirement takes precedence, including when requesting a refresh.

`launchAcknowledgmentSeconds` controls when a launch without a worker acknowledgment becomes a visible recovery case. A successful Windows Terminal process exit is not sufficient acknowledgment.

`closedMentionWindowDays` moves merged or closed items to history without model triage unless a personal mention or re-review request arrived within that many days. Items waiting on others move regardless of the window, since their worker already handled those requests. Pinned, snoozed, and engaged items are left alone. `0` disables the rule.

`workerCommand` is the command, plus any leading arguments, that starts engagement tabs; the session, name, directory, and handoff prompt are appended. The default starts `copilot` with normal tool approval prompts. To start workers the way you start Copilot yourself, name your wrapper, for example `["cop"]` for a script that adds `--allow-all-tools` and `--model`. A name that resolves only to a `.cmd` or `.bat` file runs through `cmd.exe`. Workers read untrusted GitHub content, so any permissions this command pre-approves apply to that content too.

Values must be positive integers, except `closedMentionWindowDays`, which may be `0`, and `workerCommand`, which is a nonempty array of strings without semicolons. Unknown options and malformed configuration are errors, not silent defaults. Changes apply when starting a new owning manager. Missing `options.json` uses the defaults above.

### Auto review

`autoReview` turns on [unattended reviews](inbox.md#auto-review) of pull requests that match a rule. It is off by default, and unlike the options above, the manager re-reads it whenever `options.json` changes; an invalid file pauses auto review until it is fixed.

```json
{
  "workerCommand": ["cop"],
  "autoReview": {
    "enabled": true,
    "post": true,
    "rules": [
      {
        "name": "autopr",
        "authors": ["azure-sdk-automation"],
        "titlePattern": "^\\[AutoPR [^\\]]+\\]-generated-from-SDK Generation - \\.NET",
        "repositories": ["Azure/azure-sdk-for-net"]
      }
    ],
    "model": "claude-opus-5.5",
    "reasoningEffort": "max",
    "maxConcurrent": 1,
    "maxAttemptsPerSignal": 2,
    "maxComments": 30,
    "wallClockMinutes": 60,
    "automatedReviewWaitMinutes": 30,
    "discoveryIntervalMinutes": 10,
    "automatedReviewWorkflows": ["Copilot code review", "Pull Request Re-Review", "Management Naming Review", "Azure .NET Provisioning SDK PR Review"],
    "automatedReviewers": ["copilot-pull-request-reviewer"]
  }
}
```

- `rules` match a pull request only when its author is one of `authors` (a GitHub bot login), its title matches `titlePattern`, which must be anchored with `^`, and its repository is listed. Enabling auto review requires at least one rule.
- `post: false` reviews and saves drafts without posting. `maxAiCredits` (optional) caps each worker session, and `maxPerDay` (optional) caps reviews per rolling 24 hours; neither is set by default.
- `model` and `reasoningEffort` are appended after `workerCommand`, so they override a wrapper's own `--model`. `reasoningEffort` is one of `none`, `minimal`, `low`, `medium`, `high`, `xhigh`, or `max`.
- `automatedReviewWorkflows` and `automatedReviewers` name the GitHub Actions workflows and bot reviewers whose in-progress reviews delay auto review.

Headless workers also get `--allow-all-tools --allow-all-paths --no-ask-user` from the launcher, because nobody can approve a prompt.

### Network restrictions

If the profile directory contains `network-restrictions.md`, every worker handoff starts with its text, and workers must include it in every subagent prompt, because child sessions don't inherit it. Use it for hosts the machine can't or mustn't reach, and what to use instead. The file is read each time a handoff is written; without it, handoffs carry no restrictions.

Profiles are local to this machine. There is no startup task, service, or cross-machine synchronization. Manager session handoffs and worker outcomes stay in their respective Copilot `session-state` directories; keep those artifacts while their engagements are tracked. See [inbox usage](inbox.md).
