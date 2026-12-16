# Desktop app (`dotnet/CodeChroma.Shell*`)

**Implementation rule: change and test `dotnet/CodeChroma.Bridge` first for desktop bridge work.**
`src/codechroma/bridge/` is the Python development/reference path; changing it alone does not affect
the shipped app. Production regression tests belong in `dotnet/CodeChroma.Bridge.Tests`.

The desktop app is the C# / Avalonia shell with Velopack packaging and updater. It hosts the
unchanged React canvas in one WebView per tab and talks to the **C# bridge** (`dotnet/CodeChroma.Bridge`)
bundled next to it. There is no Electron, PyInstaller or Node at runtime. Node is only used to build
`web/`, which the WebView loads. Electron was removed in plan [017](../planning/017-finish-electron-removal.md);
the last Electron commit is the local tag `electron-last-build` (git history only, nothing ships from it; there were no Electron users, so no migration code exists).
The Python engine/bridge (`src/codechroma/`) remains the reference implementation and the dev path
(`python -m codechroma.bridge.launch`); it is not part of the desktop package.

```bash
dotnet run --project dotnet/CodeChroma.Shell.App -- --repo /path/to/repo   # run the shell; omit --repo for the launcher
dotnet test dotnet/CodeChroma.Shell.sln                                    # shell logic + updater tests (no display needed)
# CI: the `dotnet-shell` job in ci.yml runs that suite on Linux/Windows/macOS for PRs touching dotnet/, skills/, src/codechroma/ or tests/fixtures/, and on every main push; a test hung for 3 min fails with its name (--blame-hang-timeout)
dotnet publish dotnet/CodeChroma.Shell.App -r <rid> --self-contained -p:BundleCSharpBridge=true -o publish   # app + bundled bridge + web/dist
pwsh distribution/velopack/pack.ps1 -Version X.Y.Z -PublishDir publish -OutDir out   # Windows: Setup + update zip + .sha256
sh distribution/velopack/pack.sh osx-arm64 X.Y.Z publish out                       # macOS / Linux packages
python3 scripts/gen_distribution_manifest.py --help                        # the one latest.json generator (CI and local)
```

Running from source needs `web/dist` built with `VITE_ENGINE_BRIDGE_URL=same-origin VITE_TERMINAL_BRIDGE_URL=same-origin`
and a bridge executable: `BundleCSharpBridge=true` produces it, or point `CODECHROMA_BRIDGE=<exe>` at one.
`CODECHROMA_VERSION` overrides the displayed version.

## Shell layout

Logic is UI-free in `CodeChroma.Shell`; `CodeChroma.Shell.App` only renders.

- `ShellController` drives `BridgeRegistry` -> `TabModel` -> `IShellUi.Navigate`. One `WebView.Avalonia`
  per tab loads `http://127.0.0.1:<port>/` (repo tab, no `workspace` param) or `/?workspace=pr-<n>` (PR tab) from that tab's bridge.
