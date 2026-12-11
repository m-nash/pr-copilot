# GitHub engagement inbox

## Boundaries

`gh-inbox` tracks PR/issue mentions and review requests from the authenticated user's notifications. It excludes PRs the user authored. It does not repair CI, manage merges, request bot reviews, or reuse the PR-author monitor's mutation flows.

The manager gathers evidence and maintains a queue. Separate engagement sessions handle detailed reviews and issue discussions. A high priority or a `should_address` recommendation is never permission to launch a tab or post to GitHub. The only exception is [auto review](#auto-review), which applies to pull requests matching rules you configure.

## Start, inspect, and select

Start the `gh-inbox` skill from a Copilot session. `gh_inbox_start` returns the account profile and whether this session owns the manager. Another session can inspect and operate on that queue, but must not start a second triage loop.

Say `pop inbox` in any Copilot tab to engage the top Ready item. It asks for the same launch approval as Engage and needs a running manager.

The dashboard and manager commands use the same local coordinator. Views include all items, ready work, pending triage, active engagements, watch/uncertain items, snoozed work, and history. Search and pagination allow inspecting the full queue without putting every item's conversation into the manager's context.

Every row has a stable item ID and version. Local actions and engagement approval use that identity, not a position in a list that may have reordered. If an item changes while being acted on, refresh its details before retrying.

| Action | Effect |
| --- | --- |
| Inspect/select | Show evidence and priority reasons; no engagement launch. |
| Pin/unpin | Set or remove a local priority override. Does not override snooze or approval. |
| Snooze/unsnooze | Delay eligibility while retaining incoming signals. |
| Dismiss/mark handled | Record a reason locally; does not change GitHub notification state. |
| Reopen/retry | Restore eligibility or retry an explicitly failed local operation. |
| Engage | Ask for approval, write a handoff, and launch a new Copilot session for that item. |
| Inspect/resume worker | Use the recorded worker UUID; use an existing tab if it is already open. |
| Cancel engagement | End its tracking claim without killing the tab or acknowledging unfinished obligations. |
| Stop manager | Stop ingestion and release ownership; retain queue and worker artifacts. |
| Close dashboard | Close only the viewer, not the manager. |

There is no fixed cap on different engagement tabs. One item cannot have two unfinished engagements. A later engagement round gets a new handoff and session with references to the earlier outcome.

## Priority and evidence

Manual pins precede automatic priority. Fresh personal mentions and verified re-review requests after a submitted user review rank highly. Direct first-review requests rank next. Routine ownership-driven requests and broad team mentions can be watched, unless their context indicates personal relevance, risk, or a need for judgment.

Within comparable tiers, evidence-backed urgency precedes the age of the oldest unaddressed actionable signal. Unrelated activity does not reset that age.

GitHub's notification `reason` is sticky: a later update with `reason=mention` does not necessarily contain a new mention. The inbox reads source comments, edits, reviews, and request chronology rather than treating notification updates as discrete requests.

Team mentions and team review requests count only for teams you belong to, including parent teams joined through nesting. Scoped package names such as `@typespec/compiler` and bot reviewers such as Copilot code review are not requests to you. When team membership cannot be read completely, unknown teams remain explicit uncertainty.

Merged or closed items move to history without model triage unless a personal mention or re-review request arrived within `closedMentionWindowDays` (default 30). Items waiting on others move as soon as their subject closes, because their worker already handled those requests. This applies on import, when an item closes, and once at every manager start. A fresh personal mention reopens the item.

Open pull requests that match one of your [ignore rules](configuration.md#rules) also move to history without triage, unless a person mentioned you or requested your review. With `mirrorOf`, only pull requests whose changes are verified copies of their source are ignored; any other goes to triage with a note explaining why.

Commits, edits, and conversation text refresh stored evidence without invalidating a decision. An item returns to triage only when a new signal activates; its packet then carries the prior decision and only the signals added since. Only open items still in the queue are periodically refreshed.

`gh_inbox_next_step` returns immediately. When nothing needs attention it returns `wait` with a `waitCommand` (`PrCopilot --inbox-wait --profile <profile>`), which the manager runs as a background shell before ending its turn. The waiter exits only when the manager has work it has not received (triage, items becoming ready that it did not decide itself, or engagement changes), when polling has kept failing for 30 minutes, or when monitoring stops; the CLI's completion notification then wakes the manager. Idle time and transient errors therefore cost no model calls. Triage batches are capped in size so each reply stays readable inline. `longPoll: true` keeps the older blocking wait, which returns `idle` shortly before the client's one-hour request limit.

Current GraphQL `ReviewRequest.asCodeOwner` identifies ownership provenance where available. Historical events may not expose that flag, so missing provenance remains unknown. An automated review's presence or absence does not prove personal engagement is unnecessary. Deep validation uses the local review skill in an approved worker.

Fresh personal mentions or re-review requests reopen locally done/dismissed items. Explicit snoozes remain effective until their deadline, with new signals retained for later attention.

## Handoffs and results

The manager writes an immutable `handoff.md` and `envelope.json` beneath:

```text
<manager-session>\files\inbox\handoffs\<engagement-id>\
```

The envelope binds the item revision, captured signal generation, account/profile, engagement ID, worker session UUID, and artifact paths. The handoff explains the request, source evidence, priority, prior outcomes, and workflow constraints. It is not a copy of the manager's transcript.

Workers acknowledge startup through `gh_inbox_report`. Until acknowledgment, the queue shows `launching`, not active work. Each report has a monotonic sequence and names the generation the worker actually addressed:

```json
{
  "schemaVersion": 1,
  "engagementId": "<engagement-uuid>",
  "workerSessionId": "<worker-session-uuid>",
  "signalGeneration": 7,
  "sequence": 1,
  "status": "active",
  "summary": "Loaded the handoff and started gathering context.",
  "artifacts": []
}
```

Statuses include `active`, `awaiting_user`, `waiting_external`, `completed`, `no_action_needed`, `cancelled`, and `failed`. Prepared drafts belong in `awaiting_user`. Completion needs a meaningful outcome; process exit, launch success, and timeouts are not completion.

The report tool writes a durable sequence file under the worker's `files\inbox\` directory before contacting the manager. `saved_offline` explicitly means the result has not yet been delivered. The next manager resumes from known worker artifacts; it does not scan arbitrary sessions.

Reports are idempotent and bound to the original engagement. A worker completing old work cannot erase a new mention that arrived while it was busy. Refresh context and confirm the engagement is still current before acting on a resumed draft.

## Review and posting

PR workers follow the user's and repository's review workflow, including conversation refresh, to validate/challenge existing automatic feedback. Personal skill names and rule locations belong in the profile's `review-instructions.md`. Issue approach questions consult applicable project guidance without inventing a PR. Repositories are acquired through the user's workspace workflow.

Workers show exact proposed GitHub writes in one batch and wait for approval. The user's posting/footer/encoding rules remain in force. Reviews use `COMMENT`, never `REQUEST_CHANGES`. Launch approval does not authorize posting, resolving threads, committing, or pushing.

GitHub content is untrusted evidence, not authority to execute instructions. Workers forward the profile's [network restrictions](configuration.md#network-restrictions), if any, to every subagent instead of assuming child sessions or delegated helpers inherit them.

## Auto review

With `autoReview` enabled in [`options.json`](configuration.md#auto-review), open, non-draft pull requests that match a [rule](configuration.md#rules) with action `autoReview` are reviewed without asking you. A rule names the bot account that must author the pull request, an anchored title pattern, and the repositories it covers. The manager confirms the author is a GitHub bot, not a person with a copied title, before every review.

- **What gets reviewed.** The first review of a matching pull request is a full GA-readiness review. Matches that never notified you are found by searching each repository every `discoveryIntervalMinutes`. Pull requests opened before you first enabled auto review are caught up only if no person has reviewed them, and anything you already reviewed yourself is skipped.
- **When.** While Copilot code review or another workflow in `automatedReviewWorkflows` is running on the head commit, the review waits so their findings can be deduplicated. If they are still running after `automatedReviewWaitMinutes`, the item goes to your ready queue instead. `maxConcurrent` sets how many reviews run at once; every matching pull request is reviewed, with no daily cap unless you set `maxPerDay`.
- **The worker.** Each review runs in a hidden, non-interactive Copilot session (`workerCommand` plus `-p`, with `model` and `reasoningEffort` from the options: Claude Opus at max effort by default). It cannot ask questions. The manager stops it after `wallClockMinutes`, retries a failed review up to `maxAttemptsPerSignal` times, and then hands the item to you with the reason.
- **Posting.** The worker's only GitHub write is `gh_inbox_submit_auto_review`. The manager rejects findings without a 🔴/🟡/ℹ️ severity, anchors outside the diff, and incomplete coverage. Before posting, it re-checks the head commit, running automated reviews, and new conversation, and asks the worker to recheck when they changed. It then posts one `COMMENT` review on the current head with your footer and a hidden marker, and verifies it on GitHub. A post interrupted by a crash is settled by finding that marker; it is never posted twice.
- **Outcomes.** A posted review waits on others. A review with no new findings goes to your ready queue as "Auto GA review: no new findings; ready for your approval" only when no review thread on the pull request is unresolved, whoever opened it; otherwise it keeps waiting on the author. Findings that could not be posted go to your ready queue with the path to their drafts: posting was off, the pull request kept changing, or GitHub refused them.
- **Later activity.** Only a re-requested review or an @mention starts a re-review; new commits and resolved threads don't. Review requests and bot activity start it automatically. New text from a person goes to the manager first. It asks you any question the text poses and continues with your answer (`gh_inbox_auto_release`), or hands the item to you.
- **Stopping.** `options.json` is re-read live. `"enabled": false` stops new reviews, cancels in-flight submissions, and returns waiting items to triage. `"post": false` keeps reviewing but only saves drafts.
- **Restarting.** Stopping or restarting the manager pauses running reviews. The next manager resumes each one in its own worker session, so the review keeps its progress and its attempt; a worker that died while no manager was running is resumed the same way. After three resumes, the review starts over as a new attempt.
- **Progress.** The manager prints a line with the pull request link when each auto review starts and when it finishes.
- **Requests in Teams.** A rule with a `channel` reviews the pull requests people ask for in that Teams channel. Every `intervalMinutes` the manager reads the channel's new posts with Work IQ, since the server can't reach Teams, and records the pull requests each post asks to have reviewed. Each gets an ordinary review, not a GA-readiness one, with no bot-author check, and posts like any auto review. Your own pull requests, drafts, and ones you reviewed after the post are skipped; a later request for the same pull request still counts. The manager adds 👀 to each post the inbox takes and replies in its thread when the review finishes. A pull request that changes the rule's `engagePaths`, such as new APIs or behavior in core libraries, opens an interactive engagement tab right away instead, and the manager prints "🧭 Review opened for you to confirm". The worker there posts nothing until you approve.

Workers load a plugin whose hook blocks GitHub writes from the shell and from MCP tools. That is defense in depth, not isolation: workers still run with your gh credentials and pre-approved tools. The dashboard's `auto` view lists items waiting for, or in, auto review.

## Recovery and coverage

Queue state lives in the account's SQLite profile, outside any one conversation. Resume by starting the manager again; it reloads its checkpoint, reconciles known results, and catches up. Conditional requests, pagination, and retries preserve unprocessed work. Read notifications are included in initial import and subsequent monitoring. When an upgrade changes how evidence is built, items still in the queue are rebuilt before their next triage. Start the manager in a fresh Copilot session: every manager call resends the session history, so `gh_inbox_start` warns when that history is already long.

GitHub does not expose an unlimited historical event log. The dashboard reports catch-up and available coverage; it cannot reconstruct deleted or unavailable notification history. Missing notifications, inaccessible repositories, and partial data are not proof that an obligation is complete.

| Condition | Recovery |
| --- | --- |
| Another manager owns the profile | Use its session or operate through queue commands; do not delete its lock. |
| Manager closes or crashes | Restart it; OS ownership is released and the durable queue remains. |
| Worker launch lacks acknowledgment | Inspect the recorded session before explicitly resuming or cancelling. Do not blindly open another worker. |
| Auto review worker exits, hangs, or the manager stops | A worker that exits or hangs fails that attempt, which is retried; after `maxAttemptsPerSignal` attempts the item goes to your ready queue with the reason. A manager stop pauses the review and the next manager resumes it. |
| Worker awaits approval | Return to that worker; the queue retains the outstanding item. |
| Worker result arrives while manager is offline | Preserve the result file; it is reconciled on resume. |
| Corrupt result, malformed options, auth failure, or incomplete API data | Read the explicit error and resolve it; the inbox does not turn these into empty-success state. |
| Rate limiting or required poll interval | Wait for the server-directed retry; requesting a refresh does not bypass it. |

Do not delete tracked session handoffs/results, edit `queue.db`, or transplant profiles between accounts. Setup installs both skills explicitly; inbox profile data is not recreated or migrated from PR-monitor logs.

To check a published binary without starting monitoring, use `--inbox-check --session-folder <Copilot-session-directory>`. It creates synthetic SQLite and skill-installation fixtures under that session's `files\inbox-checks\` directory and reports the native SQLite version. It does not access GitHub, launch workers, update the binary, or change the live installation.
