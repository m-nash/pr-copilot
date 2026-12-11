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

### Rules

`rules` holds your own rules. Each rule matches pull requests by exact author logins, a title regex anchored with `^`, and repositories, and names an `action`. The manager re-reads rules whenever `options.json` changes.

```json
{
  "rules": [
    {
      "name": "autopr",
      "action": "autoReview",
      "authors": ["azure-sdk-automation"],
      "titlePattern": "^\\[AutoPR [^\\]]+\\]-generated-from-SDK Generation - \\.NET",
      "repositories": ["Azure/azure-sdk-for-net"]
    },
    {
      "name": "eng-common-sync",
      "action": "ignore",
      "authors": ["azure-sdk-automation"],
      "titlePattern": "^Sync eng/common directory with azure-sdk-tools (for PR (?<pr>\\d+)|repository)$",
      "repositories": ["Azure/azure-sdk-for-net"],
      "mirrorOf": { "repository": "Azure/azure-sdk-tools", "path": "eng/common/" }
    },
    {
      "name": "dotnet-review-requests",
      "action": "autoReview",
      "channel": {
        "teamId": "<your-team-id>",
        "channelId": "<your-channel-id>",
        "displayName": "Review Requests",
        "intervalMinutes": 30,
        "requestFilter": "Include SDK review requests. In the TypeSpec repositories, include only .NET/C# client generator work; exclude unrelated requests."
      },
      "repositories": ["Azure/azure-sdk-for-net", "microsoft/typespec", "Azure/typespec-azure"],
      "engagePaths": ["sdk/core/*/src/**", "sdk/core/*/api/**"]
    }
  ]
}
```

- A rule matches only when the author is one of `authors`, the title matches `titlePattern`, and the repository is listed. Names must be unique.
- `"action": "autoReview"` gives matching pull requests an [unattended review](#auto-review).
- `"action": "ignore"` moves matching open pull requests straight to history, without triage. A person's @mention or review request, or a request in a watched channel, still goes to triage, and pinned, snoozed, or engaged items are left alone. Ignore rules apply before auto review.
- `mirrorOf` (ignore rules only) ignores a pull request only when every file it changes is inside `path` and identical to the same file in `repository`: in the pull request whose number `titlePattern` captures as `(?<pr>\d+)`, or on the repository's default branch when it captures none. A pull request that fails the check goes to triage with the reason, and is checked again when its head commit changes.
- `channel` (autoReview rules only) replaces `authors` and `titlePattern`: the rule matches pull requests in `repositories` that someone asks to have reviewed in that Teams channel. The server can't read Teams, so every `intervalMinutes` (default 30) the manager reads the channel's new posts with the Work IQ plugin and records which pull requests each post asks to have reviewed, leaving out links given only as context. Each gets an ordinary unattended review, posted like other auto reviews. Your own pull requests, drafts, and pull requests you reviewed after the post are skipped. When a review of a request starts, the manager adds 👀 to the post, and when it finishes, it replies in the post's thread, for example "Reviewed Azure/azure-sdk-for-net#65371, left 5 comments." Find `teamId` and `channelId` with Work IQ or the channel's link.
  - `requestFilter` is optional, user-authored inclusion guidance (at most 2000 characters), such as reviewing only the .NET generator in a TypeSpec repository. The manager applies it before recording a request, using the post and, when needed, the pull request's title and changed files. Uncertain matches are surfaced for manual handling, not auto-reviewed. This is model-applied guidance, not a path allowlist; the server still enforces the repository list. Omit it to accept all review requests in the listed repositories.
  - Those two calls are Work IQ writes. For a write guard that would prompt for them, the inbox writes a one-shot pre-approval for each call to `teams-writes\<id>.json` in your profile: `{schemaVersion, id, operation, path, body, expiresAt, about}`. A guard can let a call through when it matches one exactly, and should delete the file when it does. The inbox removes the file once the manager reports the call.
- `engagePaths` (autoReview rules only) are path globs: `*` matches within a folder and `**` across folders. A pull request that changes a matching file opens an interactive engagement tab right away instead of an unattended review, so you confirm the review before anything posts.
- To add, replace, or remove a rule without editing the file, ask the inbox manager. `gh_inbox_rules` shows you the exact change and writes it only after you approve. Rules under the older `autoReview.rules` still work, and the tool moves them into `rules` on its first edit.

### Triage rules

Guidance that needs judgment rather than a match, such as "docs-only pull requests are low priority", goes in `triage-rules.md` in the profile directory. The manager gets it with every triage batch and applies it within its triage policy: it can change priority, urgency, and recommendations, but it can't hide personal mentions or review requests that the policy requires surfacing. It adds no model calls, but the model applies it, so it can be inconsistent; use `rules` for anything that must always happen. A file over 16 KB isn't applied.

### Review workflow

Put personal review skills, rule locations, and repository-access steps in the profile's optional `review-instructions.md`. Its text is captured in each new worker handoff; without it, workers follow the user's and repository's review instructions without requiring any particular private skill. These instructions cannot relax the handoff's approval boundaries. Posted signatures use the authenticated GitHub account: `🤖 <login>-copilot`.

### Auto review

`autoReview` turns on [unattended reviews](inbox.md#auto-review) of pull requests that match a rule with action `autoReview`. It is off by default, and unlike the options above, the manager re-reads it whenever `options.json` changes; an invalid file pauses auto review until it is fixed.

```json
{
  "workerCommand": ["copilot"],
  "rules": [
    {
      "name": "autopr",
      "action": "autoReview",
      "authors": ["azure-sdk-automation"],
      "titlePattern": "^\\[AutoPR [^\\]]+\\]-generated-from-SDK Generation - \\.NET",
      "repositories": ["Azure/azure-sdk-for-net"]
    }
  ],
  "autoReview": {
    "enabled": true,
    "post": true,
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

- The [rule](#rules)'s `authors` must be GitHub bot logins; the manager confirms the author is a bot before every review. Enabling auto review requires at least one `autoReview` rule.
- `post: false` reviews and saves drafts without posting. `maxAiCredits` (optional) caps each worker session, and `maxPerDay` (optional) caps reviews per rolling 24 hours; neither is set by default.
- `model` and `reasoningEffort` are optional; omit them to keep the CLI's or wrapper's own preferences. When set, they are appended after `workerCommand`, so they override a wrapper's defaults. `reasoningEffort` is one of `none`, `minimal`, `low`, `medium`, `high`, `xhigh`, or `max`.
- `automatedReviewWorkflows` and `automatedReviewers` name the GitHub Actions workflows and bot reviewers whose in-progress reviews delay auto review. The defaults are only `Copilot code review` and `copilot-pull-request-reviewer`; configure repository-specific workflows in your local profile.

Headless workers also get `--allow-all-tools --allow-all-paths --no-ask-user` from the launcher, because nobody can approve a prompt.

### Network restrictions

If the profile directory contains `network-restrictions.md`, every worker handoff starts with its text, and workers must include it in every subagent prompt, because child sessions don't inherit it. Use it for hosts the machine can't or mustn't reach, and what to use instead. The file is read each time a handoff is written; without it, handoffs carry no restrictions.

Profiles are local to this machine. There is no startup task, service, or cross-machine synchronization. Manager session handoffs and worker outcomes stay in their respective Copilot `session-state` directories; keep those artifacts while their engagements are tracked. See [inbox usage](inbox.md).