- `Bridge/BridgeManager` launches `codechroma-bridge --repo-path <repo> --port <n> --parent-pid <shell pid>` (`BridgeCli`;
  the bridge's `ParentWatchdog` stops the host, and so its agent PTYs, within ~2 s of the shell dying, so a crashed or
  `kill -9`'d shell leaves no orphan bridge on macOS/Linux) and probes
  `/health`. **One bridge process per repo, permanently**: switching the opened repo respawns it. A PR
  workspace opened from the canvas is a *workspace tab* sharing its repo tab's bridge and never
  owns it; closing it leaves the repo tab running. Bridges join a KILL_ON_JOB_CLOSE Job Object on Windows,
  `BridgeRegistry.StopAllAsync` also stops still-starting bridges and `StartAsync` kills the process on
  cancellation or failure.
- Tab model: the top strip lists **projects** only (plus read-only PR workspace tabs). A project's worktree
  strip lives in the web chrome (`WorktreeStrip.tsx`); the shell never opens a `br_*` branch workspace as its own tab.
  `Tabs/TabTitles`: repo tab is the project folder name only (no `[Main]`), PR workspace `"<repo> [PR #n]"`.
  The repo tab loads the bridge root without `workspace`; the page resolves its workspace by calling
  `POST /branches/ensure`.
  The launcher lists, under each recent project, its worktree tabs (`<repo>/.codechroma/branches.json`, `br_*` ids)
  and open PRs (`prs.json`) via `WorkspaceSummaries`; no per-agent shortcuts. Clicking one calls
  `OpenRepoAsync(repo, tab, workspaceId)`, which loads `/?workspace=<id>`; if the project is already open its tab is focused
  and navigated (reloaded) to that URL, since there is no page-side switch message. A plain project open sends no param.
- Session restore (`Tabs/TabSession`): every tab change (`ShellController.Changed()`, not agent-pill
  `Redraw()`) writes the open project and PR workspace tabs (in order, plus the active index) to
  `<userData>/session.json` via temp-file-then-rename, only when the JSON differs; launcher tabs are not saved. On window `Opened`,
  `RestoreSessionAsync` reopens the saved projects (first one reuses the empty launcher tab, bridges start in parallel),
  then each project's PR tabs once its bridge is up, and re-activates the saved tab (a saved active PR tab takes focus only
  if the user has not switched tabs meanwhile). Missing repo folders are skipped. A project whose bridge fails to start keeps
  its saved entries (and its PR tabs) on its error tab until that tab is closed or reused, so one failed launch never forgets it.
  Saves are paused while restoring and after `ShutdownAsync`, so a partial restore or app quit never overwrites the file.
  The temp file is per process (`session.json.<pid>.tmp`), so two running instances never write the same temp file.
  A `--repo` argument opens alongside the restored tabs. PR tabs are appended after all projects, so a mixed order is not kept.
  Tests: `CodeChroma.Shell.Tests/TabSessionTests.cs`.
- `Projects/ProjectStores` (recents, with missing folders kept but flagged) and new-project creation
  (`git init`, no commit) feed the launcher panel (`LauncherPanel`). `Projects/TutorialProject` (+
  `tutorial-project.json`: the bundled todo-app tutorial restored into `<userData>/codechroma-tutorial`) still
  exists, but the launcher no longer has a Tutorial button, so nothing in the app opens it.
- The launcher also offers **Clone repository…**: enter an HTTPS/SSH Git URL, choose a parent destination
  and a local project name (suggested from the URL), then **Clone and open**. `Projects/RepositoryClone`
  separates validation and destination setup (`CloneAsync`), Git process supervision (`RunGitCloneAsync`),
  and best-effort staging cleanup (`RemoveStagingDirectory`). It runs system Git asynchronously with
  argument-list escaping, streams progress, and supports cancellation
  (including when the launcher leaves the visual tree). It clones the default branch with full history into
  a unique staging folder beside the destination, then moves the completed checkout into place. Existing
  destinations are refused; failed/cancelled staging folders are removed best-effort. Success uses the normal
  `OpenRepoAsync` flow, including analysis and recents, bound to the launcher that requested it even if the
  user switches tabs during cloning. A launcher removed before opening cannot open another tab. Git must be
  on PATH; private remotes use existing Git credential helpers or SSH keys. Terminal credential prompts are
  disabled; the default SSH client uses batch mode. Configured `core.sshCommand`, `GIT_SSH`, and
  `GIT_SSH_COMMAND` clients are preserved and must handle authentication without interactive prompts. Passwords
  in URLs and URL query strings are rejected. Local repository paths are also accepted. No bridge route is involved.
- Opening an already-open project just focuses its existing tab (no branch prompt; `BranchBridgeClient` was removed).
- `window.codechromaDesktop` is injected after each navigation and talks to the shell over the WebView message
  channel (`DesktopScript`/`DesktopMessage`). The shell accepts messages only while the tab URL origin equals its
  bridge origin; other navigations are cancelled and opened in the system browser.
- Calls that need an answer (`codechromaUpdates.*`, `saveFile`) go through one page-side `rpc` and are answered by
  `ShellReply.RunAsync` via `window.__ccReply(callId, ok, json)`. `saveFile(name, mime, base64)` (the Diagrams panel's Export
  menu) posts `save-file` (`id`=file name, `method`=mime, `arg`=base64); `MainWindow.SaveFileAsync` runs
  `CodeChroma.Shell/FileSaver` over Avalonia's `SaveFilePickerAsync` and replies `{saved}` (`false` = cancelled).
