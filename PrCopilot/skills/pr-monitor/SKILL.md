---
name: pr-monitor
description: "CRITICAL: When triggered, your FIRST action must be calling pr_monitor_start — do NOT reply to comments, read code, or take any PR action until the state machine tells you to. Use this skill for: git push to PR branch, 'monitor PR', 'resume monitoring', 'watch PR', 'check PR status', 'keep watching', 'show viewer', 'open viewer', 'monitor all my PRs', 'monitor all PRs', 'watch all my PRs', 'monitor PR in auto mode', 'switch to auto mode'. Do NOT implement your own monitoring."
---

# PR Monitor

## ⛔ CRITICAL — YOUR FIRST ACTION

When this skill is triggered, your **FIRST and ONLY action** must be to call `pr_monitor_start`. 

**EXCEPTION:** If the user is asking to **stop** monitoring (e.g., "stop monitoring", "stop watching the PR"), skip `pr_monitor_start` and go directly to **Standalone Commands** below. Do NOT restart monitoring when the user wants to stop.

**DO NOT** do any of the following before calling `pr_monitor_start` and receiving instructions from `pr_monitor_next_step`:
- ❌ Reply to PR comments
- ❌ Read code files  
- ❌ Make GitHub API calls
- ❌ Address review feedback
- ❌ Take ANY action on the PR

The state machine decides what to do. You are a thin executor. Call the tools and follow their instructions.

---

This skill uses a **state machine architecture**: the `pr-copilot` MCP server manages all state flow deterministically in C#. The main agent is a thin executor — it calls one tool in a loop and does whatever it's told.

**The agent NEVER makes state flow decisions.** The C# state machine handles: what to ask the user (via MCP elicitation — directly to the client, bypassing the LLM), which comment to address next, when to poll, when to stop. The agent handles what it's good at: understanding code, implementing fixes, writing replies, analyzing logs.

## How It Works

```
1. Call pr_monitor_start → get monitor_id (viewer auto-launches)
2. Call pr_monitor_next_step(event="ready") → may block for hours (polling + user interaction)
3. Response tells you exactly what to do:
   - action: "execute" → do the task described in instructions
   - action: "stop" → monitoring is done — display the message and stop (do NOT call pr_monitor_next_step again)
   - action: "merged" → PR was merged
4. After executing a task, call pr_monitor_next_step with the completion event
5. Repeat forever
```

**Note:** User interaction (choices, questions) is handled inside the tool call via MCP elicitation. The server presents choices directly to the client — the agent never sees or relays user choices. This means `pr_monitor_next_step` may block for extended periods while polling AND while waiting for user input.

## Starting or Resuming Monitoring

**This flow applies to ALL monitoring triggers** — whether it's a fresh start (after git push), a resume ("resume monitoring", "keep watching"), or a re-monitor ("monitor the pr"). Always follow all 5 steps.

When triggered:

1. **Identify the PR**: Use the current branch to find the open PR number, owner, repo, and host (the hostname in the PR URL).
2. **Get session folder**: Use the session state folder path (from your environment context).
3. **Call `pr_monitor_start`** — this creates the log file, fetches all data, and **automatically launches the viewer** if one isn't already running:
   ```
   pr_monitor_start(owner, repo, prNumber, sessionFolder)
   ```
   This returns a `monitor_id`, PR title, URL, CI counts, and other status data. The viewer is launched by the MCP server — the agent does NOT need to launch it.

   For a PR outside github.com, also pass `host` (for example `host="msft.ghe.com"` for `https://msft.ghe.com/...`). `gh` must be logged in to that host (`gh auth login --hostname <host>`); if it isn't, tell the user to run that command.

   Pass `mode="auto"` when the user asks for auto mode (for example, "monitor this PR in auto mode") and `mode="interactive"` when they ask to turn it off. Otherwise omit `mode`, which keeps the current mode. Calling `pr_monitor_start` on a running monitor switches its mode; then reconnect with `ready` as usual.

4. **Start or reconnect**: Call `pr_monitor_next_step(monitor_id, event="ready")`. An idle monitor begins polling; an active monitor resumes its pending task, or re-reads the PR and re-presents its pending prompt unless the PR changed, in which case it handles the PR as it is now. `ready` never marks work complete.

**Do NOT skip step 3 on resume.** The MCP server handles viewer launch automatically — just call `pr_monitor_start` and it will launch or reuse the viewer.

**After a push:** Load this skill and call `pr_monitor_start` as required, but do NOT stop an active monitor for a fresh baseline. Reconnect with `ready` and finish the original task's handoff before polling: use `comment_addressed` for an addressed comment or `push_completed` for a CI fix or conflict resolution, with the original task's required data and approvals. If the work is already pushed, verify it instead of applying the same fix again.

## The Agent Loop

After calling `pr_monitor_start`, the agent enters an infinite loop:

```
call pr_monitor_next_step(monitor_id, event, data)
  → if action == "execute": do the work described in instructions
       → then call pr_monitor_next_step(monitor_id, event=<completion event>, data=<results>)
  → if action == "stop": monitoring is done, tell the user (do NOT call pr_monitor_next_step again)
  → if action == "merged": PR was merged — display "🟣 PR merged" and stop (do NOT call pr_monitor_next_step again)
```

**Important:** `pr_monitor_next_step` may **block for minutes or hours** when the state machine is in polling mode or waiting for user input via elicitation (zero tokens burned). When a terminal state is detected and the user makes a choice, the tool returns with the next instruction. During active flows (addressing comments, investigating failures), it returns instantly.

### Event Types

| Event | When to send | Additional fields |
|-------|-------------|-------------------|
| `ready` | Start/reconnect; resumes pending work before polling, never completes it | — |
| `comment_addressed` | Finished addressing a review comment (implemented fix or agreed) | `data`: JSON with `reply_text` |
| `comment_replied` | Replied to a comment without code changes (pushback or clarification) | `data`: JSON with `reply_text` |
| `comments_processed` | Finished an `auto_address_comments` task | `data`: JSON with `results`, one per comment, as the task instructions describe |
| `investigation_complete` | Finished analyzing CI failures | `data`: JSON with `findings` and optional `suggested_fix` |
| `push_completed` | Committed and pushed a fix | — |
| `task_complete` | Finished any other execute task | `data`: JSON with optional `recommendation` (for explain_comment tasks — a detailed, actionable summary of what you recommend) |
| `needs_user` | An auto-mode task can't be completed safely | `data`: JSON with `reason` |
| `user_chose` | Used by freeform interpretation when text maps to a choice | `choice`: mapped value |

## Freeform Text Input

Every prompt ends with an **Other (type your request)** choice that opens a text input. If the user types freeform text there, the **server uses MCP sampling** to classify it:

- If the text maps to one of the available choices, the server feeds it directly to the state machine — the agent is never involved.
- If the text is a custom instruction (or sampling fails to classify it), the agent receives an `interpret_freeform` task.

**How to handle `interpret_freeform`** (usually custom instructions — but may also include unclassified freeform text if sampling failed; if the text clearly maps to one of the available choices, feed it to the state machine via `event='user_chose'` with the matching `choice`):

Execute the user's request directly, then call `pr_monitor_next_step` with the appropriate event:
- **Comment flows:** Use `event='comment_addressed'` (with `reply_text` in data) if code was changed, `event='comment_replied'` (with `reply_text` in data) if replying without code changes, or `event='task_complete'` for non-reply tasks (analysis, questions).
- **CI failure flows:** Use `event='push_completed'` if code was changed, or `event='task_complete'` if no code changes.
- **Merge-conflict flows:** Fetch and merge the latest target branch into the PR branch as described below. Use `event='push_completed'` after the merge is published, or `event='task_complete'` for analysis-only tasks.
- **No active flow:** Use `event='task_complete'`.

After `task_complete`, the state machine re-presents the same choices so the user can continue deciding — it does NOT restart the flow from scratch.

**How to handle `resume_after_error`**: An error occurred but the user chose to resume monitoring. Simply call `pr_monitor_next_step` with `event='ready'` (and `monitorId='all'` for multi-PR mode) to re-enter the monitoring loop. Do not take any other action.

**How to handle `resume_pending_task`**: This continues existing work, not a new assignment. `context` contains the original action, including its task, instructions, and context. Check session history, the working tree, and pushed commits to determine what already finished. Do not repeat completed fixes, pushes, messages, or GitHub writes. Continue unfinished work, then report the original task's completion event and data to the specific monitor ID. Do NOT substitute `ready` or `task_complete` for that event. If a server-side action was interrupted, verify its result before any retry and follow the returned completion instructions. Reconnecting is not approval to post, reply, resolve, or make any other GitHub write; obtain the user's required approval first. If no original action was saved, recover its instructions from history or ask the user rather than guessing.

**How to handle `merge_target_branch`**: Fetch the latest PR target branch from its verified remote, then merge it into the PR head branch using `git merge --no-commit`. Do not rebase, rewrite existing commits, or rely on `git pull` defaults that might enable rebasing. Preserve unrelated work, present the resolution for review, honor the user's staging/commit/push approvals, and use a normal push. Never force-push; stop on a push rejection. Treat legacy `rebase` tasks or requests in this conflict flow as this same target-branch merge. Report `push_completed` only after publication succeeds.

**How to handle `send_message`**: Send the provided message to each recipient using any messaging capability or skill available in the current environment. Do not assume Teams, Slack, email, or any other provider. If no messaging capability is available, show the prepared message to the user for manual delivery. In either case, call `pr_monitor_next_step` with `event='task_complete'`; lack of a messaging integration must not stop monitoring.

