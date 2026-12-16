# Parallel agents — one `claude` per git worktree, or attached

## Production C# bridge (change this first)

The desktop app runs **`dotnet/CodeChroma.Bridge`**. Implement agent fixes there first and test
`dotnet/CodeChroma.Bridge.Tests`; the Python bridge sections below are development/reference notes.
A Python-only change does not fix the production desktop runtime.

- `Agents/AgentRuntime.cs` starts persisted agents at bridge boot; `Routes/AgentRoutes.cs` handles
  manual starts, resumes, stops, and usage. Both launch through `Terminal/TerminalAgents.cs`.
- A fresh Claude launch receives a CodeChroma-generated UUID via `--session-id`, saved on its
  agent record. A plain resume uses that agent's saved ID. Workflow forks use the source's
  `--resume` plus `--fork-session` and a separate owned `--session-id`, preserving the source.
  Shells and alternative CLIs receive none of these new Claude-specific settings.
- `Agents/AgentSessionOwnership.cs` supplies an explicit command `SessionStart` hook through
  `--settings`, including for bare diagram agents. The native bridge's `agent-session` helper reads
  the hook JSON from stdin and atomically writes the session ID into the unique file named by
  `CODECHROMA_AGENT_SESSION_FILE`. It does not start a server and requires no Python interpreter.
  Windows hooks explicitly use PowerShell with its call operator and quoting, so tracking also
  works when Git Bash is unavailable; Unix hooks use shell quoting.