- Chrome: no native menu bar on Windows/Linux; the tab strip (`#0a0c0f` bar, active tab `#14171c` with a `#2c313b`
  outline, per the "Project tabs" mockup) ends in a "⋯" flyout (Open Repo, New Tab, Close Tab, Next Waiting Agent,
  Check for Updates, About; Ctrl+O/T/W and Ctrl+Shift+J work). macOS gets a native menu (Cmd+Shift+J).
  `App.axaml` carries the shared styles and the tab/agent-status colour tokens (`Application.Resources`); code reads them
  through `AgentChrome.Brush`, never hard-coded. The icon art is `Assets/icon.png`; `Assets/icon.ico` is generated from it by
  `scripts/make_ico.ps1` and `Assets/icon.icns` (one 256px `ic08` PNG entry) by `scripts/make_icns.py` (pure Python, no
  Pillow); regenerate both after changing `icon.png`. `pack.ps1` passes the `.ico` to `vpk --icon`; `pack.sh` passes the
  `.icns` for `osx-*` and the `.png` for `linux-x64`. On Linux `install.sh` extracts the icon from the installed AppImage
  (`--appimage-extract '*.png'`) into `~/.local/share/icons/hicolor/256x256/apps/codechroma.png`, adds `Icon=codechroma` to
  the `.desktop` entry, and `--uninstall` removes it; if extraction fails the entry is written without `Icon=` and a
  warning is printed.
- 🔴 Windows needs `app.manifest` with a `supportedOS` entry or the native WebView host throws at startup.
  Linux needs WebKitGTK (and `libfuse2` for the AppImage).
- 🔴 Linux: `WebView.Avalonia.Linux` loads only `libgtk-3.so.0` + `libwebkit2gtk-4.0.so.37` (no 4.1, so Ubuntu 24.04+
  is unsupported). Without them the first `new WebView()` blocks the UI thread forever (its GTK thread throws and the
  `.Result` it waits on never completes), so no window appears. `App` probes them first (`WebViewRuntime.Missing`)
  and shows a plain window naming the package to install instead of `MainWindow`. Linux has never run on real hardware.
- 🔴 `Program.Main` calls `VelopackApp.Build().Run()` first so Velopack's install/uninstall hooks work. Real
  install/uninstall hooks are still unverified on a real install.
- The environment for agent PTYs and skills comes from the bridge's `RuntimeEnvironment` (login-shell PATH, see
  [`runtime-environment.md`](runtime-environment.md)); every agent terminal and headless skill run gets `CODECHROMA_WORKSPACE_ID` (the agent/job id) and
  `CODECHROMA_BRIDGE_URL` (the real dynamic port, `BareSkill.BridgeUrl`) from `BridgeAddress.ExportIdentity`, so a
  terminal-panel agent, which has no browser, can reach the right bridge. 🔴 Both names are upper-case: env
  names are case-sensitive on macOS/Linux, and the skills and check scripts read exactly these two.
- The bridge serves the SPA (`web/` folder next to it), so there is no `file://` origin and no CORS; both client
  contexts map the build-time `same-origin` sentinel to `window.location.origin`
  (`web/src/engine-client/sameOrigin.test.ts`).
- User data lives in `AppPaths.UserDataDir` (`%APPDATA%/CodeChroma`, `~/Library/Application Support/CodeChroma`,
  `$XDG_CONFIG_HOME/CodeChroma`).

## Agent status on project tabs

Each canvas page reports its agents to the shell; the tab strip shows the most urgent status per project.