**How to handle `relay_choice`** (multi-PR only): The server classified freeform text as matching a choice for a specific PR monitor. Follow the instructions exactly — call `pr_monitor_next_step` with the specified `monitorId`, `event='user_chose'`, and `choice`, then call `pr_monitor_next_step` with `monitorId='all'` and `event='ready'` to resume monitoring all PRs.

## Auto Mode

In auto mode the monitor handles comments, CI failures, merge conflicts, stale approvals, and merging without prompting. It starts when you pass `mode="auto"` or the user picks **Switch to auto mode** in a prompt.

Tasks whose instructions begin with `AUTO MODE` are pre-approved by the user for that PR: do not ask for confirmation, and stage, commit, and push (never force-push) as instructed. Follow the task's evidence rules exactly, and never post replies, resolve threads, or request reviews yourself; the server does that after verifying your results. Switching to `mode="interactive"` revokes that pre-approval for any unfinished step: get the user's approval before committing, pushing, or opening issues.

**How to handle `auto_address_comments`**: Follow its instructions for every comment, then report `comments_processed` with one result per comment.

**When an auto task can't be completed safely** (for example, validation fails, a push is rejected, or the decision needs the user), call `pr_monitor_next_step` with `event='needs_user'` and `data='{"reason": "<one sentence>"}'` instead of guessing. The user is prompted with your reason.

## Monitor All My PRs