- 🔴 Every claude window (agent, bare `--system-prompt`, `agent`-kind on the claude adapter,
  workflow steps and forks, which all go through `TerminalAgents.Resolve` → `OwnedLaunch`) runs
  claude's **fullscreen renderer**: its one `--settings` document always carries `"tui":
  "fullscreen"` next to whatever hooks and permissions it has (`AgentSessionOwnership.HookSettings(...)`,
  `FullscreenTui`; Python `terminal/agents.py` `_settings_args`, `FULLSCREEN_TUI`),
  so even a window with no hooks gets `--settings {"tui":"fullscreen","hooks":{}}`. Fullscreen claude runs on the
  alternate screen with mouse tracking (`?1000h`/`?1002h`/`?1003h`/`?1006h`) and on SIGWINCH redraws the
  whole conversation at the new width in one frame (measured: within ~30 ms of a 41→110 widen, no
  bridge clear). The classic renderer it replaced (forced before with
  `CLAUDE_CODE_DISABLE_ALTERNATE_SCREEN=1`) wrote wrapped rows as hard rows that no emulator can reflow. That
  variable is now pinned to `"0"` in every claude window's env (`TerminalAgents.AlternateScreenEnv`; Python
  `ALTERNATE_SCREEN_ENV`), so a `=1` inherited from the user's login shell cannot override the `tui` setting.
  Trade-offs: xterm has no scrollback on the alt screen, so the wheel scrolls claude's own transcript
  (SGR wheel reports, ~1 row each; PageUp/PageDown about half a screen; Ctrl+Home/Ctrl+End top and
  bottom), and mouse tracking means a plain drag goes to claude: Option-drag selects text on macOS
  (`macOptionClickForcesSelection`, see [`web-panels.md`](web-panels.md)). The status rules in
  `detect/claude.toml` read the same prompt box, spinner and permission dialog on the fullscreen
  screen (fixtures `tests/fixtures/agent_screens/claude/fullscreen-*.txt`), `/clear` still clears and
  `InjectWhenIdle` still submits (both checked live with claude 2.1.332). The xterm
  viewport also resets `scrollbar-width`/`scrollbar-color` to `auto` in `web/src/styles.css`, since
  the global `thin` value hands WebKit a hidden overlay bar. 🔴 Keep `.agent-window-terminal`
  content-box: FitAddon sizes columns from its computed width, so `border-box` counts the padding,
  over-fits the grid and the xterm canvas covers the scrollbar (it only shows mid-resize).
- `session_tracking_id` in `agents.json` identifies the current launch's file under the main repo's
  `.codechroma/agent-sessions/`. `AgentManager.CaptureSessionId` reads only that file, retaining the
  stored ID if it is missing or malformed. This follows `/clear` and interactive `/resume` across
  app restarts. Each launch gets a new tracking file, so late hooks from an older process cannot
  overwrite the current process's conversation. An idempotent start records the actual existing PTY.
- Never infer an interactive agent's session ownership from a transcript's directory, `cwd`, or
  modification time: attached agents, workflow steps, and external terminals can share a worktree.
  Legacy records keep their saved session ID; records without an ID start fresh. `Transcripts.cs`
  still reads known transcripts for token usage and supports workflow discovery, but is not used
  to choose an interactive agent's resume target.
- 🔴 **A resize is a PTY resize plus SIGWINCH; agents are never restarted.** A window that grows or
  shrinks only resizes the PTY and the screen tap (`AgentSession.Resize` / `resize_from`, size owner
  rules below); the CLI repaints itself. There used to be a "widen resume" that restarted an idle
  claude with `--resume` after a widening and cleared the window (`ESC[2J ESC[3J`) first, so text
  vanished and the whole conversation reprinted about 1.5 s later; it was removed along with
  `AgentSession.Respawn`, `ResetScreen` and the draft/typing bookkeeping it needed. Reflow at the new
  width comes from claude's fullscreen renderer instead (see below).
- Regression coverage: `Agents/SessionOwnershipTests.cs`, `Agents/OpenStepAgentTests.cs`, and
  `Terminal/TerminalAgentsBareTests.cs`. Run
  `dotnet test dotnet/CodeChroma.Bridge.Tests/CodeChroma.Bridge.Tests.csproj`.

## Status hooks, done and error (both bridges)

Claude Code hooks are the main status source; the screen detector fills in until the first hook
report and for CLIs without hooks. Wire statuses are only `stopped`, `idle`, `working`, `blocked`,
`done` and `error` (`running`/`exited` are no longer sent or stored). They live in one place: C#
`AgentStatus` (`Agents/AgentStatusState.cs`), Python the `STATUS_*` constants of `live_status.py`.

- Every Claude launch with a bridge URL and agent id passes `--settings` with the status hooks, bare
  diagram windows included (`AgentSessionOwnership.HookSettings(..., statusHooks)`; Python
  `session_ownership.hook_document(..., status_hooks=True)`). The launch also exports
  `CODECHROMA_BRIDGE_URL`, `CODECHROMA_QUESTION_TOKEN` and `CODECHROMA_WORKSPACE_ID` (= agent id) even
  without the MCP server. Events: `UserPromptSubmit`, `PreToolUse` (`*`, after the AskUserQuestion
  entry), `PostToolUse` (`*`), `Stop`, `Notification`, `PermissionRequest` (`*`), plus `SessionStart`
  with matcher `clear` (history clearing, see "Clearing the conversation" below; no status change).
- The hook command is the bridge binary's `agent-hook` subcommand (`Agents/AgentHook.cs`, dispatched
  in `Program.cs`); Python runs the stdlib-only `bridge/agents/agent_hook.py`. It POSTs a slimmed
  report (`AgentHook.Slim` / `slim`: `hook_event_name`, `tool_name`, `notification_type`, `source` and only
  the `file_path`/`command`/`pattern`/`url` keys of `tool_input`, never `tool_response`) to
  `POST /agents/{id}/hook` with the bearer token and exits 0 silently on any error. The env wiring is
  read by `Http/HookEnv.cs`, shared with the AskUserQuestion hook; the route checks the token with
  `QuestionMcp.Authorizes` (Python `QuestionMcp.authorizes`), as `/questions/ask` does, and refuses
  a report over `HookBodyLimit` / `HOOK_BODY_LIMIT` (256 KB) with 413.
- ⚠ Cost: every hook event starts the hook process once (the bridge binary in the desktop app,
  `dotnet <dll>` in dev), and Claude waits for it, up to `PostTimeoutMs` (2 s) when the bridge is slow.
- Mapping (`Agents/AgentStatusState.cs`, Python `bridge/agents/live_status.py`):

  | Hook | Status | Also |
  |---|---|---|
  | `UserPromptSubmit` | working | `activity = {tool: null, target: null, turn_started_at: now}` |
  | `PreToolUse` | working | `activity.tool`/`target` (`file_path`, `command`, `pattern` or `url`, one line, ≤120 chars); turn start kept |
  | `PostToolUse` | working | — |
  | `Notification` `permission_prompt` / `elicitation*` | blocked | other types (`idle_prompt`, ...) ignored |
  | `PermissionRequest` | blocked | registers `pending_permission {request_id, tool, summary, at}` |
  | `Stop` | done | `done` = idle not yet seen; `POST /agents/{id}/seen` makes it idle |

  While a `pending_permission` waits, `PreToolUse`/`PostToolUse` (a parallel tool call) keep the
  status `blocked` and leave the request alone.

- Arbitration: before the first hook report the screen decides, and a screen working→idle also
  yields `done`. After it, hooks own working/idle (the session calls `StatusDetector.Force`); the
  screen can still raise `blocked` when `LastVisibleBlocker` / `last_visible_blocker` turns on, and
  its turning off resumes `working` and clears a pending permission. A settled `idle` verdict with
  `visible_idle` (Claude's `live_prompt_box`) also ends a working or blocked turn with no pending
  request, because an Esc interrupt, a terminal "No" or an API error sends no `Stop`. `Force` with
  the status the detector already holds is a no-op, so that verdict can settle while hooks report.
  The session serializes detector access (`_detectorGate` / `_detector_lock`) between the poll thread
  and hook requests.
- ⚠ Permission button: the hook call long-polls for at most `AgentHook.PermissionWaitMs` (1 s;
  Python `PERMISSION_WAIT_SECONDS`). Claude shows its terminal dialog only after the hook returns, so
  the wait stays short. `POST /agents/{id}/permission {request_id, decision}` answers a waiting hook,
  which prints `{"hookSpecificOutput":{"hookEventName":"PermissionRequest","decision":{"behavior":...}}}`,
  and sets the status back to `working`. On timeout the bridge drops `pending_permission` (the status
  stays `blocked`) and the hook prints nothing, so the terminal dialog takes over; a decision that
  lands between the timeout and that drop still reaches the hook.
- ⚠ `/permission`, `/seen` and `/dismiss-error` take no token, like the other agent routes: the
  origin guard stops browsers, but any local process of the same user can answer a pending request
  during its 1 s window. Accepted, since such a process can already type into the agent's terminal.
- `error {message, at}` is runtime-only (`ToPayload`, never `ToJson`): a failed start or auto-start
  (`AgentRecord.StartError` / `start_error`: CLI not found, missing worktree, unknown kind) wins,
  else a session's non-zero exit not caused by Stop (carried on its `Snapshot().Error`). A successful
  start clears the start error; `POST /agents/{id}/dismiss-error` clears both; exit code 0 reads as
  `stopped`.
- Exit is broadcast at once: `AgentSessionRegistry.Exited` (Python `on_exit`) fires from the PTY
  exit callback for the still-registered session. The poller broadcasts only real payload changes.
  C# reads and sends each status under one `StatusGate`, so a stale snapshot never goes out last.
- Every payload and `agent-status` event carries `status`, `status_since` (ISO UTC, seconds),
  `activity` (only while working), `pending_permission` and `error` (only while error), built by
  `AgentRoutes.StatusJson(session, record)` (Python `routes/agents.status_json`); a payload is
  `ToPayload()` overlaid with it. The record keeps only the last reported status and its
  `StatusSince`, so a stopped agent keeps its stopped-since time.
- Tests: `Agents/AgentStatusStateTests.cs`, `Agents/AgentHookTests.cs`,
  `Agents/AgentLifecycleStatusTests.cs`, `tests/unit/test_agent_live_status.py`, contract cases in
  `tests/fixtures/bridge_contract/agents.cases.json` (the `token` step mints an agent's bearer token).

## Clearing the conversation (both bridges)

When the user clears the CLI's chat (`/clear` and its aliases), the agent window drops the old turns at
once, not on the next reopen. Each CLI adapter defines its own clear (C# `ICliAdapter.ClearCommands` /
`HookReportsClear` / `RepaintInput` in `Skills/CliAdapters.cs`; Python class attributes
`clear_commands` / `hook_reports_clear` / `repaint_input` in `llm/cli_adapters.py`). The launch turns it
into a `ClearWatch` (`Agents/HistoryClear.cs`, Python `bridge/agents/history_clear.py`), carried on
`AgentLaunch.Clear` / `.clear` into `AgentSessionRegistry.Start(..., clear)`.

| CLI (adapter) | Commands | Signal | Repaint |
|---|---|---|---|
| Claude Code (`claude`) | `/clear`, `/reset`, `/new` | `SessionStart` hook, source `clear` (menu picks too) | Ctrl+L |
| Claude without the status hooks (no bridge URL/agent id, or no `--settings` emitted) | same | typed input | Ctrl+L |
| Codex (`codex`) | `/clear`, `/new` | typed input | — |
| Kimi Code (`kimi-cli`) | `/new`, `/clear` | typed input | — |
| Gemini CLI (`gemini`) | `/clear` | typed input | — |
| Shell, stand-in binary | — | none | — |

- Clear: `AgentSession.ClearHistory()` (Python `clear_history()`) sends `ESC[3J` down the output path,
  so the tap's history (C#) and every attached xterm's scrollback are erased in order with the CLI's
  output. ⚠ A PTY chunk can end mid-sequence (`\e[38;2;1`); an ESC there aborts the CSI in the tap
  and in xterm and prints its tail as text, so the clear goes out at once only while the tap is in
  ground state (`ScreenTap.InGround` / `in_ground`, pyte's `_taking_plain_text` in Python) and
  otherwise waits, flagged, until after the next output chunk that leaves the tap in ground state.
  It then writes the repaint input after `RepaintDelay` (300 ms), and fires `Cleared` / `on_clear`,
  which broadcasts `{"type": "agent-history-cleared", "id"}`. The web empties that agent's prompt
  list (`promptNavStore.clear`, from `AgentWindowLayer`); the transcript-based list refills from the new
  session id on its next read.
- ⚠ Claude Code 2.1 prints no clear sequence on `/clear` (verified on a PTY): the old turns stay on
  screen and in the scrollback without this. Ctrl+L wipes the visible rows and redraws the prompt.
- Typed detection (`TypedLine`) follows `AgentSession.Write`: a line submitted with CR (Enter)
  whose first word is a clear command matches; backspace edits, Ctrl+U/Ctrl+C reset, a bracketed
  paste without a line break counts. Only CR submits: LF (Ctrl+J adds a composer line in Codex and
  Gemini) and any CR/LF inside a paste (tracked between `ESC[200~` and `ESC[201~`) make the line
  unknown. A line touched by cursor keys, Tab completion or other control keys is unknown and never
  matches, so a clear picked from a menu or recalled from history is missed for typed CLIs. Text the
  bridge types (`InjectWhenIdle` → `Type(data, injected: true)` / `_type(..., injected=True)`) skips
  detection (`TypedLine.Feed(data, injected: true)` only marks the line unknown until its CR).
- The hook path is chosen from what was really launched: `AgentLaunch.StatusHooks` is true only when
  the status hooks were emitted (a hook endpoint exists and `AgentSessionOwnership.CanRunHooks`, i.e. a
  bridge executable runs the hook commands; Python: real claude with an MCP endpoint). Without it typed
  watching stays on and the launch context is typed (see "Current-view context on launch").
- Tests: `Agents/HistoryClearTests.cs`, `tests/unit/test_agent_history_clear.py`,
  `web/src/agents/prompts/promptNavStore.test.ts`, `web/src/agents/AgentWindowLayer.test.tsx`, contract
  case `a_clear_session_start_hook_is_accepted_and_leaves_the_status`.

## Python development/reference implementation

The Python bridge uses the same `session_tracking_id` and per-launch file format. Both manual
starts and autostart install a `SessionStart` hook from `agents/session_ownership.py`, run with the
bridge's Python interpreter and an absolute script path. The helper uses only the standard library
and works from any worktree. Resume reads only that launch's file, following `/clear` and interactive
`/resume`; missing or malformed events retain the saved ID. Idempotent starts retain the actual
PTY's tracking metadata, and late events from earlier launches cannot replace the current session.

> Removed dead components: `AgentRail`, `AgentWindow`, `AgentFullScreen`, `AgentTab` and `useFullScreenAgentId` (plus their tests/CSS) are deleted -- `ActivityPanel` + `AgentTerminalDock` replaced them. Mentions of those names below are historical; the live flow is `windowActions.ts` + `ActivityPanel`.

`ActivityPanel` handles Ctrl/Cmd+Alt+Up/Down in the window capture phase to cycle agents, wrapping
at either end. It uses the same selection path as the dropdown, shows the Agents tab, expands a
collapsed panel, preserves full screen, and focuses the selected terminal. Modal dialogs keep their
keyboard input. The dropdown's tooltip documents these shortcuts.

### Agent status on the web

Six wire statuses: `stopped`, `idle`, `working`, `blocked`, `done` (finished, not yet seen), `error`.
Roll-up priority is blocked > error > done > working > idle; stopped never counts.

| Piece | File | Role |
|---|---|---|
| Types | `state/types.ts` | `AgentStatus` (the six); `AgentStatusFields` (`status_since`, `activity`, `pending_permission`, `error`) on `AgentRecord` and the `agent-status` event |
| Store | `agentStore.ts` | The one status guard (`normalizeAgentStatus`, on `setList`/`upsert`/`applyStatus`): an older bridge's `exited` becomes `error` (non-zero exit) or `stopped`, any other unknown value `idle` (an `exited` event's own `exit_code` wins); `applyStatus` keeps the event's extra fields; `upsertIfCurrent` lands an HTTP reply (`/seen`, `/permission`, `/dismiss-error`) only when its `status_since` is not older than the stored one |
| Roll-up | `statusRollup.ts` | `effectiveStatus` (an open ask_user question makes a live agent `blocked`), `rollup` -> `{top, count, counts}`, `count` = blocked + error + done, `counts` per status (the panel's header chips) |
| Question counts | `agents/agentStore.ts` (`open_questions`, `setOpenQuestions`, `openQuestionCount`, `useOpenQuestionCount`) | The bridge counts each agent's open ask_user questions in the workspace it asks into: `open_questions` on every `GET /agents` row and on the `agent-questions` event (`{type, id, open_questions}`, global, sent on ask, answer, skip, revise, "Add diagram", an attached option diagram and a delivered batch). `upsert` keeps the last count when a payload lacks it (`agent-status` and the single-agent replies do not carry it). The LED "?", the "N questions" pill, the tab roll-ups, `agentAttention` and `agentStatusSync` read it, so nothing depends on the active tab or a canvas doc (see `ai-questions.md`) |
| Shapes | `StatusIndicator.tsx`, `AgentLed.tsx` | `dot` 8px (tabs, strips), `icon` 16px (collapsed-strip avatars); pulse circle "?", square "!", check circle, spinner, ring; animations stop under `prefers-reduced-motion` |
| Row tint | `activity/AgentSwitcherRow.tsx` (`AgentRowButton`), `ActivityPanel.css` | The dropdown trigger, its options and the full-screen `AgentList` rows draw no status dot: `data-status` (the effective status from `agentStatusText.useAgentStatus`, shared with `AgentLed`) tints the row's background instead, `--st-<status>` mixed 14-16% into `--bg-raised` (working blue, blocked amber, error red, done green, idle plain `--bg-raised`, stopped the darker `--bg-inset`), so agents no longer look like the plain `--bg-raised` question cards; a visually hidden span (and the trigger's `aria-description`) still speaks the status label; the selected row is a 2px `--accent` inset ring, the only ring on a row (a diagram agent shows a "Diagram" badge instead), which leaves the tint visible; the tint rules sit after the row layout rules in `ActivityPanel.css`, so a layout rule cannot override the tint. Tests: `activity/AgentSwitcherRow.test.tsx` |
| Worktree tabs | `WorktreeStrip.tsx`, `agentAttention.tabRollups` | Dot + badge per tab from its agents (`workspace`/`shares_workspace_with`); the selected tab hides `done`; idle shows nothing |
| Rows | `activity/AgentStatusLine.tsx` | `working`: "Edit · src/x.ts" + live m:ss turn timer; `blocked`: "Asking permission: Bash(...)" + Allow (`POST /agents/{id}/permission`); `error`: message + Dismiss (`POST /agents/{id}/dismiss-error`); every timer shares one 1 s clock that runs only while a timer is shown |
| Toasts | `toasts/` | blocked until answered, error until closed, done `DONE_AUTO_CLOSE_MS` (6 s, paused while hovered or focused); one per agent, dropped when the agent leaves that status; text read from the live agent record; screen readers hear them through two always-mounted live regions (assertive for blocked/error, polite for done), cards carry no live role; a closing focused toast hands focus back to where it came from; buttons share the rows' `.agent-status-action` class (`--toast` modifier) |
| OS + sound | `agentNotifications.ts`, `notificationSound.ts` | OS notification for blocked and error, for done only when the page is in the background; sound only for blocked; `attentionTitle`/`attentionBody`/`BLOCKED_TEXT` are the one wording source for toasts, notifications and rows |
| Sync | `agentStatusSync.ts` | Announces (toast, OS notification, sound) effective status changes, so an open ask_user question plus a finished turn reads "needs you", not "finished"; a question closing on its own announces nothing (`statusAnnouncements`); marks the viewed `done` agent seen (`POST /agents/{id}/seen`), reconciles toasts, sends the desktop `agent-summary` (150 ms debounce, skipped when identical to the last one sent), runs shell commands; store emits that change none of its inputs (agents, tab, panel) are ignored; question counts live on the agent records, so canvas changes never reach it |

- "Looking at an agent" (`agentAttention.isLookingAtAgent`): it is the agent the panel shows on the
  active worktree tab, the panel is not collapsed, and the page has focus. No toast or OS notification
  fires for that agent, and a `done` there is marked seen at once.
- Desktop shell: the page calls `window.codechromaDesktop.reportAgents(summary)` with every agent's
  effective status (no `top`/`count`: the shell rolls the list up itself) and registers
  `onAgentCommand` for `select-agent` (switch tab, select, mark seen) and `permission`; the shell
  script parses the JSON, so listeners get an object. Both are optional, so the browser build works
  without the shell.
- ⌘⇧J / Ctrl+Shift+J opens the next blocked agent, oldest `status_since` first. ⚠ The page handles it
  only in a plain browser, and never while focus is in a terminal (`.xterm`); inside the shell its own
  script owns the key across all projects.

Wikis do not follow a tab: wiki-general and the plain wiki live in the main checkout and are tracked against the main branch tip (see `wiki-general.md`, "One wiki per project").

## Worktree tabs (C# bridge; supersedes the personal-worktree and branch-switcher notes below)

A tab is a worktree on its own branch: `BranchRecord` (`br_*`, `.codechroma/branches.json`, managed by
`Workspaces/BranchManager.cs`). Agents, diagrams and artifacts belong to a tab; main's checkout is never
a tab and never hosts an agent. Artifacts are not shared between tabs.

- `POST /branches/ensure` creates `wt-1` only when no records exist, returns `{branches, active}`.
- `POST /branches/new {name?}` creates the first free `wt-N` (or `name`), serialized under a lock so
  concurrent calls never pick one name. Base: `git fetch origin <default>` (20 s, `GIT_TERMINAL_PROMPT=0`),
  branch off `origin/<default>`; fall back to local `<default>` (`WorktreeOps.MainBranch`), then `HEAD`
  (no remote, fetch failed, empty remote). Always `--no-track`; the main checkout is never touched. Reply
  `{branch, fetched, warning}`: `warning` is set whenever `fetched` is false, never an error. The new tab
  becomes `active`.
- ⚠ The reply's `branch.dirty` is always 0 and runs no `git status`: a fresh checkout's first status
  rehashes every file ("racy git", 1–5 s on this repo). Every `WorktreeOps.Add`/`Attach`/`AddDetached`
  (Python `worktree.add`/`attach`/`add_detached`) starts `git update-index -q --refresh` in the
  background (`GitRunner.WarmIndex` / `git_cmd.warm_index`). 🔴 It holds that checkout's `index.lock`,
  so every bridge git call in it (`GitRunner.Run`/`RunRaw`, `GitLong.Run`; Python `run_git_raw`,
  `run_git_long`) first waits for it (`AwaitIndexWarm` / `await_index_warm`): without that, a workflow's
  checkpoint `git add -A` right after the worktree was made failed and the step had no checkpoint, and a
  status would rehash every file a second time. Covers tabs, agent, PR and workflow worktrees. Tests:
  `WorktreeTabTests` `A_fresh_tab_refreshes_its_index_in_the_background_and_still_counts_later_edits` and
  `A_commit_right_after_a_fresh_tab_waits_for_the_index_warm_up_instead_of_failing_on_its_lock`,
  `test_agent_worktree.py`, contract case `new_twice_gives_wt_1_then_wt_2_without_a_remote`.
- `PATCH /branches/{id} {name}` renames the display name and the git branch (`git branch -m`); `id` and
  worktree path stay; 409 on an invalid, duplicate or held branch name. Attached agents' `branch` follows.
- Boot: `Program.cs` reconciles and registers every tab before main is analyzed and passes the active tab
  (unless its worktree is lost) as `WorkspaceRegistry`'s `warmTab`, which analyzes it in the background
  while main is. ⚠ The canvas always lands on that tab; without the warm-up its first request started a
  second full analysis only after main's (the C# engine has no cache), adding seconds before graphs and
  agent windows appeared (`The_active_tab_is_analyzed_at_boot_alongside_main_before_any_request`).
- `PUT /branches/active {id}`; `GET /branches` returns `{branches, active}`, each record with `name`,
  `dirty` (count of `git status --porcelain` entries) and `worktree_lost`.
- `DELETE /branches/{id}?worktree_too=` stops the attached agents' sessions first (so nothing holds the cwd),
  removes the worktree with `--force` (uncommitted changes never block it; unlocked), and only then deletes the
  agent records, so a refused removal (409) leaves the agents in place. Without `worktree_too` ("keep") the
  record stays, so the tab returns on the next open; `active` is cleared and the client picks a neighbour.
- `GET /branches/choices`, the open-existing-branch mode of `POST /branches`, and
  `GET|POST /agents/branch`, `POST /agents/branch/update` are removed (`MainBranchOps` is read-only now).
- `POST /agents` takes `workspace` (a `br_*` tab id). Without `attach_to` the agent shares that tab's
  worktree (`shares_workspace_with` = the tab, `AgentRecord.workspace` = the tab, `base_branch` = the tab's
  branch); `attach_to=main` or no `workspace` is a 400; an explicit `attach_to=pr-N` is respected. No
  personal sub-worktree (`NewWorktree`) is created any more. There is no cap on live agents.
  Older records with an empty `workspace` still load.

Tests: `dotnet/CodeChroma.Bridge.Tests/Workspaces/WorktreeTabTests.cs` plus the shared
`tests/fixtures/bridge_contract/{branches,agents}.cases.json`.

Several Claude sessions at once, each on its own branch in its own `git worktree` by default, each a
window on the canvas. `<main_root>/.codechroma/agents.json` is the registry (it spans every worktree,
so it lives in the main repo); an agent's own artifacts need no special handling — they already sit
in the `.codechroma/` of its worktree.

🔴 An agent can also be created with `attach_to` set to `"main"`, another agent's id, or a `pr-<n>`
id (a PR review workspace, see [`pr-workspaces.md`](pr-workspaces.md)) — this is what the canvas's
single "Run agent" button always sends, targeting whatever workspace the canvas is currently
showing. Every `attach_to` target, PR included, now shares that target's own `branch`/`worktree`
(`AgentManager.create`, via `WorktreeProvisioner.attach_to` for main/an agent, or `pr_target.worktree`
directly for a PR — `AgentManager._pr_target`, wired via `agent_manager.pr_lookup =
pr_manager.find_by_id` in `services.py`) — it skips `worktree.add`/`_install_skills`/`_seed_diagrams`
entirely, so its `claude` process runs in the *same directory* as another live one (or the PR's own
detached checkout). This is deliberate and explicitly requested: two agents attached to the same
worktree can genuinely edit the same files at the same time, with no locking — a later write can
silently clobber an earlier one's in-flight edit, and concurrent `git` commands there can race on
`.git/index.lock`. Nothing in this codebase mitigates that; it is a traded-off risk, not a bug to
fix. A PR's own worktree is a *detached* checkout (`worktree.add_detached`, "no local branch to hold
hostage") — an attached agent inherits that; a commit made there stays on a detached HEAD until
someone explicitly checks out a branch for it, and `AgentRecord.branch` is set to the PR's `head_ref`
as a label only, not a branch actually checked out in that worktree. `WorkspaceRegistry` (see
`graph-bridge-core.md`) aliases the agent id onto the target's (or the PR's) one shared `Workspace` so
the bridge itself doesn't double up file watchers/reanalyze over that directory — including its
`read_only` flag: a PR-attached agent's own interactive "regenerate"/"accept diff" routes stay 409
too, since they resolve to the same read-only `Workspace` instance the PR view uses (the agent's own
file edits, run directly by its `claude` process rather than through the bridge API, are unaffected).
`AgentManager.delete()` refuses to remove a worktree/branch still shared by another record, refuses
removing main's own worktree/branch through an attached agent, and refuses removing a PR's worktree/
branch through an agent attached to it (`_guard_shared_worktree`, keyed off `AgentRecord.source_pr`).

- `worktree.py` — `git worktree add/remove/move/prune` over `git_cmd`, the branch slug (`slugify`
  survives Cyrillic, emoji and 300-char titles, falling back to `agent-<n>`), and
  `worktrees_root(repo_root)`: `$codechroma_WORKSPACES_DIR` when set, else
  **`<repo>/.codechroma/worktrees/<agent-id>`** — deliberately *inside* the repo, so the directory
  that holds a branch hostage sits next to the code instead of in a home-dir path the user has no
  reason to know exists (which is how one worktree silently held a user branch for days). Nesting is
  safe because three separate exclusions already cover `.codechroma`: `live.py`'s `_IGNORED_DIRS`,
  `engine.py`'s `_IGNORED_DIRS`, and the repo's `info/exclude` — and `create()` now calls
  `ensure_excluded` **before** `worktree.add`, since between the two `GitSync` would read the fresh
  worktree as a few thousand untracked files. 🔴 The one hazard nesting adds and cannot remove:
  `git clean -xdf` in the main repo deletes ignored-and-untracked files, i.e. every agent worktree;
  `$codechroma_WORKSPACES_DIR` (which keeps the old `<root>/<repo-slug>/<id>` layout, since one
  external dir serves many repos) is the escape hatch. `legacy_worktrees_root()` exists only for the
  migration below and retires itself.
- `bootstrap.py` — why the feature works on a folder that isn't under git. `git worktree add` is
  impossible without a commit, and an *empty* first commit would hand the agent an empty directory,
  so initialization has to commit real code. `preflight()` returns `ready` / `no-git` / `not-a-repo`
  / `no-commits` / `nested`. ⚠ `nested` compares symlink-resolved paths on both sides (Python
  `Path.resolve()`, C# `Workspaces/RealPaths.Resolve`): git reports the real toplevel, so a project
  opened via `/tmp`, `/var` or a linked folder must not read as nested. `commit_plan()` reports what would land **in its default state** (every
  suspicious path pre-ticked for exclusion, `include=[...]` to keep one). 🔴 An existing `.gitignore`
  is never rewritten — the plan is computed against it and it is left alone.
- `manager.py` — `AgentRecord`/`AgentManager`: atomic (temp+rename) writes, no cap on live
  agents (the old 5-agent limit and its 409 are gone; `GET /agents` has no `max_agents`), skill install into each new worktree, and startup reconciliation
  (prune, clear dead pids, mark a vanished directory `worktree_lost` rather than dropping the card).
  🔴 `reconcile()` re-runs `install_skills` into every *existing*, present worktree: skills are
  installed once at `create()`, and the launcher's sync (`app.py`) only reaches the *main* repo, so a
  skill added to `SKILL_NAMES` after an agent was made would otherwise never reach that agent's
  worktree. `install_skills` replaces stale copies, so the re-sync is a no-op until a new skill
  appears.
  🔴 No `base_commit` field — see `diff_base()` above.
  `reconcile()` also runs two self-retiring repairs before the prune. `migrate_worktrees()` relocates
  anything still under `legacy_worktrees_root()` into `<repo>/.codechroma/worktrees/`; it iterates
  **git's own `worktree list`, not `agents.json`**, because a worktree can outlive its record (a test
  run left nine of them orphaned), and `worktree.move` falls back to `shutil.move` +
  `git worktree repair` for the cases `git worktree move` refuses (locked, submodules). It is a no-op
  the moment `$codechroma_WORKSPACES_DIR` is set. `_rename_shadowing_ids()` fixes an agent whose id is
  `workspaces.MAIN_ID`: 🔴 `set_active_workspace("main")` passes its guard as *the main repo*, so
  such an agent is unselectable on the canvas and its worktree becomes untraceable — which is exactly
  how the hostage branch above went unnoticed. `_unique_id` now treats `MAIN_ID` as taken, and also
  a leftover worktree or branch from a "×"-closed agent (see "Nothing prunes those" below) — it only
  picks the record's own id, not whether it will share a directory.
- **Runtime skill availability** — `terminal/agents.py` adds the bundled CodeChroma plugin directory
  to Claude Code launches with `--plugin-dir`; this applies equally to provisioned worktrees,
  `attach_to` workspaces, and nested/PR project roots. The plugin points at the same packaged skills
  as `skill_sync`, so the existing copy/reconcile behavior is unchanged. It writes no files into a
  launched project, adds no prompt text, and is not installed in Claude's global plugin directory.
  Plugin skill invocation names combine the plugin name with the skill's declared name, e.g.
  `/codechroma:codechroma-draw-diagram`, leaving project skills and their precedence intact.
  The separate headless `claude -p` pipeline continues to use the unnamespaced, project-synced
  skill commands from its prompts; those prompts are not sent through the runtime plugin.
  Non-Claude providers receive no Claude-specific flags, and a Claude adapter is recognized by the
  resolved provider rather than its executable filename. Frozen desktop builds include the
  manifest beside their bundled skill copies.
- `autostart.py` — `auto_start_agents()`, called from `app.py`'s `lifespan()` right after
  `registry.start_all()`, undoes what `reconcile()` just did: every record `reconcile()` left
  `stopped`/`pid=None` gets its `claude` respawned, so closing and reopening the app (or the desktop
  shell) brings every agent back up instead of leaving a card nothing can start. 🔴 Has to run inside
  `lifespan()`, not `reconcile()` itself: `PtySession.__init__` calls
  `asyncio.get_running_loop().add_reader(...)`, and `reconcile()` runs synchronously inside
  `BridgeServices.create()`, called from `create_app()` — before any event loop exists. Resumes the
  session id already stored on the agent; a fresh launch gets a UUID via Claude's `--session-id`
  option, so another Claude process in the same worktree cannot be mistaken for this agent. Legacy
  records without a session id start fresh. Skips a `worktree_lost` record (no `cwd` to spawn into) and swallows
  `AgentStartError`/any exception per record (logged, not raised) so one agent missing its worktree or
  `claude` binary never blocks the rest from coming up. No broadcast on success: no websocket is
  attached this early in boot, so a freshly-connecting client just reads live status off `GET /agents`,
  and the status poller (`app.py`'s `_poll_agent_statuses`, started right after) covers every change
  from here on.
- **Branch scope** — which agents belong to the branch main currently has checked out, and the reason
  the branch switcher no longer refuses to work while an agent is focused.
  - `AgentRecord.base_branch` (persisted, `manager._base_branch_for`) is the branch main was on when
    the agent was created; an `attach_to` agent inherits its target's, except a `pr-<n>` `attach_to`,
    which instead gets that PR's `base_ref` (`AgentManager.create`, bypassing `_base_branch_for`
    entirely — a PR's target branch is rarely whatever main happens to have checked out right now).
    This is *not* `record.branch`,
    which for an own-worktree agent is its technical `agent/<id>` and never equals anything main has
    out — so several agents can belong to one feature branch, each still isolated in its own worktree.
    🔴 `None` is the "written before this field" case and means **visible on every branch**; the web
    side folds an absent key into the same thing (`branchScope.baseBranchOf`) — an `undefined` compared
    against a branch name matched none of them, which hid every agent served by an older bridge.
  - 🔴 Superseded by worktree tabs (see "Worktree tabs"): `main_branch.switchable_branches`, `main_branch.checkout`/`update_branch`,
    `GET|POST /agents/branch`, `POST /agents/branch/update` and the canvas `BranchSwitcher` (with `branchStore`,
    `branchActions`, `branchScope`) were removed; main is read-only for agents, and `base_branch` comes from the tab's record.
    🔴 **Opening an agent's window is no longer coupled to a checkout at all.** It used to be
    (`openAgentOnItsBranch`: check the agent's `base_branch` out on main first, *then* restore the
    window) — removed after an incident where a dirty main tree made that checkout fail, and keep
    failing on every retry, permanently trapping the window behind `display: none` with no reachable
    close button (the rail's only click action was retrying the same failing checkout). An agent's own
    worktree is untouched by whatever main has checked out either way, so there was no technical
    reason for the coupling. `AgentWindow` no longer ORs `isAgentOnBranch` into its `hidden` check at
    all — visibility is `minimized`, full stop, for every agent regardless of branch.
    `isAgentOnBranch`/`baseBranchOf` still exist, purely for the rail's own dimmed/`on <base_branch>`
    display (below) and for `settleActiveWorkspace` (hands the canvas back to main when the *active
    workspace* it was drawing — a separate concept from window visibility — goes out of scope,
    including on a `branch-changed` ping from another browser window).
  - An out-of-scope agent keeps its rail row, dimmed (`.agent-rail-item-off-branch`) and labelled
    `on <base_branch>` purely as information; clicking it minimizes/restores its window exactly like
    any other agent's row, never a checkout. ⚠ A hidden agent whose row disappeared too would be
    unreachable and easy to forget while it still runs — that's still true, it just no longer needs a
    branch match to reach the window itself. An off-branch row also carries its own close button
    (`.agent-rail-close`, `AgentRail.tsx`) beside the card — a quick way to remove such an agent
    without opening its window first, kept from the incident fix above even though every window is
    reachable again now.
- `diagram_seed.py` — copies main's `.codechroma/{c1,patterns}.json` (+ their `-layout.json` siblings)
  into a new agent's worktree once, at `create()` time (`_seed_diagrams`, right after
  `_install_skills`), so a fresh agent opens with main's last diagrams instead of the canvas seeing
  `has_diagram: false` and auto-firing a background `claude -p` regeneration the moment its Patterns/
  C1 view mounts. Reads paths off `diagram_registry.DIAGRAMS`' own `artifact_path`/`layout_path`
  callables rather than re-deriving them, so a new `DiagramSpec` entry is seeded for free. 🔴 Not the
  same mechanism as `workspaces.py`'s `c1_source_root`: a PR workspace *permanently borrows* main's
  C1 because a PR never diverges from what it reviews, while an agent branch is meant to diverge, so
  this seeds a real, independent copy the agent then owns — the existing stale/fingerprint check
  already used for post-generation edits is what later tells the agent's own diagram apart from
  main's.
- `sessions.py` — `AgentSessionRegistry`, the long-lived PTYs. A session outlives any one WebSocket,
  so reloading the page never kills an agent. 🔴 **A reattach is a redraw, not a replay.** There is
  deliberately no scrollback buffer: any bounded byte buffer is truncated at an arbitrary offset, so
  the replay can start mid-CSI, and the sequences that *establish* screen state (alt-screen enter,
  scroll region, bracketed paste, the opening SGR) are the oldest bytes and the first evicted — the
  new xterm then sits in default mode while the agent believes it is on the alt screen. `attach()`
  instead queues `ScreenTap.render()`, an escape-sequence redraw of the `pyte` screen the status
  detector already maintains, and `resync()` repeats it once the client reports its own geometry
  (`terminal/server.py`'s `_bridge_managed_session`). Python trade-off: a reattach shows the
  current screen, not history above the fold. C# `Terminal/ScreenTap.cs` also keeps the parsed rows
  that a line feed or a shrink scrolls off the top (`HistoryLimit` = xterm's 5000, stored as styled
  runs, none on the alt screen or from `CSI S`, cleared by `ESC[3J` / `ESC c`) and `Render()` replays
  them as plain lines first, each row whole (no breaks at the current width): xterm's autowrap
  soft-wraps a row wider than the window and re-wraps it on every later resize, so history replayed
  into a narrow window widens with it — still parsed cells, never raw bytes. ⚠ A CSI with a private
  prefix is a different command than its final byte suggests: `Dispatch` drops every `>`/`<`/`=`
  CSI (claude's modifyOtherKeys `ESC[>4m` would otherwise underline everything, kitty keyboard
  `ESC[>1u`/`ESC[<u` would restore the cursor) and lets `?` through only for modes (`h`/`l`) and
  selective erase (`J`/`K`); Python strips the same `m`/`u` sequences before pyte sees them
  (`_PRIVATE_KEYBOARD`). The C# tap also keeps SGR 2 (dim); pyte has no dim attribute. The C# tap keeps
  separate main and alt buffers like xterm (`?1049h` saves the main cursor and clears alt, `?47h` /
  `?1047h` switch without the cursor save; a resize resizes both; history only comes from main) and
  tracks the private modes a fresh xterm would lack (DECCKM 1, autowrap 7, mouse 1000/1002/1003,
  focus 1004, mouse encodings 1005/1006/1015, bracketed paste 2004) plus the scroll region.
  `Render()` on the alt screen first leaves alt (`?1049l`, so a window that followed the stream
  clears its main screen, not alt), draws the history and main screen, puts the cursor at the saved
  main position and re-enters with `?1049h`, then draws alt; after the cells it replays the set modes,
  `?7l` when autowrap is off and DECSTBM, then the final CUP. Without that replay a reattached
  fullscreen agent would sit in a window with no mouse tracking (wheel scrolls nothing) and the
  wrong buffer. Python replays the same modes from pyte's `screen.mode` (private modes stored as
  `n << 5`) and the margins, and sends `?1049h` first when the alt screen is on; pyte keeps one
  buffer, so Python cannot restore the main screen behind it. 🔴 **One paint per attach.**
  `useXtermSession` measures its box with `FitAddon.proposeDimensions()` before connecting, fits,
  records that size and passes it to `TerminalClient.connect(agent, workspace, size)`, which puts it
  on the socket as `?rows=&cols=` (`TerminalRoutes.QuerySize` / `_query_size`, clamped 1..1000 like a
  resize frame). `Attach(size)` (Python `attach(size)`) then, under `_gate`, records that size on the
  consumer, makes it the size owner, resizes the PTY and tap, and sends a single
  `Render(withHistory: true)`; its first resize frame is then not a first report, so no second
  clear+redraw follows. Without a size (a hidden or not-yet-laid-out box, or an older client) the old
  path stays: `Attach()` sends the screen only (the history too once the process has exited) and the
  first-resize `Resync` sends the history once. The own-PTY shell path starts its PTY at the query
  size. 🔴 A hidden or not-yet-laid-out box sends no size at all (it would leave xterm's 80x24
  default, shrinking the PTY so a background agent prints at 80 columns); the first measurable refit
  sends the real size. A laid-out 0px box counts as unmeasurable too: it measures FitAddon's 2x1
  floor. Tests: `SizeOwnerTests` (attach with a size), `TerminalSocketTests`, contract cases
  `an_agent_window_connecting_with_a_query_size_runs_the_pty_at_that_size` and
  `a_plain_shell_connecting_with_a_query_size_starts_at_that_size`, `useXtermSession.test.tsx`,
  `TerminalClient.test.ts`. A resize never restarts the agent: claude's fullscreen renderer repaints
  the whole conversation at the new width itself.
  🔴 Entirely separate from `skill_agent`'s registry: if the two touched, regenerating a C1 diagram would kill the user's sessions. `atexit` + the lifespan
  kill leave no orphans. `agent_run_env(agent_id)` injects `CODECHROMA_WORKSPACE_ID=<agent id>` (and `CODECHROMA_BRIDGE_URL` when the bridge's URL is known, `questions.launch.identity_env`; C#: `BridgeAddress.ExportIdentity`) into
  the PTY env (both `routes/agents.py`'s `start` and `autostart.py` pass it via
  `AgentSessionRegistry.start(..., env=...)` → `PtySession(env=...)`). Without it the diagram skills
  fall back to the `default` (main) workspace and write `.codechroma/*.json` into main while the agent
  works in its own worktree — a change the canvas never reads, and the agent's own workspace can't
  either.
- **Provider-routed windows (`agent` kind, 061).** A record created as `kind="agent"` resolves its
  🔴 **One size owner per PTY** (C# `AgentSession.Resize(consumer, …)`, Python
  `resize_from`, which also does the first-report `Resync`): several windows can attach to one agent (two desktop tabs, a browser plus
  the app, a reload's old socket), and each used to resize the PTY, so the width flipped between
  them and claude redrew at each width (narrow rows, repeated blocks). Now a window's first size
  report or the owner's resizes the PTY; other reports are only remembered. Input or mouse bytes
  from a window (`AgentSession.Input`/`InputBytes`, Python `input`/`input_bytes`) claim it at
  that window's last size, and detaching the owner hands it to the newest remaining window that
  reported one. A resize to the size the PTY already has is a no-op. Tests: `Agents/SizeOwnerTests.cs`,
  `tests/unit/test_agent_sessions.py`, contract case
  `two_windows_on_one_agent_size_its_pty_by_the_one_the_user_types_in`.
  CLI at launch through the LLM provider mechanism instead of the fixed `effective_cli`. `launchAgent.ts`
  (and `attachAgent.ts`, which forwards into it) always requests this kind now — the one-click "Run
  agent" button, PR-review attach, and the diagram task flow all go through it; there is no UI path
  left that creates a plain `claude` record (only direct API use still can, since the backend still
  defaults `kind` to `"claude"` when a caller omits it). Both
  `routes/agents.py`'s `start` and `autostart.py` now call `agent_cli(record.kind, …)`
  (`terminal/agents.py`), which routes `kind="agent"` through `llm/resolve_cli` under the
  `parallel_agents` call site's `agents` group and folds resume/initial-prompt into the argv (so a
  `"task"` context first message still reaches an `agent` window). The caller merges the resolver's
  env overrides under `agent_run_env`'s `CODECHROMA_WORKSPACE_ID`, so the workspace id wins any
  collision. The resolved binary is stored back on the record as `resolved_cli` (persisted,
  additive), surfaced via `to_payload` so the window/rail can show which CLI actually launched. A
  plain `claude` record (FR-012) is untouched: it takes the assistant's `effective_cli` directly and
  leaves `resolved_cli` empty, which the front end maps back to the `claude` label. The status
  detector for an `agent` window uses the manifest of the CLI adapter it resolves to
  (C# `AgentLaunch.DetectorKind`, set by `TerminalAgents.Resolve` from the same resolution; Python `terminal/agents.py` `agent_launch(...).detector_kind`, from the same single resolution, so Claude gets
  `detect/claude.toml`; a stand-in binary behind the claude adapter keeps the `agent` kind); codex, gemini and kimi use their own `detect/<adapter>.toml`, with an idle fallback when nothing matches.
  🔴 Before this, every `agent` window looked up the missing `detect/agent.toml`, never looked idle, and
  so never got its `ask_user` answers typed. Tests: `QuestionAgentWiringTests.cs`,
  `test_question_agent_wiring.py`.
- **Current-view context on launch.** A user-launched agent (the canvas's single "Run agent" button,
  always attached to the active workspace) gets hidden context telling it what the user was looking
  at — active view and the
  focused item (e.g. the epic open in the AI brief plus its `source_ref`, the C1 system name +
  description, the patterns count, or the custom-diagram title). It is built on the frontend from
  state already loaded at click time (`web/src/agents/viewContext.ts::buildViewContext`), kept in the
  workspace-scoped `viewContextStore`, and carried to the bridge as `POST /agents`' `context` field,
  which `AgentManager.create(..., context=...)` persists on the `AgentRecord`.
  🔴 **Hidden, and only with the user's first prompt, when the CLI has the hook.** For such a launch
  nothing is typed into the PTY and the agent gets no turn of its own. A CLI agent without it falls
  back to the typed `[Context] … Please acknowledge` turn (`AgentRoutes.TypedViewContext` /
  `typed_view_context`, via `InjectWhenIdle` once the CLI idles).
  `POST /agents/{id}/start` calls `AgentManager.consume_context()` (which clears the field so a
  resume/restart never re-delivers it) and, on a fresh start of a CLI that can take hidden context,
  holds the wrapped line on the session (`AgentSession.HoldPromptContext` / `hold_prompt_context`,
  text from `AgentRoutes.ViewContext` / `routes/agents.py::view_context`). The first
  `UserPromptSubmit` status hook (`POST /agents/{id}/hook`) takes it (`TakePromptContext`, handed out
  once) and replies `{"ok": true, "additional_context": "…"}`; the `agent-hook` subcommand
  (`AgentHook.cs` / `agent_hook.py`) prints it as
  `{"hookSpecificOutput": {"hookEventName": "UserPromptSubmit", "additionalContext": "…"}}`, which
  Claude Code adds to that prompt without showing it. Later prompts get nothing. The hook stays
  fail-open: any error prints nothing and never blocks the prompt. A held context lives in memory
  only, so a bridge restart before the first prompt drops it.

  | CLI | View context |
  |---|---|
  | Claude Code with the status hooks emitted (`AgentLaunch.StatusHooks`) | Hidden, added to the first prompt via the `UserPromptSubmit` hook |
  | Claude without the status hooks, Codex, Gemini, Kimi, a stand-in binary behind the claude adapter | Typed `[Context]` turn once idle (`AgentLaunch.PromptContext == Typed`) |
  | `shell` | None |

  The capability is per adapter: `ICliAdapter.HiddenPromptContext` (C#, `Skills/CliAdapters.cs`,
  true only for `ClaudeAdapter`) and `hidden_prompt_context` / `delivers_hidden_prompt_context`
  (`llm/cli_adapters.py`); `TerminalAgents.Resolve` / `agent_launch` copy it onto
  `AgentLaunch.PromptContext` / `prompt_context` (`PromptContext.Hidden` / `HIDDEN`) only when the status
  hooks were emitted; every other CLI launch gets `Typed` and a shell `None`. Tests:
  `AgentLifecycleStatusTests.cs` (never typed into an idle window; first prompt only),
  `AgentHookTests.cs`, `test_bridge_agents_route.py`, `test_agent_live_status.py`, contract case
  `a_view_context_is_consumed_on_start_and_a_shell_gets_none`.
  `AgentSession.inject_when_idle` / `InjectWhenIdle` still exists for question answers (see
  [`ai-questions.md`](ai-questions.md)): it polls the session's `ScreenTap` for the idle prompt and
  types text, then Enter as a separate write after `context_inject_submit_delay_seconds` (C#
  `AgentSession.SubmitDelay`, 0.3 s: Claude Code reads one write of text plus Enter as a paste),
  giving up quietly if the agent never idles. Tunables: `agents_routes` `context_inject_attempts` /
  `context_inject_interval_seconds` / `context_inject_submit_delay_seconds`. The text may also be a
  builder (Python: async callable, C#: `Func<string?>`) run once the agent idles; a null result types
  nothing and resolves `False`.
  🔵 **`context_kind` splits the delivery.** `AgentRecord.context_kind`
  (`"view"` default, or `"task"`) rides alongside `context`; `consume_context()` returns both as a
  `(text, kind)` pair, called up front in `post_agent_start` (before argv is even built). `"view"`
  takes the hidden first-prompt path above. `"task"` is passed straight to
  `agent_cli(..., initial_prompt=text)`
  (`terminal/agents.py`), which appends it as a positional argv entry for the `claude` binary — so the
  CLI process starts already answering it, and the window the user opens already shows the agent's
  question instead of an empty prompt. `DrawDiagramButton`'s "Draw…" button
  (now via `DrawDialog`, see `web-canvas-shell.md`) is the one caller today: `attachAgent`/`launchAgent` accept an optional `task`
  string that, when given, takes priority over `context` and is sent with `contextKind: "task"`.
  🔴 **`context` is control-character-free by construction** (`manager._clean_context`, applied in
  both `create()` and `AgentRecord.from_json`, so a record persisted by an older build is cleaned on
  load too): every C0 char (CR, LF, ESC), DEL and C1 is replaced with a space (not dropped — "a\nb"
  must stay two words) and the result is whitespace-collapsed to one line, leaving an empty string as
  `None`. Neither kind passes through a PTY as keystrokes any more (`"task"` is an argv entry,
  `"view"` hook output), but the same `_clean_context` runs on every `context` regardless of kind.
- `status.py` + `detect/<kind>.toml` (C# `Agents/StatusDetector.cs`, same manifests embedded) — the
  LED. A port of herdr's rule engine (`src/detect/manifest.rs`, Apache-2.0): each manifest
  (`claude`, `codex`, `kimi` with alias `kimi-cli`, `gemini`) is a list of `[[rules]]` with a
  `state` (`idle`/`working`/`blocked`/`unknown`), a `priority`, a `region` of the input
  (`osc_title`, `osc_progress`, `whole_recent`, `bottom_non_empty_lines(N)`, `prompt_box_body`,
  `after_last_horizontal_rule`, `last_non_empty_above_prompt_box`, the Codex `›` prompt-marker
  regions, ...) and nested `contains`/`regex`/`line_regex`/`all`/`any`/`not` gates. The
  highest-priority matching rule wins, file order breaks ties (rules are sorted once at parse time
  and evaluation stops at the first match; each region's text, lower-cased text and lines are sliced
  once per screen). `visible_working` is accepted for herdr compatibility but unused. The poller
  re-runs the rules only when `ScreenTap.Generation` (bumped by every feed/resize), the title, the
  progress or the foreground process changed (the `ps` foreground probe is cached 5 s and skipped
  once a session is hooked, since hook status wins anyway; it costs two forks per refresh and
  endpoint scanners inspect every exec); the cached verdict still goes through
  `StatusDetector.Settle` each poll, so the time-based gates keep running. The screen is the whole **rendered**
  screen (`tail_lines = 200`, `terminal/screen_tap.py` / `ScreenTap.cs`), so a dialog is read by
  its structure (prompt box between two `─` rules, footer after the last rule) rather than by a
  phrase anywhere in the tail: "Esc to cancel" quoted in scrollback no longer reads as blocked.
  Regexes use literal characters, which .NET and Python read alike; a counted region names at most
  `MaxRegionLines` / `MAX_REGION_LINES` (10 000) ASCII-digit lines. The manifests are ported from
  herdr under Apache-2.0: `detect/LICENSE-herdr.txt` ships beside them (embedded in the C# bridge).
  Shared screens and expected verdicts live
  in `tests/fixtures/agent_screens/` (`cases.json`, `regions.json`), run by `test_agent_status.py`
  and `StatusDetectorTests.cs`. A working→idle change without visible idle chrome (`visible_idle`)
  waits for 3 more sightings or 700 ms (herdr's `PendingIdleConfirmation`), then the 250 ms
  hysteresis and ≤4 pushes/second apply. The last verdict's `visible_blocker` is exposed as
  `last_visible_blocker` / `LastVisibleBlocker` so hook-reported status can still yield to a dialog
  on screen. A foreground process outside the manifest's `process` list holds.
  🔴 Unknown means *hold*, never `idle`: an `unknown`/`skip_state_update` rule (transcript viewer,
  model picker), a foreign process and a malformed manifest (bad TOML, unknown key/region/state,
  bad regex) all hold. No match holds too, except where a manifest sets `no_match = "idle"`
  (codex, kimi, gemini: herdr's known-agent idle fallback, since they have no idle chrome rule).
  ⚠ The manifests are runtime data files, so they are read through `resources.py`'s `resource_path`
  (kind `"detect"`) and (for any bundled bridge) must be shipped next to it — otherwise they 404 there.
- Session ownership — fresh Claude sessions receive a UUID from CodeChroma through `--session-id`
  and save it with their agent record. Restarts use that exact ID with `--resume`; transcript `cwd`
  and modification order are never used to infer ownership, since external terminals can use the
  same worktree and attached agents intentionally share one.
- `publish.py` — "Create PR": `git push -u origin <branch>` then `gh pr create --fill`. Every
  blocker is a preflight reason the button renders **as its disabled label**, never a post-click
  error. Uncommitted files are not a blocker but a forced choice (commit them, or publish without).
  `gh` runs in its own process group so a timeout kills what it spawned too. There is deliberately
  **no local merge** — that would be the first time the app wrote into the user's working copy.
- Lazy bring-up: an agent workspace is built on **first access**, not at creation. `Workspace.analyze`
  seeds the new engine from the main checkout's parse (`GraphEngine.seed`) and `reanalyze()`s only the
  divergent files, so switching a 50k-line repo takes seconds. No cache (main not analyzed yet) → an
  honest full analyze with `state: "analyzing"` reported, never a silent wait. Idle workspaces unload
  after 10 minutes, keeping `.codechroma/graph.db`.
- ⚠ The bridge writes `.codechroma/` and its three installed skills into the repository's
  `info/exclude` (`git_cmd.ensure_excluded`). `--git-path` resolves to the **common** git dir even
  from a linked worktree, so this covers every checkout — deliberate: without it every agent worktree
  is permanently dirty, its diff layer opens full of our own files, and `git worktree remove` always
  needs `--force`. It is untracked and local, never committed or shared.
- Routes: `GET|POST /agents`, `DELETE /agents/{id}?worktree=&branch=&force=`,
  `POST /agents/{id}/{start,stop,recreate-worktree,pr,seen,dismiss-error,permission}`,
  `POST /agents/{id}/hook` (bearer token of that agent), `PATCH /agents/{id}/window`,
  `GET /agents/{id}/pr-preflight`, `GET /agents/git-preflight`, `POST /agents/git-init`,
  `POST /workspaces/{id}/activate`, `GET /workspaces/{id}/status`,
  `GET /agents/{id}/questions` and `POST /agents/{id}/questions/{qid}/{answer,skip,revise,request-diagram}`
  (see [`ai-questions.md`](ai-questions.md)). Lifecycle pings
  (`agent-added`/`agent-removed`/`agent-status`/`agent-history-cleared`/`agent-questions`) travel over the existing
  `WS /repos/{id}/events` — no new socket.
- 🔴 Agent processes start **from the bridge**, never the renderer: that is the only way they inherit
  the PATH the bridge's `RuntimeEnvironment` captures from the user's login shell (see [`runtime-environment.md`](runtime-environment.md)), without which a Finder-launched app can't find
  `/opt/homebrew/bin/claude`. `WS /ws/terminal?agent=claude&workspace=<id>` *attaches* to the managed
  session (resolved from `websocket.app.state.services.agent_sessions`, the per-app
  `AgentSessionRegistry`); with no `workspace`, it spawns a per-socket PTY exactly as the plain
  terminal panel always has.
  If creating an agent succeeds but starting its process fails (for example, `claude` is missing from
  the bridge's PATH), the canvas opens that agent's window and renders the launch error in its own
  terminal area; the unrelated app shell terminal is not opened.
- Canvas side: `web/src/agents/`. `AgentWindowLayer` is `position: fixed` **above** `.canvas-stage` —
  screen coordinates on purpose, so a window never scales with zoom. ⚠ Not registered with feature
  002's `collisionStore`: different coordinate space, explicitly out of scope there. 🔴 Minimizing
  uses `display: none` and the layer renders **every** agent, minimized or not — it used to filter
  them out before rendering, which unmounted the xterm and made each restore a full reattach; the
  CSS, the comment in `AgentWindow.tsx` and `AgentWindow.test.tsx` all assumed otherwise, and only
  `AgentWindowLayer.test.tsx` + `e2e/agent-windows.spec.ts` now pin it. The status shapes and colours
  live once in `styles.css` (`.status-ind`/`.status-badge`/`.status-chip`, `--st-*` tokens; see "Agent
  status on the web" above), and `App.tsx` passes `useActiveWorkspace()` as the engine
  client's `repoId`, so switching agents moves **every** canvas request at once. `HttpEngineClient`
  drops pings whose `workspace` isn't the one it is drawing (absent key = `main`). The layer also
  carries `data-active-workspace` for the e2e specs: once a workspace is `ready` nothing on screen says
  which one it is, and the spec used to infer it from the branch switcher being disabled — a proxy that
  stopped existing when the switcher became usable everywhere.
- 🔴 **A window owns its active workspace.** `agentStore.setList` never adopts the bridge's
  `active_workspace` — otherwise a second window on the same project (a PR tab, a branch tab) would be
  dragged onto whatever the first one last opened, and the old "adopt on first list" raced the boot's
  tab selection. The bridge no longer pushes `workspace-activated` at all. The persisted value (written
  by `POST /workspaces/{id}/activate` in both bridges) is read once, at boot, by
  `worktreeActions.ensureWorktrees`, and only to reopen the last-viewed PR review (see
  [`pr-workspaces.md`](pr-workspaces.md)). A desktop repo tab loads `/` with no `?workspace=`; a
  PR tab loads `?workspace=pr-N`, see [`desktop-app.md`](desktop-app.md).
- A window can be docked into the resizable left-side `AgentTerminalDock` in `.canvas-main-row`.
  `agentDockStore` keeps a session-local ordered list of attached agent ids and the selected tab;
  every docked terminal stays mounted while switching tabs. Collapsed, the dock shrinks to a 28px
  strip holding a column of status LEDs, one per docked agent; clicking one selects it and expands the
  dock, and clicking anywhere else on the strip expands it too. Ctrl/Cmd+Shift+O (window-level, capture
  phase) expands the dock and focuses the active terminal via `agentDockStore.openAndFocus()`'s
  `focusRequest` counter → `AgentTerminal`'s `focusRequest` prop. Inactive tabs are filled pills (they
  look clickable); the active tab is flat, bold and non-interactive-looking. (The right-side `AgentRail` no longer uses
  `AgentLedStrip`: its collapsed form is `AgentsCollapsedBar`, see "Agent panel modes" below.) Docking hides the floating window without
  persisting `minimized`, so after reload it naturally returns as a window. Detach removes that tab
  and opens the agent window; the tab's close action follows the normal `closeAgentWindow` flow. The
  dock's collapse state persists in browser storage and hides terminal panels without unmounting
  them. 🔵 There is no in-toolbar toggle button anymore — the dock's own resize-handle strip doubles
  as the collapse/expand control via `canvas/SplitterHandle.tsx` (the shared hover-reveal arrow used
  by every panel-edge splitter, see [`web-canvas-shell.md`](web-canvas-shell.md)); the strip stays
  rendered while collapsed so the arrow remains reachable, it just stops accepting a resize drag.
  Detach/close controls in the active terminal header do not shrink away at the dock's minimum width.
- `AgentRail` renders its own full-height panel (`.agent-task-rail`, header "AGENT TASKS" + a count
  chip) beside `.canvas-stage` inside `.canvas-main-row` — a sibling of the canvas, not a rail/toolbar
  item, so cards have room for more than an icon. It is the **only** always-visible list of agents:
  one two-line card per agent for its whole lifetime (bold title, then a status/branch caption), so
  the list's shape never changes — clicking toggles minimize/restore (`minimizeAgentWindow` /
  `restoreAgentWindow`, uniformly, never a checkout — see "Branch scope" above) and `aria-pressed`
  means a floating window is open or the agent is docked. Clicking a docked row switches the selected
  terminal tab. An agent belonging to another branch reads as dimmed here
  (`.agent-rail-item-off-branch`) and captioned `on <base_branch>` instead of its status, purely as
  information; its click behaves exactly like any other row's. 🔴 A row can also carry a small accent
  dot (`.agent-rail-diagram-badge`, test id `diagram-ready-<id>`, from `agentStore.diagramsReady`):
  a "Draw a diagram" task launched from a **read-only PR workspace** is forked into its own worktree,
  so its artifact lands where the canvas is not looking and the agent finishes with nothing on
  screen. `agents/agentDiagramsReady.ts` checks that agent's *own* workspace on the working→idle
  transition and badges the row; the click clears it and activates that workspace, where
  `useDiagramReadinessWatcher` adds the diagram by itself. It is skipped when the agent already shares the
  active workspace. See [`diagram-skills.md`](diagram-skills.md). Minimizing
  therefore adds **nothing** to the screen; there used to be a second widget, `AgentDock`, a
  readable-title strip of the minimized ones in the bottom-left corner, and it was removed as a
  redundant duplicate of the rail card (`AgentWindowLayer.test.tsx` and `e2e/agent-windows.spec.ts`
  both assert the corner stays empty on minimize). ⚠ The card's status dot is a bare
  `<span class="agent-led …">`, **not** `<AgentLed>`: that component sets a native `title`, which
  would raise a second OS tooltip inside a button whose whole point is `.rail-tooltip` — which, since
  the panel sits at the viewport's right edge, opens downward (`.agent-task-rail .rail-tooltip`)
  rather than flying right off-screen. `.agent-rail-item` is a plain unscoped rule now (the panel is
  its only parent), and the pressed rule outranks `:hover` so an open agent keeps its accent. 🔴 The
  tooltip only drops to `top: calc(100% + 6px)` on `:hover`/`:focus-visible`, the same rule that flips
  it visible — parked there permanently (even while `visibility: hidden`) it still occupies layout
  space past the last card, which inflated `.agent-task-rail-body`'s `scrollHeight` and forced a
  scrollbar even with a single agent; at rest it now sits at `top: 0`, inside the button's own box.
  `.agent-task-rail-body` also carries its own thin, dark `::-webkit-scrollbar`/`scrollbar-color`
  styling rather than the browser default.
- 🔴 **`AgentRail`'s "Diagrams" tab is the one place a diagram is shown and managed** — the
  diagram-management unification retired the old "Add a picture" dropdown's (`RecipeMenu.tsx`, now
  `canvas/doc/DrawDiagramButton.tsx`) listing/toggle job onto this tab; that button now only launches
  a drawing agent (see `single-canvas.md`'s `RecipeMenu.tsx`/`DrawDiagramButton.tsx` section). Two
  sections (`.agent-task-rail-tabs`, ad hoc `role="tablist"` local state — same pattern as
  `LlmSettingsPanel`'s section tabs, no shared `Tabs` component exists in this repo):
  - **On canvas** — one row per diagram layer currently placed (`listActiveDiagramLayers(doc)`,
    `canvas/doc/diagramCatalog.ts` — shared with `DrawDiagramButton`'s `BUILTIN_RECIPES`/label lookup
    so both agree on what counts as a diagram and what it's called). Clicking a row toggles
    `collapsedLayersStore.toggle(layer)` (`canvas/doc/collapsedLayersStore.ts`) instead of opening a
    window: collapsed hides that layer's elements/edges from `CanvasDocView` without deleting anything
    from `CanvasDoc`, so re-expanding is instant and keeps whatever position the diagram was laid out
    or dragged to. Each row also carries one button: a hard delete (`deleteDiagramAndRefresh`, behind
    `DeleteDiagramDialog`'s confirm — also deletes the on-disk artifact). Collapse hides, delete
    destroys the artifact — both reachable from one row.

  🔴 The mount guard covers both lists: `AgentRail` returns `null` only when `agents.length === 0 &&
  diagramLayers.length === 0`, so a workspace with an on-canvas diagram and no agents still shows the
  panel (defaulting to the Diagrams tab).
  ⚠ Superseded: the Diagrams tab moved to the canvas left panel (`canvas/leftpanel/`, see
  [`web-canvas-shell.md`](web-canvas-shell.md)); `AgentRail` now lists agents only and always renders in
  `normal` mode.
- 🔴 Minimize/restore lives in `agents/windowActions.ts`, not at the call sites. Restore used to be
  store-only in the panel while minimize persisted through `PATCH /agents/{id}/window`, so reopening a
  window and reloading brought it back minimized. All three call sites (window title bar, rail, panel)
  now go through `minimizeAgentWindow` / `restoreAgentWindow`, and restore folds in `bringToFront` so
  a reopened window lands on top.
- 🔴 `restoreAgentWindow` also switches `agentStore`'s active workspace (see `App.tsx`'s
  `resetWorkspaceStores` call above), which clears every workspace-scoped store — `epicsFocusStore`
  included — on the assumption that a new active workspace means genuinely different underlying data.
  That's wrong for an attached agent: per the `attach_to` note above, it's aliased onto the *same*
  `Workspace` as whatever it attached to, so switching to its id and resetting the canvas was pure
  churn, and visibly broke the "Run agent" button's always-attach launch — it silently dropped
  whatever the Epics view (or any other workspace-scoped view) was focused on. `launchAgent.ts` now
  always goes through the new `openAgentWindow` (`windowActions.ts`) after creation, which
  unminimizes/raises the window without touching the active workspace; every remaining caller
  supplies an explicit `attachTo`, so the workspace-switching `restoreAgentWindow` is never reached
  from launch. Rail clicks (`AgentRail.tsx`, restoring a minimized
  agent directly, no checkout in between) are unaffected — clicking an existing agent in the rail is a
  deliberate "go look at this one" and still follows through `restoreAgentWindow`. `restoreAgentWindow` itself now also
  skips the workspace switch when the restored agent **shares** the current workspace (an attached
  agent reads the frontend's `AgentRecord.shares_workspace_with`): restoring such a minimized
  window renders the same data, so re-activating its id would again trip `resetWorkspaceStores` and
  drop the Epic focus — the same bug the `launchAgent` change fixed, hit from the rail/notification
  restore path instead. The same skip now also covers an agent forked from the current PR
  (`AgentRecord.source_pr === active`): it shares nothing with the PR worktree (its own branch/worktree,
  per `pr-workspaces.md`), yet reopening it is still a child-of-the-PR action, so the canvas must stay
  on the PR being reviewed rather than yanking away to the agent's id. `restoreAgentWindow`'s own
  target is `workspace ?? shares_workspace_with ?? id`: an attached agent's id is only a bridge
  alias (`WorkspaceRegistry.Register(..., sharesWorkspaceWith)`), whose pings carry the owner's id,
  so a canvas opened as `agentN` dropped every diagram ping in `isForAnotherWorkspace` and never
  auto-added what the agent drew. Its `client.activateWorkspace` failure used to be swallowed silently ("best effort"); it now reports
  through `agentStore.setLaunchError`, since a failed activation with no feedback reads to the user as
  a rail click that did nothing.
- There is no more `AgentPanel`/`.agent-corner` wrapper — it was removed as a redundant duplicate of
  the rail card (see `AgentRail` above). Each `AgentWindow` (and `WorkspaceStatusBanner`) is now a
  direct child of `.agent-layer` itself, not of an inner flow box. ⚠ `.agent-layer > *` re-declares
  `pointer-events: auto` on exactly those direct children while the layer itself stays
  `pointer-events: none`, so the canvas underneath keeps receiving clicks everywhere no window covers
  it. (`GitInitDialog` doesn't need this: `ModalDialog` portals it to `<body>`, outside `.agent-layer`
  entirely — see below.)
- 🔴 `GitInitDialog` goes through `agents/ModalDialog.tsx`, which **portals it to `<body>`** — a
  window's `zIndex` is `agentStore.bringToFront`'s ever-growing counter, so a dialog rendered inside
  `.agent-layer` would eventually lose the numbers race and paint *behind* the window it belongs to;
  the fixed `z-index: 200` on `.agent-dialog-backdrop` only has to beat the other top-level overlays
  (`.code-popup-backdrop` is 100). The wrapper also makes it modal in behaviour, not just in looks:
  focus moves in and is restored on unmount, Tab is trapped, Escape cancels (suppressed while the
  request is in flight), and the backdrop absorbs every click aimed at what's underneath.
- ⚠ An agent window's title bar has **three** controls: "⇤" (dock on the canvas), "–"
  (`minimizeAgentWindow`) and "×"
  (`closeAgentWindow`, `agents/windowActions.ts`). "×" closes the session, removes the card, and calls
  `DELETE /agents/{id}` with **no** query flags by default — the worktree directory and the `agent/<id>`
  branch are left exactly as they are, so the work can be picked back up by attaching a new agent to
  that surviving branch (`attachAgent.ts`). The one exception: when the closing agent is the **last
  one on its own worktree** (own directory, not shared via `attach_to`/PR, not already `worktree_lost`),
  "×" instead opens `CloseAgentDialog` (`AgentWindowLayer`), a confirmation whose "delete worktree"
  checkbox is **off by default** — only on an explicit tick does it send `worktree=true` to the endpoint
  and remove that now-orphaned directory. The `agent/<id>` branch is **never** deletable from the UI:
  the dialog has no branch checkbox. A stopped agent is closed, not revived. (Historical: agents no longer get own worktrees, see "Worktree tabs".) 🔴 Deliberately not
  auto-pruned: branches and directories the user chose to keep accumulate until cleaned by hand
  (`git worktree remove` / `git branch -d`) — the non-deleted close still leaves them, that is the
  deliberate trade for "× deletes nothing by default". `_unique_id` (`manager.py`) checks
  `worktree.list_worktrees`/`list_agent_branches` before handing out a slug, so a same-titled agent
  created after a "×" close gets `<slug>-2` instead of colliding with the leftover `agent/<slug>` branch
  or worktree — this is what used to surface as
  `fatal: '<branch>' is already used by worktree at '<path>'` from `worktree.add`.
- Tests: `tests/unit/test_{workspaces,agent_worktree,agent_manager,agent_bootstrap,agent_status,
  agent_publish,screen_tap,git_diff_base,diagram_seed}.py`,
  `tests/unit/test_bridge_{agents,workspace}_route.py`, `tests/unit/test_bridge_agents_autostart.py`,
  `tests/integration/test_{workspace_switch,nested_worktree_excluded}.py`,
  `web/src/agents/*.test.{ts,tsx}`,
  `web/src/engine-client/workspacePings.test.ts`, `web/e2e/agent-windows.spec.ts`.

## Open agent on a workflow step (019 Stage 5, C# bridge)

`POST /agents` also takes `run_id` + `fork_session` (both or neither, `kind` must be `claude`, else
400). `AgentManager.CreateInRun` puts the record in that run's own worktree
(`WorkflowRunner.WorktreeFor(MainRoot, runId)`, 404 when it is gone), on the worktree's current branch,
with `source_run` and `fork_session` persisted on the record (both also in the payload). A
non-resume `POST /agents/{id}/start` then launches `claude --resume <fork_session> --fork-session --session-id <owned UUID>`
(`TerminalAgents.Resolve(..., forkSession: true)`, claude kind only), so the step's own session is
never written to; `{resume:true}` resumes the agent's own (forked) session as usual.
`CaptureSessionId` reads only the agent's per-launch session file, so it never claims a step's
transcript in the shared worktree. Deleting the worktree or branch through
such an agent is refused (the run owns them). Runs are looked up under the main repository only.
Web: `AgentClient.openStepSession`, `launchAgent.openStepAgent`, the Open agent button in
`workflows/StepRail.tsx`. The workflow live view's Agent tab no longer embeds that agent's terminal (`StepTerminal` was removed, nothing starts an agent on its own); only the explicit button opens one. Tests: `CodeChroma.Bridge.Tests/Agents/OpenStepAgentTests.cs`.

## Canvas questions (017)

Claude agent windows launch with the CodeChroma MCP server (`ask_user`) registered through `agent_cli`'s `mcp` parameter, plus the `CODECHROMA_BRIDGE_URL`/`CODECHROMA_QUESTION_TOKEN` env vars; see [`ai-questions.md`](ai-questions.md) "Agent wiring". A bridge restart invalidates old tokens, so agent windows are respawned with fresh ones. `ask_user` is non-blocking: the agent ends its turn, and once the user has answered or skipped every open question of that agent, all its answers are typed into that agent's terminal as one next message (an "Add diagram" request is typed at once) via `AgentSession.inject_when_idle` (86400 attempts, about 12 hours of waiting for idle; `questions/delivery.py`, C# `QuestionDelivery.cs`), and the answered cards and their option diagrams are removed from the canvas, so an open question leaves the agent `idle` with the "?" badge rather than `running`. The agent window reads its card from `GET /agents/{id}/questions` and answers through `/agents/{id}/questions/{qid}/...`; the bridge resolves the workspace (an "Add agent here" agent asks into the workspace it shares), never the web.

## Agent panel modes (layout store)

`layoutStore.agentsMode` (`canvas/layout/layoutStore.ts`) replaces the old open/collapsed `useState` in
`RootCanvas`:

- `normal`: floating `ActivityPanel` (absolute in the canvas row), resizable; collapse is available from both the edge handle and the header's Collapse button. The dragged width is remembered across reloads: `useResizableSize`'s `persistKey` (`ACTIVITY_PANEL_WIDTH_KEY`, `codechroma.activityPanel.width` in localStorage, every access in try/catch) is written when a drag ends and read as the starting width, clamped to the current maximum (`maxWidthPx`) and `minWidth`; leaving full screen or collapse restores it too. Tests: `useResizableSize.test.tsx` (`persistKey`), `ActivityPanel.test.tsx`.
- `collapsed`: `activity/CollapsedStrip`; clicking an avatar returns to `normal` and selects that agent.
- `full`: the same `ActivityPanel` stretched over the canvas (`.is-full`) from the diagrams panel edge
  (or the chrome inset when that panel is closed, via `agentsWideWidth`); the agents dropdown row is not rendered and agents show in a 320px left column
  (`.activity-full-sidebar`: `activity/AgentSwitcherRow.tsx`'s `AgentList` above the selected agent's
  `PromptOutline`, see "Prompt navigation"; a CSS grid on `.is-full .activity-agent-content` so the
  terminals never remount) and the canvas's left panel is left alone. Opening an agent window
  (`openAgentWindow`) never leaves full screen. The older `AgentFullScreen` component is no longer mounted.
  The selected agent's header (`DockedAgentPanel` with `full`) shows a title and meta line, the usage
  strip and a larger red close button (no Stop agent; see "Session usage" below).
- `--agent-dock-left` (set once on the `.canvas-main-row` by `RootCanvas` from `chromeInsets`)
  positions the terminal dock and clears the floating left panel.

Being in a non-`normal` mode (also on mount) closes an open code popup and inspector (`RootCanvas` effect). Tests:
`AgentRail.test.tsx`, `AgentsCollapsedBar.test.tsx`, `AgentFullScreen.test.tsx`, `e2e/layout-panels.spec.ts`.

## Model pick on launch (long press, C# bridge)

A click on "Run new agent" (`web/src/agents/activity/RunAgentButton.tsx`) runs the configured model as before. Holding it for `LONG_PRESS_MS` (1 s), or ArrowDown / right-click on it, drops a menu under the button (a click on the button while it is open only closes it; a keyboard click is never swallowed by a long press): "Default" (the configured model, shown beside it) plus the models of the connection new agent windows run on. Picking one calls `onRunAgent(model)` → `attachAgent`/`launchAgent(..., model)` → `POST /agents {model}`. The list comes from `GET /agents/models` (`Agents/AgentModelChoices.cs`): the `parallel_agents` call site's connection as `CliResolver.ResolveWithProvider` resolves it for the launch itself (LLM settings → Agents group, else the assistant's claude), with `current` = its model and `current_id` = the listed id it names (`AgentModelChoices.CurrentId`: same id, same base id, or a claude alias like `opus` → `claude-opus-*`), which the menu marks; for claude on its own account (no provider env overrides) it reads Claude Code's cached catalog (`<config>/cache/model-catalog/*.json`, `ClaudeModelCatalog.Models`, `source: "cache"`), otherwise the same `ModelCatalog.Fetch` the LLM settings' model pickers use (`source: "catalog"`, `"static"`, or `"unsupported"` when the connection cannot list models). The catalog files are parsed once per set of file stamps, shared with the context-window lookup. The web keeps the last answer per client (`agents/agentModels.ts`), shows it at once, and asks again on a press only when it is over a minute old (the fetch starts once a press lasts `PREFETCH_MS`, 250 ms, so a plain click asks nothing; a failed fetch falls back to the last good list and touches only its own cache entry); outside click / Escape come from `util/useDisclosureMenu.ts`. The pick is persisted as `model` on the agent record (`AgentRecord.CleanModel`: `[A-Za-z0-9._:@/\[\]-]`, ≤128 chars, no leading `-`; anything else is a 400) and passed to every `TerminalAgents.Resolve` (start, auto-start): an `agent` window applies it with `CliResolver.WithModel` (so an `ANTHROPIC_MODEL` provider gets it there), a `claude` window gets `--model` on the real claude binary only (a stand-in assistant CLI gets none). Tests: `Agents/AgentModelChoicesTests.cs`, `RunAgentButton.test.tsx`, `attachAgent.test.ts`. Python gap: see `docs/planning/012-csharp-bridge.md`.

## Session usage (019 Stage 7)

`GET /agents/{id}/usage` (`Routes/AgentRoutes.cs`, C# bridge only) returns `{contextTokens, contextWindow,
inputTokens, outputTokens, cacheReadTokens, cacheHitRatio, model}` for a claude agent's recorded
session (`SessionId`, captured on demand when still empty), or `null` for a non-claude agent, no session
yet, or a transcript with no billed reply. `Agents/AgentUsage.cs` builds it from one streamed pass, `Transcripts.ReadSession`: context comes from
the last main-thread reply (`<synthetic>` entries and sidechains are skipped) and its window from
`ModelSpecs.ContextWindow`; tokens and cache hit sum every assistant reply once per `message.id`
(sidechains and the Task subagents' own transcripts under `<session>/subagents/*.jsonl` included, since they are billed; a finished subagent file is re-read only when its size or write time changes); a reply streamed as several transcript entries counts its last entry, whose `output_tokens` is final.
`inputTokens` counts uncached input plus cache reads and writes, and `cacheHitRatio` is cache reads over
that, so it re-counts the whole prompt on every API call (it is billed input, not the context size). The context window comes from `Agents/ClaudeModelCatalog.cs`, which reads `runtime.max_input_tokens` per model id (dated snapshot suffix stripped) from the catalog Claude Code caches in `<config dir>/cache/model-catalog/*.json` (newest `fetchedAt` wins; re-parsed only when a file changes). That cache is undocumented, so `Agents/ModelSpecs.cs` falls back to 200k for older models (Haiku/Sonnet/Opus 4.5 and earlier, every `claude-3*`) and 1M for every other id, so a new model reads 1M without an edit; a context already past its window reads 1M. `Transcripts.ReadUsage` (workflow steps) skips the subagent files, since it only needs the last main-thread reply. There is no cost: the strip shows tokens only.

The web reads it through the optional `AgentClient.usage` (`HttpAgentClient` only; the mock has none, so
the strip stays hidden there). `activity/UsageStrip.tsx`'s `useAgentUsage` fetches only for the selected
agent while full screen is open, again on each status change and, while the agent is working (`useAgentPoll` checks `status === "working"`; every other status re-reads only on its change) and the page is visible, every `USAGE_POLL_MS` (5 s), and
`UsageStrip` renders "Context 62k / 200k · 31%" with a `role="meter"` bar, "Tokens 184k in · 12k out"
and "Cache hit 78%". Tests:
`dotnet/CodeChroma.Bridge.Tests/Agents/AgentUsageTests.cs`, `web/src/agents/activity/UsageStrip.test.tsx`.

## Prompt navigation

The agent terminal is the `claude` TUI in xterm, not a message list, so navigation pairs the transcript with the
terminal buffer. `GET /agents/{id}/prompts` (`Routes/AgentRoutes.cs`, C# bridge only) returns
`{prompts: [{id, text, createdAt, edits, runs}]}` from `Agents/AgentPrompts.cs`: main-thread `type: "user"` entries
that the user typed (tool results, `isMeta`, `isCompactSummary`, sidechains, `[Request interrupted…]` and command
output tags such as `<local-command-stdout>`/`<bash-stdout>` are skipped; `<command-name>` reads as `/name args`,
`<bash-input>` as `!cmd`, and any other text starting with `<` is kept as typed). The parse is cached per transcript
file and reused while its length and write time are unchanged, since the route is polled. `edits` counts
`Edit`/`Write`/`MultiEdit`/`NotebookEdit` and `runs` counts `Bash` tool calls (deduped by tool-use id) until the next
prompt. Both `/prompts` and `/usage` serve any agent with `AgentRecord.HasClaudeSession`: a `claude` window, or an
`agent` window the bridge launched as the real claude (only those get a `SessionTrackingId`; `RecordSessionLaunch`
drops it, with the claude `SessionId`, when the window is relaunched under another CLI, so a resume never hands that CLI a claude session). Any other agent, or one with no session yet, gets an empty
list (and null usage).

The web side lives in `web/src/agents/prompts/`:

| File | Role |
|---|---|
| `promptNav.ts` | Pure logic: `toPrompts` + `replySummary` ("1 edit, 1 run" / "answer"), `clampIndex`, `activeIndexAt` (last prompt at or above the viewport top + 3 rows), `filterPrompts`, `findPromptLines` (each prompt's echo row: a row starting with `>`/`❯`/`›`/`!` plus its indented rows up to a `⎿` row of hook/tool output, compared whole with the prompt, whitespace removed, first 60 chars; matched newest first so a repeated prompt keeps its own echo after old rows leave the 5000-line scrollback; null when not found) |
| `promptNavStore.ts` | Per-agent state kept across agent switches: prompts, buffer lines, `current`, aria-live text, find requests. `alternate` (set by the viewport from `term.buffer.onBufferChange`) switches `go` to the viewport's `seekPrompt` (the announce says "not found" through `seekMissed` when it gives up; a seek cancelled because the TUI left the alternate buffer announces nothing), stops viewport-follow, hides `PromptMarkers` (no scrollback positions) and keeps every prompt undimmed in the picker and outline. A new prompt becomes `current` when the latest one was selected (an older pick is kept); `onViewport` picks the latest prompt while the terminal is at the bottom, else `activeIndexAt`. `go` scrolls the attached viewport and ignores its own scroll events for `JUMP_LOCK_MS` (250 ms). `ActivityPanel` calls `retain` with the live agent ids so a deleted agent's state is dropped |
| `xtermPromptViewport.ts` | Attached through `useXtermSession`'s `onTerminal`: re-scans the buffer 200 ms after output or resize (skipped while the terminal is hidden; `AgentTerminal` calls `rescanPrompts` when it is shown again), follows the viewport (rAF-throttled, passing whether it is at the bottom), scrolls a prompt one row below the top, and highlights the current echo with an xterm decoration (on the alternate buffer the scan reads the screen, so the highlight follows the echo's screen row after each repaint) |
| `altScreenSeek.ts` | 🔴 Prompt navigation on a **fullscreen** agent (claude on the alternate buffer keeps its own transcript; xterm has no scrollback to scroll). `seekPromptOnAltScreen` emulates claude's own scrolling: it types PageUp/PageDown (`ESC[5~`/`ESC[6~`, about half a screen each in claude 2.1.332; SGR wheel reports move only ~1 row and the first after a direction change is dropped) into the PTY one step at a time, waits for the repaint (40 ms quiet, 500 ms cap) and re-runs `findPromptRow` on the visible screen until the prompt's echo shows below row 0 (fullscreen claude pins the prompt being read on the top row, cut off with `…`, so a match there means "above"). `findPromptRow` is not the newest-first `findPromptLines`: prompts repeat ("да" is common), so among echoes with the prompt's key it keeps the one whose neighbouring echoes match the neighbouring prompts and rejects one they contradict. On a miss the seek pages back by its net distance so the user is left where it began, not at the transcript's end. Direction comes from the prompts visible on screen; two unchanged screens in a row mean an end (then it tries the other way once); at most `MAX_SEEK_STEPS` (200) steps; a newer jump, Latest or a buffer switch cancels it. Latest sends Ctrl+End (`ESC[1;5F`) |
| `usePromptList.ts` | Loads the selected agent's prompts; polls every 3 s while the agent is working (shared with usage through `useAgentPoll`) and the page is visible |
| `usePromptHotkeys.ts` | One window listener: Alt+↑/↓ prev/next and Cmd/Ctrl+Shift+P find, only while focus is inside a `data-prompt-nav-agent` element and not in another text field (the terminal's own input and the prompt search are allowed) |
| `PromptNavBar.tsx`, `PromptPicker.tsx`, `PromptOutline.tsx`, `PromptMarkers.tsx` | The compact 44px bar with a listbox popover, the full-screen 48px bar (Prev/Next/Latest), the full-screen left-column outline under `AgentList`, and the marker rail on the terminal's right edge |

A prompt whose echo is not found (scrolled out of the history, or a long paste the TUI shows as
`[Pasted text #N …]`) stays in the list, dimmed, and cannot be jumped to. In the picker, `aria-selected` follows the
keyboard cursor (which moves to `current` when the terminal scrolls and the search is empty); `data-current` marks the
prompt being read. Marker-rail buttons are not tab stops; the bar and the outline give keyboard access.

xterm keeps the viewport where it is when the user has scrolled up, so new output never pulls them away from an
older prompt. Ctrl/Cmd+Alt+↑/↓ stays the agent switcher. Tests: `dotnet/CodeChroma.Bridge.Tests/Agents/AgentPromptsTests.cs`,
`web/src/agents/prompts/*.test.ts(x)`.

## Auto titles

An agent renames itself from what it works on, the way [herdr-auto-title](https://github.com/kryptamine/herdr-auto-title)
names terminal tabs: no model call of our own, but what Claude Code already writes into the session transcript.
`Agents/AutoTitle.cs` (C# bridge only) picks the first of:

| Source | Transcript entry | Notes |
|---|---|---|
| The session's `/rename` name | `{"type":"custom-title","customTitle":…}` | last one wins |
| Claude Code's generated title | `{"type":"ai-title","aiTitle":…}` | written in the prompt's language a few seconds into the first turn, and re-appended later; last one wins |
| Heuristic from the user's first prompt | first main-thread `user` entry (`AgentPrompts.PromptText`) | first line, links cut to their last path segment (`…/browse/GDATA-6898` → `GDATA-6898`), at most 6 words / 48 chars, first letter capitalised. Skips meta entries and text the bridge typed (`[Context]…`, `[CodeChroma …]`). A `task` agent's first prompt is the composed skill text, so it uses `diagram_request` / `workflow_request` instead, or nothing |

- Trigger: the `UserPromptSubmit` and `Stop` hook reports (`AutoTitle.Triggers`). `AgentRoutes.ScheduleAutoTitle` runs the
  refresh with `Task.Run` after the hook reply is built, so the hook and start never wait on it; one refresh per agent
  at a time (`TitleRefreshes`), and a report that lands during one runs one more after it, so a turn's `Stop` is never
  lost. Only agents with `HasClaudeSession` and status hooks get one (a claude launched without
  hooks keeps its launch title).
- Reading: `AutoTitle.Read` follows each transcript by byte offset and parses only appended lines that mention a
  `-title"` entry or, until the opening is found, a `"user"` entry; a shorter file is read again from the start. A line
  over `MaxLineBytes` (1 MB) is skipped, never buffered whole; at most `MaxFollowed` (256) transcripts are cached.
- ⚠ The hook's `transcript_path` is used only when `AutoTitle.IsTranscript` accepts it: a plain `.jsonl` file (no
  symlink) under the claude projects root (`Transcripts.ProjectsDir()`). Anything else falls back to
  `Transcripts.Locate` by session id, so a hook report can never make the bridge read another file.
- Titles are one line, at most 60 chars (`AutoTitle.Shorten`, cut at a word with `…`).
- 🔴 Manual-rename guard: `AgentRecord.TitleSource` (`title_source`, persisted in agents.json, on every payload) is
  `default` (launch title or id), `auto` or `user`. `PATCH /agents/{id}` `{title}` (both bridges) renames by hand and
  sets `user`; `AgentManager.ApplyAutoTitle` re-checks it under the registry lock, so a hand rename that lands while a
  refresh runs still wins. An empty title hands the agent back (`default`, title = id). Titles longer than 120 chars are a 400.
- Push: `{"type":"agent-title","id","title","title_source"}` on the events socket, from both the auto refresh and the
  PATCH. The web lands it with `agentStore.setTitle` (`AgentWindowLayer`), so the panel row, window and toasts update
  in place; `HttpAgentClient.rename` calls the PATCH. There is no rename control in the UI yet.
- Tests: `dotnet/CodeChroma.Bridge.Tests/Agents/AutoTitleTests.cs`, contract case
  `renaming_an_agent_by_hand_locks_its_title`, `web/src/agents/agentStore.test.ts`.

## Drawing-agent fields (025)

`POST /agents` also takes `diagram_type` and `diagram_request` (trimmed, one line, at most 2000 chars); they are validated (400 with a reason) and persisted on the agent record next to `context_kind`, only for `context_kind: "task"`. Both bridges carry them (`routes/agents.py` + `agents/manager.py`; `AgentRoutes.cs` + `DiagramHint.cs` + `AgentRecord.cs`) and report them on `GET /agents`. The Draw dialog sends only the type and the request (scope is written in the request, there is no separate scope field). Only the C# bridge composes the first message from them (see `diagram-skills.md`). The C# bridge also takes `workflow_request` (task agents only, same limit) for "New workflow → With an agent"; see `workflows.md`.