- Page -> shell: `window.codechromaDesktop.reportAgents(summary)` posts `{"type":"agent-summary", agents:[{id, title,
  status, worktree, worktree_title, activity, pending_permission, status_since}]}` (debounced on the page; the shell
  derives every roll-up itself and ignores legacy `top`/`count` fields). `DesktopMessage.Parse` turns it into
  `Agents/AgentSummary` (the agent list, capped at `MaxAgents` = 50 rows, so past 50 live agents the strip shows only the first 50; display strings are clipped to `MaxText` = 200
  chars and a longer `id`/`request_id` drops the row or the permission); `MainWindow.OnCanvasMessage` hands it to
  `ShellController.ReportAgents(tabId, ...)`, which stores it per tab in `Agents/AgentBoard` (keyed by the tab whose
  WebView sent it). A summary is dropped, and the strip redrawn, when its page goes away: tab close, a bridge crash
  (`RecoverAsync` forgets the tab and its PR tabs before respawning, so a failed respawn's `ShowTabError` leaves no stale
  pill), a shell navigation of an open project to a worktree, and any new-document navigation of the WebView
  (`NavigationStarting` -> `ShellController.PageReset`; fragment-only jumps keep it). The new page re-reports on load.
  A navigation off the bridge origin is cancelled and, when `ExternalLinks.CanOpen` allows its scheme (`http`, `https`,
  `slack` for the unread-messages deep links), handed to the OS.
  🔴 On macOS WebView.Avalonia raises `WebViewNewWindowRequested` for **every** navigation action (the canvas's own
  load included, with a default `OpenExternally` when the target frame is null), so that handler keeps the tab's own
  bridge origin and `about:` in the WebView (`OpenInWebView`) and only hands other URLs to the OS
  (`ExternalLinks.OpensExternally`). Without it every project opened also popped a system-browser tab on the bridge URL.
  `AgentBoard.Report` returns an `AgentChange`: `None` (same summary) does nothing, `Tabs` (a badge or the blocked set
  changed) redraws the strip via `TabsChanged` (`TabInfo.Agents`, `TabsSnapshot.Waiting`), and `Activity` (tool, target,
  turn start) only calls `IShellUi.AgentsChanged`, which swaps the chip's summary and refreshes the open popover.
- Shell -> page: `IShellUi.SendAgentCommand` runs `window.__ccAgentCommand(<json>)` (bridge-origin tabs only), which calls
  the listeners registered with `codechromaDesktop.onAgentCommand(fn)`. Commands (`AgentCommand`): `select-agent {id}`,
  `permission {id, request_id, decision:"allow"}` and `display {key}`. `display` names the monitor the window is on
  (`DisplayIdentity.Key`: device-pixel bounds and scaling, e.g. `3840x2160+-1920+0@2`): `MainWindow.ReportDisplay`
  computes it from `Screens.ScreenFromWindow(this)` on `Opened`, `PositionChanged` and `ScalingChanged`, and
  `ShellController.ReportDisplay` sends it to every tab only when it changed; a page that loads later gets the current
  one from `PageLoaded` (after `NavigationCompleted` injects `DesktopScript`). `DesktopScript` keeps the last key for
  `codechromaDesktop.displayKey()` and, once `codechromaDesktop` exists, fires `codechroma-desktop-ready`
  (`DESKTOP_READY_EVENT`) on `window`: the injection lands after the page's own scripts ran, so a terminal mounted
  earlier hooks the shell's display up on that event. The web keeps the terminal text size per display under it (see
  [`web-panels.md`](web-panels.md)). The native menu claims no `=`/`-`/`0` gesture, so Cmd/Ctrl+= / − / 0 reach the
  page. Tests: `DisplayIdentityTests`.