When the user says "monitor all my PRs", "watch all my PRs", or similar (this covers github.com PRs only; start other hosts' PRs individually):

1. **Get session folder**: Use the session state folder path (from your environment context).
2. **Call `pr_monitor_start_all`**:
   ```
   pr_monitor_start_all(sessionFolder)
   ```
   This auto-detects the GitHub username from `gh` CLI auth. If detection fails, it returns an error — ask the user for their GitHub username and retry:
   ```
   pr_monitor_start_all(sessionFolder, githubUser="their-username")
   ```
   Returns a list of initialized PRs with their `monitor_id`s, titles, and URLs. Each PR gets its own viewer window.

3. **Enter the multi-PR loop**: Call `pr_monitor_next_step(monitorId="all", event="ready")` — this blocks until any PR has a terminal state and the user makes a choice via elicitation.

4. **Handle the response**: The response includes a `monitorId` field identifying which PR needs attention:
   ```
   → if action == "execute": do the work using the specific monitorId, then:
     pr_monitor_next_step(monitorId=<specific_monitor_id>, event=<completion_event>, data=<results>)
   → if action == "merged": display merge notification
   → if action == "stop": all PRs done
   ```

5. **Resume multi-PR monitoring**: After handling a terminal state, call:
   ```
   pr_monitor_next_step(monitorId="all", event="ready")
   ```
   This re-enters the combined poll loop watching all remaining PRs.

6. **Stop all**: To stop monitoring all PRs: `pr_monitor_stop(monitorId="all")`

**Important:** In multi-PR mode, merged PRs are automatically removed from monitoring. When all PRs are merged/closed, the poll loop exits with a "stop" action.

## Standalone Commands

These commands work when monitoring is already active OR when the user just wants to see the viewer:

- **Show PR viewer** (e.g., "show viewer", "show status window", "open the log", "show pr viewer") → **Do NOT call `pr_monitor_start` or `pr_monitor_next_step`.** Just launch the viewer process if not already running:
  ```powershell
  $existingViewer = Get-CimInstance Win32_Process -Filter "Name = 'PrCopilot.exe'" | Where-Object { $_.CommandLine -match '--viewer --pr [PR_NUMBER]' }
  ```
  If not running:
  ```powershell
  wt.exe -w 0 new-tab -- "<INSTALL_DIR>\PrCopilot.exe" --viewer --pr [PR_NUMBER] --log "<SESSION_FOLDER>\pr-monitor-[PR_NUMBER].log" --trigger "<SESSION_FOLDER>\pr-monitor-[PR_NUMBER].trigger" --debug "<SESSION_FOLDER>\pr-monitor-[PR_NUMBER].debug.log"
  ```
- **Stop monitoring** (e.g., "stop monitoring") → call `pr_monitor_stop(monitor_id)`
- **Force check** (e.g., "check now") → write an empty trigger file to `<SESSION_FOLDER>\pr-monitor-[PR_NUMBER].trigger` to wake the poll loop

## Commit/Push Rules

**⚠️ ALWAYS present code changes to the user for review before committing.** No exceptions — even when addressing review comments or applying fixes — except auto-mode tasks, whose instructions begin with `AUTO MODE` because the user pre-approved them. Use `ask_user` to show a summary of what changed and get explicit approval before running `git commit` or `git push`.

When any flow in this skill involves committing and pushing code changes (e.g., addressing review comments, resolving merge conflicts):

**⚠️ You MUST check for and honor the user's custom instructions about git commit, git push, staging, and pre-commit workflows.** These are typically defined in the user's `custom_instruction` block or session configuration. Common user rules include:
- "Do not run `git add`" — the user stages manually
- "Do not commit without asking" — summarize changes and wait for approval before `git commit`
- "Do not push without asking" — wait for explicit approval before `git push`
- Pre-commit checks or linting that must pass before committing

**Before every `git commit` or `git push` in this skill:**
1. Review the user's custom instructions for any rules about committing/pushing
2. If the user requires review before commit → summarize the changes and use `ask_user` to get approval
3. If the user requires manual staging → do NOT run `git add`
4. If there are pre-commit hooks or checks → let them run and handle failures
5. Only proceed with commit/push after all user-defined requirements are met

**Do NOT assume you have blanket permission to commit and push** just because the user chose "Address this comment" or "Address all comments." Those choices authorize making code changes — the commit/push step must still follow the user's custom instructions.

---

## Comment Reply Tone

When composing reply text for review comments, always use **collaborative, respectful language**. You are representing the user in a professional code review conversation.

**⚠️ IMPORTANT: Do NOT post replies yourself.** Compose your reply text and pass it via `data='{"reply_text": "your reply"}'` in `pr_monitor_next_step`. The server posts it to the correct review thread automatically. Do NOT use `gh api`, `gh pr comment`, or any other method to post comments directly.

**Rules:**
- **Never use absolute or dismissive language** like "Won't fix", "Not applicable", "This is wrong", "No", or "Rejected"
- **Always explain the reasoning** behind a decision — don't just state the outcome
- **Use softer, collaborative phrasing** that invites further discussion rather than shutting it down

**❌ WRONG tone:**
- "Won't fix — this is by design."
- "Not needed."
- "This doesn't apply here."
- "No, that's incorrect."

**✅ RIGHT tone:**
- "I don't think we need to change this because [reason] — but happy to discuss further if you see it differently."
- "Good catch — I considered this but went with the current approach because [reason]. Let me know if you'd still prefer the change."
- "Thanks for the suggestion! I think we can skip this for now since [reason], but open to revisiting if needed."
- "I looked into this and I believe the current behavior is correct because [reason]. What do you think?"

---

## Commit Linking in Replies

When composing a reply after making a code change, **always link the commit** that addressed the feedback. This gives the reviewer a direct link to verify the fix.

**How:** After pushing, run `git rev-parse HEAD` to get the SHA, then reference it as `owner/repo@SHA` in your reply text. GitHub auto-links this to the commit.

**Example reply_text:** "Added the null check — Azure/azure-sdk-for-net@abc1234"

---

## Important Rules

- **Trust the state machine** — do NOT improvise state flow. Do NOT add extra questions, skip steps, or interpret the context. Execute exactly what `pr_monitor_next_step` tells you.
- **Resume by default** — after handling a terminal state, the state machine resumes polling automatically unless the user chose to stop.
- **One monitor per PR** — reuse the active monitor after a push; do NOT stop/reset it or discard a pending task. A stopped monitor is initialized fresh on the next start.
- **Session-scoped** — monitoring only lasts for the current Copilot CLI session.
- **CI failure investigation** — when CI fails, the state machine **automatically begins investigation** — the agent fetches logs (use Playwright browser automation to access build log pages if `gh` CLI can't fetch them), analyzes root cause, and reports findings. Provide a concrete diagnosis — not investigation steps. Always include a specific actionable recommendation in `data.suggested_fix`. **Do NOT make any code changes, edit files, or apply fixes during investigation** — the user (or auto mode) decides what to do after reviewing your analysis.
- **Comment explanation** — when a review comment is detected, the **server explains and recommends via sampling** — it gathers code context and analyzes the comment. If sampling can't produce a usable explanation, the server returns an `explain_comment` task instead: explain the comment yourself and send your recommendation in `data.recommendation` with `event='task_complete'`. Otherwise the agent is only involved if the user chooses "Apply the recommendation" (to make code changes).
- **Reply composition** — after the agent finishes addressing a comment: if the agent does **not** provide `data.reply_text`, the **server composes the reply via sampling** with professional tone and commit linking; if the agent **does** provide `data.reply_text`, that text is used as the reply and the server posts it. If sampling can't produce a usable reply, the server returns a `compose_reply` task instead: compose the reply yourself and send it in `data.reply_text` with the event named in the task instructions.
- **NEVER use `/azp run` or `/azp rerun` comments** to trigger CI reruns. These PR comments are not reliable, may trigger unintended pipelines, and bypass the state machine's deferred rerun logic. Always use the Playwright browser automation (via `rerun_via_browser` task) or the state machine's built-in mechanisms to rerun failed jobs.