- Tab chip (`TabChip`, kept across redraws so animations don't restart): `AgentRollup.Badge` picks the dot by the one
  status order `AgentRollup.Rank` (blocked > error > done > working > idle; the dot skips idle) (blocked: pulsing `#f2b33d` circle; error: `#ff7a7a` square r=2; done: `#4cc38a` circle;
  working: `#7ea3ff` spinner on `#26365a`; idle: nothing) and a badge counting blocked + error + done (solid yellow for
  blocked, tinted for error/done). The active tab drops `done` from the count, so a done-only active tab shows the dot
  without a number. There is no Avalonia reduced-motion setting, so the spinner (0.9 s) and pulse (1.6 s) always run.
  Accessibility names: the chip is named by its title, the dot/badge "<title>: <label>" (`AgentRollup.Label`, the web's
  `STATUS_LABELS` wording: Needs you / Error / Done / Working / Idle), the close button "Close tab <title>", the pill
  "N agents waiting", and the popover buttons "Allow <summary> for <agent>" / "Open agent <agent>".
- Pill "N waiting ⌘⇧J" (right of the strip) shows when any tab has blocked agents; N counts each (project, agent) once,
  so a PR tab sharing its owner's bridge doesn't double-count. Click, Cmd+Shift+J on macOS / Ctrl+Shift+J elsewhere (the
  other modifier is ignored; window key handler, native menu item, and a page-side keydown listener that posts
  `next-waiting-agent` because a focused WebView swallows keys; the page listener leaves the key to xterm when focus is
  inside a terminal, `.xterm`) call
  `ShellController.FocusNextBlocked`: `AgentBoard.Next` walks blocked agents oldest `status_since` first, round-robin
  from the last one visited, then the shell focuses that tab and sends `select-agent`. Repeats within 150 ms count once.
- Hover popover (`AgentPopover`, an Avalonia `Popup` so it floats above the native WebView): header
  "<project> · N agents · M worktrees", blocked agents first with "Asking permission: <summary>", "Allow" (only when
  `pending_permission` is set; sends `permission` to that tab's page without switching) and "Open agent" (focus tab +
  `select-agent`), then error/done rows, working rows "Tool · target" with an m:ss timer from `activity.turn_started_at`
  (ticks every second while open), idle rows, sorted by `AgentRollup.Rank`; stopped/unknown statuses are neither listed
  nor counted in the header. Rows are rebuilt only when the agent set, order, blocked state or pending permission
  changes; otherwise text, icon and timers update in place so spinners keep turning. "Allow" disables itself on click;
  the shell gets no result back from the page, so the only failure feedback is that it re-enables after 3 s while the
  row is still there (a later summary without that request removes the row). The 350 ms hover-open is cancelled when
  the chip leaves the strip, and `Open` bails for a chip no longer in the visual tree. Keyboard: chips are focusable
  (Enter/Space selects); Tab focus opens the popover like hover, Down opens it at once and focuses its first button,
  Escape closes it and returns focus to the chip. There is no custom focus ring on the chip.
- ⚠ Background tabs: hidden tab WebViews are only `IsVisible=false`, not suspended, so their pages keep running and keep
  reporting. The page sees `document.visibilityState === "hidden"`, so Chromium (WebView2) and WebKit throttle timers to
  about once a second; the debounced report may arrive up to ~1 s late, but WebSocket events still flow. Not verified on
  hardware for WebView2/WKWebView/WebKitGTK.
- Tests: `AgentBoardTests.cs` (roll-up, plurals, timers, commands, round-robin, controller wiring),
  `DesktopMessageTests.cs` (`AgentSummaryMessageTests`).

## Distribution and updates

Everything is published to GitHub Releases by `.github/workflows/release-please.yml`; releases are not built
locally. `release-please` (using the `code_pat_release` secret so merging its Release PR triggers the build)
bumps the version, writes CHANGELOG and tags `vX.Y.Z`; the author version is the shell csproj `<Version>`
(release-please `xml` extra-file, guarded by `tests/unit/test_dotnet_version_sync.py`), synced with
`web/package.json` and `pyproject.toml` via `release-please-config.json`. A `gate` job waits for a green `ci.yml`
on the same commit, new releases stay drafts until every platform build and the manifest upload succeed (so
`/releases/latest/` keeps the previous release on failure), an `alert` job opens an issue when one is left as a
draft, and dispatching the workflow on `main` with `release_tag` rebuilds a release's assets.

**Packaging** (`distribution/velopack/pack.ps1|pack.sh`, `vpk` 1.2.161 pinned) produces, each with a `.sha256`:
`CodeChroma-<v>-win-x64-Installer.exe` (Velopack Setup, fresh installs), `CodeChroma-<v>-win-x64.zip` (update
payload whose `current/` folder is swapped in), `CodeChroma-<v>-osx-{arm64,x64}.zip` (the `.app`) and
`CodeChroma-<v>-linux-x86_64.AppImage`. The bridge ships in `<app>/bridge/codechroma-bridge/`.

**Manifest.** `distribution/latest.json` is attached to every Release by the `manifest` job (which also attests it
and uploads version-pinned copies of the installers). Shape: `{"version", "channel", "date",
"min_supported_version", "assets": {target: url}, "sha256": {target: hex}, "size": {target: bytes}}`; fields are
additive, so never rename or remove `version`/`assets`/`sha256`. Targets: `dotnet-windows-x64` (Setup), `dotnet-windows-x64-update` (zip), `dotnet-macos-arm64`, `dotnet-macos-x64`, `dotnet-linux-x64`; the `dotnet-` prefix is historical. `scripts/gen_distribution_manifest.py` is the
only generator (`tests/unit/test_distribution_manifest.py` proves CI and local output are identical) and
`tests/unit/test_distribution_consistency.py` fails if artifact names drift between the packer, workflow globs,
the updater and the generator.

**Installers** (`distribution/install.sh`, `install.ps1`, `install.cmd`): read the manifest, enforce a size cap and
the SHA-256, and also run `gh attestation verify` when the GitHub CLI is installed and logged in (otherwise warn
that only the checksum was checked). Per-user by default, no administrator rights: macOS unzips the `.app` into
`~/Applications`, Linux installs the AppImage with a `.desktop` entry and `~/.local/bin/codechroma`, Windows runs the
Velopack Setup. Options: `--force`, `--uninstall`, `--purge` (`-Force`/`-Uninstall`/`-Purge` on Windows). `--dotnet`/`-Dotnet` are accepted and ignored (old command lines keep working); `--system` is rejected because there is no system-wide package (so no `.deb`). Test hooks that
weaken security and must never be set in production: `CODECROMA_MANIFEST_URL`, `CODECROMA_MAX_BYTES`,
`CODECROMA_GH_BIN` (`sh`), `CODECROMA_INSTALLER_URL` (`install.cmd`). Pester/shell tests:
`tests/pester/install.Tests.ps1`, `tests/unit/test_distribution_installer.py`.

**In-app updater** (`dotnet/CodeChroma.Shell/Updater/`): `UpdateChecker` (trusted-URL check, ETag cache),
`UpdateDownloader`, `UpdateOperations`, `PlatformInstaller` (stages next to the install, writes a helper from
`UpdateScripts`, starts it detached, then the host quits), `UpdateSettingsStore`/`UpdateScheduler`,
`InstallOutcomeStore`, `UpdatesBridge`. `CodeChroma.Shell.App/UpdateHost.cs` wires it: scheduled checks at startup,
every 6 h and on window focus (per-user installs only), Help -> Check for Updates, and the "updated / rolled back"
report (`Dialogs.ShowInstallResultAsync`: coloured status chip, headline, explanation, monospace detail block, next-step hint, Continue). Accepting an update shows `Dialogs.ShowProgress` (indeterminate, non-dismissable) while it downloads. The "update available" prompt is `Dialogs.ShowUpdateAsync` (release notes rendered by `MarkdownText`, scrollable and capped to the window height; Install / Skip this version / Later — Later reappears next launch, Skip persists `skippedVersion`). 🔴 Only the startup (and manual) check may open that prompt: the 6-hourly and on-focus checks refresh the update state silently (`UpdateScheduler.ShouldNotify`), so a dialog never interrupts a running session. The canvas's `window.codechromaUpdates` (`web/src/assistant/UpdatesPanel.tsx`) round-trips over the WebView
channel; `UpdatesBridge.ToJson` adds `verificationNotice`, `provenance` and `lastInstall`.
`UpdateConstants` is the single source for the repo slug, intervals and wording; download URLs must be
credential-free `https://github.com/<repo>/releases/(latest/)?download/...` with no `.`/`..`/`%2e` segments.

- 🔴 **Checksum-only verification.** The updater verifies the SHA-256 (GitHub asset digest, `.sha256` sidecar or
  manifest) only: no Sigstore check and no Apple/Windows certificate. `UpdateState.VerificationNotice`
  (`UpdateConstants.ChecksumOnlyNotice`) is set when an update is offered and when it is ready, and
  `UpdateState.Provenance` carries `ChecksumOnly`. A compromised release pipeline is not detected in-app.
  The shell dialogs show the notice; `UpdatesPanel.tsx` does not render it yet.
- **Swap and rollback** (`UpdateScripts`): after the app exits the helper moves `target` to `target.previous`, moves
  the staged copy in, launches it and watches it for 8 s; if it dies (Windows/Linux: non-zero exit; macOS: no process
  via `pgrep`) the previous copy is restored and relaunched. The result lands in `<userData>/update-result.json`
  (`updated`/`rolled-back`/`failed`) and surfaces as `UpdateState.LastInstall`. Windows swaps `...\CodeChroma\current`
  with a hidden PowerShell, macOS replaces `~/Applications/CodeChroma.app` via `ditto`, Linux keeps `.previous`.
  🔴 The helper writes `updated` *before* launching the new version (the 8 s health check only overwrites it with `rolled-back`), because the new app reads the result file once at startup; writing it after the health check made the "updated" report show a launch late. `UpdateHost.QuitForUpdate` closes the window and force-exits (`Environment.Exit`) after 10 s, so a hung bridge shutdown cannot leave the helper waiting out its 120 s for the PID.
  🔴 On Windows a directory that is any process's cwd cannot be renamed, so the helper starts with the temp dir as its cwd (`ProcessHelperLauncher`, plus `Set-Location` in the script) and, before the swap, waits up to 10 s for processes running from `$Target` (bridge/agent children) and then force-stops them; otherwise the update fails with "could not move the current version aside".
  No delta updates (full package each time). `apply-update.sh` unsets `APPIMAGE APPDIR ARGV0 OWD` and removes itself.
- ⚠ Releases are unsigned: SmartScreen and Gatekeeper show an "unverified publisher" warning; a `.deb` or
  system-wide install is not updated in place.

## Embedding model download

The fast process-diagram path needs a 162 MB ONNX model; it is not in the installer. On first use the bridge downloads it from the `models-v1` GitHub release into `~/.codechroma/models` and checks its SHA-256 ([`context-tool.md`](context-tool.md)). Offline, the generate route reports "embedding model unavailable".

## Bridge gaps vs the Python bridge

The C# bridge replaces the Python one in the shipped app. Known, owner-confirmed differences (plan 017 table A):
summaries are offline-only (no Claude call), the graph is in-memory (no `graph.db`), PR happy path needs `gh`,
nested-process foreground probing (`Terminal/ForegroundProcess.cs`: `ps -o tpgid=` then `ps -o comm=`, cached 5 s off-thread, and skipped entirely for sessions whose status comes from Claude Code hooks) works on macOS/Linux only and is a no-op on Windows (ConPTY has no `tcgetpgrp`; the detector then applies no process filter, so a nested vim there can still read as an agent state), and execution tracing capture stays Python (`sys.monitoring`; C#
only plays traces back). Everything else (graph, canvas, recipes, diffs, agents, PRs, epics, PTY, skill/LLM runners,
branches, traces, settings, patterns, impact/review, plain wiki, the first-open c1/patterns bootstrap, `dependency-digest.json` and every watcher event) is ported. Agent questions (`/mcp/` `ask_user`, the `question` canvas element and `/repos/{id}/questions/*` routes) are ported ([`ai-questions.md`](ai-questions.md)) including the `AskUserQuestion` PreToolUse hook: the bridge binary is the hook (`codechroma-bridge ask-user-question`, registered through `--settings` next to the session-tracking hook), so no Python is needed. Workflow runs (steerable stop/pause/breakpoints, [`workflows.md`](workflows.md)) exist only in the C# bridge; the Python bridge has no mirror yet; the wiki-general generate/update port is done (all nine routes plus the pipeline); what remains is a verification run against real Claude (plan 017 row 4); see
[`engine.md`](engine.md) and [`graph-bridge-core.md`](graph-bridge-core.md).

## Tests

`TcpPortFinder.FindFreePort(repoPath)` returns a stable port per repository (FNV-1a of the canonical repo path, mapped into 20000–31999) so the bridge URL survives app restarts and agent tasks stay valid; if that port is taken it probes the next 63 in the range, then falls back to an OS-assigned port. Once a bridge is ready, `BridgeEndpointFile` (re)writes `<repo>/.codechroma/bridge.json` (`origin`, `port`, `updated_at`) so agents that outlive a restart re-read the live URL; it is not deleted on exit, so a refused connection means re-read and retry.
`RealProcessBridgeTests.A_taken_port_falls_back_to_another_bindable_one` holds the preferred port open
while requesting and binding the fallback, then closes both even if an assertion fails; a respawned bridge
keeps its port (`RealBridgeEndToEndTests`).
The probe does not reserve a port for the child bridge between discovery and startup.

`dotnet/CodeChroma.Shell.Tests/` (updater, tabs, stores, bridge manager, `UpdatesBridge`), `dotnet/CodeChroma.Bridge.Tests/`,
`tests/unit/test_distribution_*.py`, `tests/pester/install.Tests.ps1`. Smoke on a display: `dotnet/CodeChroma.Shell.App/smoke/smoke.mjs`.
macOS and Linux behaviour (WKWebView/WebKitGTK rendering, Unix PTY, install/update/rollback/uninstall) was reviewed
from code and is not verified on real hardware.

`RepositoryCloneTests` exercises real local Git clones (history and origin preserved, paths with spaces),
existing-destination protection, failed-clone cleanup, cancellation, configured SSH clients and remote/name
validation without network access.

🔴 macOS crash: WebView.Avalonia 11.0.0.1 runs `ExecuteScriptAsync(script)` on macOS as `__dispatchMessageCallback("<script>")` (a Blazor-only hook)
and does `result.ToString()` on the null result, an unhandleable NRE inside a native callback that aborts the app. Two guards: `UpdateHost`
only receives tabs that are on the bridge origin (`MainWindow` filters with `IsBridgeOrigin`; empty tabs get no scripts), and `web/index.html`
defines `window.__dispatchMessageCallback` (evals the source, always returns a string) so scripts sent to a loaded page never return null.

🔴 macOS crash (same class): when a `WebView` leaves the visual tree, WebView.Avalonia disposes `MacCatalystWebViewCore` (sets its `WKWebView` to null)
but never removes the `webview` script message handler. A `postMessage` still queued from that page then hits `MessageReceived`, which reads
`_webView.Url`, null-derefs inside the WebKit `didPostMessage` callback and aborts the process (SIGABRT via `HandleHardwareException`).
`MacWebViewChannel.Detach` removes the handler first: `MainWindow.CloseView` calls it before removing a tab, and `OnClosing` for every tab at quit.

## macOS privacy (TCC) prompts

Issue #189: macOS asked to allow Apple Music / media library / photo access. The app declares no usage-description keys and needs none. The only code that walks an arbitrary folder is `AgentBootstrap.Walk` (first-commit plan for a non-repo folder); opening a home-level folder made it recurse into `~/Music`, `~/Pictures`, `~/Movies` and `~/Library`, and macOS attributes that access to CodeChroma. `AgentBootstrap.IsMacProtectedFolder` now skips those direct children of the home folder on macOS (`MacProtectedFolderTests`). 🔴 Unverified on a real macOS build: `vpk` generates `Info.plist`, so no custom keys or entitlements are shipped; if a prompt persists, find the other trigger (a spawned CLI or login shell run from `~`) rather than adding usage strings.

## CLI lookup and clipboard notes

- `CodeChroma.Bridge/Stores/CliLocator.cs` searches the process PATH, then well-known install dirs (`~/.local/bin`, `/opt/homebrew/bin`, `/usr/local/bin`, npm global, GitHub CLI dirs), because a GUI-launched app inherits a minimal PATH (agents `claude` / `gh` not found).
- `DesktopScript.cs` handles Ctrl/Cmd+C/X/V/A in a capture-phase, trusted-only keydown listener via the origin-checked shell message channel and Avalonia clipboard, avoiding WKWebView Clipboard API paste prompts. Clipboard reads are private to that listener (not on `window.codechromaDesktop`) and `MainWindow.ClipboardAsync` serves them only to the active, visible tab (writes capped at 4 MB). The xterm textarea is left alone for copy/cut/select-all (terminal Ctrl+C still reaches the PTY); paste is delivered to xterm as a clipboard event (bracketed paste preserved) or inserted into the focused editor with `execCommand`. Select-all is only taken in inputs, contentEditable and the bare page. Pending paste/cut is discarded if focus, value or selection (input or contentEditable range) changes. Terminal copy-on-select writes to the native clipboard (ordered, only for pointer-made selections). Hardware validation on macOS is still required.
