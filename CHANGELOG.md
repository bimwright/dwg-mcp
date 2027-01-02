# Changelog

## Unreleased

- Fix Windows low-integrity MCP client sandboxes being reported as a Windows user or elevation mismatch on AutoCAD 2025–2027 Named Pipes (FC-TGT-07 / `rvt-mcp#202` parity). When `dwg-mcp` runs below Medium integrity and Windows refuses the Named Pipe with `UnauthorizedAccessException`, tool calls, `dwg_switch_target(verify=true)`, and `dwg_health` now return `CLIENT_SANDBOXED` (`sandbox.kind: "low_integrity"`) with client-sandbox guidance instead of advising a user/elevation change; AutoCAD 2022–2024 TCP connections remain unaffected.
- Harden document identity and path validation: guard disposed `Document`/`Database` objects and `ObjectDisposedException` across `DocumentChangeCapture.DrawingKey`, `DocumentTargetGuard`, `AcadReportResolver`, and `HealthHandler`, handle invalid-character drawing titles safely on `net48` and `.NET`, and reject URI schemes (such as `x://...`) and invalid Windows path characters (`<`, `>`, `"`, `|`, `?`, `*`) in `DrawingSessionContract.IsAbsolutePath`.
- Refuse `insert_block` with a non-empty `block_path` inside `atomic=true` batches before starting the outer transaction (`ATOMIC_UNSUPPORTED_COMMANDS`), since importing an external DWG via `Database.Insert` runs outside the nested transaction and cannot be guaranteed to roll back atomically. Already-loaded `insert_block` calls remain allowed in atomic batches, and external `block_path` imports remain allowed with `atomic=false` or direct calls.
- Fix startup diagnostic log maintenance and retention noise: `DiagnosticLog.MaintainLegacyLogs` now coordinates across processes with a non-blocking single-flight lock and a 6-hour `.log-maintenance.stamp` cooldown (immediately invalidated if `BIMWRIGHT_KEEP_ALL_LOGS` turns off, and never stamped on failed or retrying passes), stops repeatedly dumping `Retained tail from debug.log` for already-compacted (`<= 64 KiB`) legacy logs or while `BIMWRIGHT_KEEP_ALL_LOGS` is on, tags maintenance and retention entries with the process role (`server` or AutoCAD year), and deduplicates `BIMWRIGHT_KEEP_ALL_LOGS` notices per role over the cooldown window (still logging immediately into a new or rotated `dwg-mcp.log`).

## 2.6.2 - 2026-12-28

Privacy documentation and unified update-check opt-out, Russian UI localization (#62), zero-shader own-thread compact activity toast and quieter update card, per-year installer selection, culture-invariant number handling, and fixes for Paper Space capture, AutoCAD 2024 associative bookkeeping, and `dwg_send_code` cancellation reporting (#58).

- Add [PRIVACY.md](PRIVACY.md) documenting local data storage, redaction and outbound requests, linked from all READMEs, `SECURITY.md`, `docs/safety.md` and `docs/configuration.md`, and add a privacy notice to the Windows Setup wizard.
- Unify update-check opt-out across the server and AutoCAD plug-in via `--disable-update-check` / `--enable-update-check`, `disableUpdateCheck` in `dwgmcp.config.json`, or `BIMWRIGHT_DISABLE_UPDATE_CHECK=1`, and raise the interactive update-check interval to 4 hours.
- Harden secret and path redaction in `SecretMasker` and `DiagnosticLog` to redact complete or truncated PEM private key blocks, escaped and unquoted `password` values, and local file paths in log lines.
- Align error and draft redaction across the bimwright family: `ErrorSanitizer` now also redacts forward-slash Windows paths, Unix paths and standalone/quoted `.dwg`/`.dxf`/`.dwt`/`.dws` file names (`<drawing>`) on wire errors, while both `ErrorSanitizer` and `BakeIssueDraftRedactor` preserve bare file-type extensions (`a .dwg drawing`, `(.dwg)`, `'.dxf'`, `` `.dwt` ``, `*.dws`, and JSON strings ending in a bare extension).
- Add Russian (Русский) to the interface languages in `MCPSETTINGS`. It covers settings, notifications, session history, reports and update notices, and shows the built-in tools with Russian descriptions, which the Tools tab can search. Tool names and what the agent receives are unchanged. Thanks to @alexblack8black (#62).
- `install.ps1 -Years` and the Windows Setup now change only the AutoCAD versions you choose, as in rvt-mcp. Until now every version that already had dwg-mcp was updated as well. A version you leave out keeps its plug-in and is reported as `unchanged`, with the warning `MANAGED_YEAR_KEPT` when it does not match the new server. Without `-Years`, all of them are updated as before.
- The activity toast does less work on AutoCAD's UI thread, as in rvt-mcp 2.6.1. What it reports and its settings are unchanged.
  - A burst of tool results redraws the card at most about 16 times a second instead of once per result. The last result is always shown. Status cards, pause and on/off still show at once, or with a redraw that is already waiting (at most 60 ms).
  - The card no longer uses blur, shadow or mask effects, and opening and closing it resizes the window at most twice instead of on every frame. The shadow is drawn as two flat layers, and the light that followed the pointer is gone.
  - Captures are read and decoded off the UI thread. While the next capture loads, a click still opens the one on screen.
  - New results are added to the activity list without rebuilding the rows already there.
  - Motion is off in a Remote Desktop session, as it already was when Windows animations are off.
- Fix the activity toast freezing, and its transparent part turning into a black box, while AutoCAD is busy, for example while it opens or regenerates a drawing or runs a script. The toast now has its own thread: it keeps its animations, opens under the pointer and closes on time. The gear and report rows still need AutoCAD's own thread, so their window opens when AutoCAD is free again.
- Fix the activity toast opening and closing late under the pointer when the computer is busy. The short hover delay waited until AutoCAD's UI thread was idle, which could take seconds; it now runs on time.
- Always name the app and the agent on the activity toast (`AutoCAD 2027 · Claude`), above the tool name. Until now a resting card showed `dwg-mcp 2027` for about a second and then only the tool, so toasts from several Autodesk apps were easy to mix up. The tool name now shows at once. The session history window keeps the name `dwg-mcp 2027`.
- Make the resting activity toast simpler and narrower (300 instead of 324 DIP). The four coloured dots with numbers are gone: nothing said what they meant, and they took the room of the tool name, which was often cut off. The card now shows the app, the agent and the tool; the mark on the left still tells the latest result. Hover over the card for the Success, Failed, Capture and Report counts, which now show only their words, without dots. The tooltip of the tool name is gone, because it covered these counts; the rows of the activity list keep theirs.
- The activity toast looks and moves as in rvt-mcp.
  - The mark has the colour of the latest result, like its row in the list: a green tick for a success, blue for a capture and violet for a report. Anything that failed, also a capture or a report, is a red cross. It is written stroke by stroke once the card has faded in; results that come fast show the finished mark at once.
  - The card opens downward unless the full card, with a capture, does not fit between the resting card and the bottom of the screen; only then, and if there is more space above, does it open upward. The place of the card decides, not the corner set in Settings, and it is checked again after each drag.
  - A card that opens upward is the mirror image of one that opens downward: the header stays under the pointer and the rest opens above it. Its window no longer moves or changes size while it opens and closes.
  - The rounded corners at the header stay as they are when the card opens. All four used to become smaller.
  - A new card slides in from above and leaves the same way, or from below when it opens upward. It used to slide in from the side.
  - A thin streak of light runs once around the card in the last 10 seconds before it closes. A new result takes it away, because the card then stays longer. It is hidden while the pointer is on the card, and off when Windows animations are off or in a Remote Desktop session.
- Show **dwg-mcp is ready** as a toast in the first AutoCAD session of each day, on the computer's own clock. It names the AutoCAD year and closes after 20 seconds. It does not appear while MCP is off, or when toasts are off or paused.
- Make the update card in AutoCAD much smaller. It no longer lists the release notes: **What's new** opens the release page. The prompt for your AI agent is now four lines: what to update, the installed and latest version, and the release page. The card stays in its corner when you open the prompt.
- Do not check for new releases or show the update card while MCP is off in AutoCAD, whatever the reason: `MCPSTOP`, auto-start off, or a failed start. The check starts when MCP runs. `dwg_health(check_updates=true)` still tells the agent about a new release.
- Hold AutoCAD's UI thread for less time when the activity toast shows a large `dwg_send_code` result. The result was parsed twice to build one line of text; it is now parsed once.
- Fix `dwg_send_code` promising that a running script is cancelled after 30 seconds (issue #58). Only compilation stops at 30 seconds: a running script keeps AutoCAD's main thread until it returns, so a slow native call can leave AutoCAD busy or freeze it. The tool description and docs now say so.
- Fix a script that throws `OperationCanceledException` being reported as "execution cancelled after 30s", as if it had not run. It is now a script error with `executed: true`; its changes may already be in the drawing.
- Fix `dwg_capture_view_image` failing on paper-space layouts, also when AutoCAD is idle (issue #58). AutoCAD writes temporary views and dictionaries into the drawing while it renders a layout, and the capture took them for a user's edit.
- Fix `dwg_inspect_view_region`, `dwg_restore_view` and paged reads (`dwg_query_entities` cursors, `dwg_get_drawing_profile` snapshots) refusing an unchanged drawing as changed. AutoCAD 2024 updates a drawing's associative network on every command, and that counted as an edit.
- Fix `dwg_set_system_variable` misreading a decimal number sent as text (`"2.5"`) for `DIMSCALE` or `TEXTSIZE` when the Windows regional format uses a decimal comma: Vietnamese, German or Spanish (Spain) set 25 without an error, Russian or French refused it. The decimal separator is now always a dot, and text with a comma (`"2,5"`, `"1,000"`) is refused on every computer. Numbers sent as numbers were always read correctly. Failing tests on a Russian computer were reported in #62.
- Fix `dwg_set_system_variable` writing a decimal comma when `CLAYER` gets a number on such a computer: `2.5` looked for a layer named `2,5`. Numbers in its error messages also use a dot now.
- Fix the score in `dwg_create_bake_issue_draft` using a decimal comma (`4,5`) on such a computer.
- When `dwg_capture_view_image` refuses a capture because the drawing, layout, viewport or camera changed, the error now names the fields that changed (for example `document.observed_revision`), without their values.

## 2.6.1 — 2026-12-19

Installer fixes and a Windows Setup. The tools are the same as in 2.6.0. If AutoCAD 2022-2024 did not load the plug-in after an install from a downloaded ZIP, run the 2.6.1 installer over it.

- Add a Windows Setup: `DwgMcp.Setup-v<version>-win-x64.exe` with a `.sha256`, next to the Setup ZIP. The wizard shows the AutoCAD versions and AI apps it finds, connects only the apps you tick, and changes nothing before **Install**. dwg-mcp then appears in Windows **Installed apps**, where it can be removed without the downloaded file; your settings and history are kept unless you choose to delete them. It runs the same `install.ps1` and `uninstall-all.ps1` as the ZIP. The file is not code-signed yet.
- `uninstall-all.ps1` also removes the Windows Setup's `setup\` folder and Installed apps entry once everything else is gone (an incomplete removal keeps both, so it can be repeated from there), and `install.ps1` keeps the version shown there up to date. `-Inspect` now gives the reason when a detected client cannot be configured (for example `codex CLI not on PATH`).
- Fix `uninstall-all.ps1 -Purge` stopping at the first file that is in use: it now deletes the rest of the data folder where it can, and the result lists what is left in `data.remaining` instead of an empty list.
- Fix the refusal on the AutoCAD Start page: with no drawing open, a write, `dwg_capture_view_image` or `dwg_survey_change_impact` said to call `dwg_switch_target` again, which changed nothing. It still returns `DOCUMENT_UNCONFIRMED`, and now says to open a drawing with `dwg_open_drawing` first and then verify it.
- Fix error messages cut off at a path in single quotes: `Access to the path '<path>' is denied.` no longer stops at `<path>`. The path itself stays hidden.
- Find the Claude Desktop config where version 19 keeps it on Windows: `%LOCALAPPDATA%\Claude-Data\<package>\`. The installer still read the file that the app left behind, so it could report an old `dwg-mcp` entry that no longer counts, and miss or not remove the real one. Export tools also refuse to write into that folder, as they already did for `%APPDATA%\Claude`.
- Fix the plug-in keeping the "downloaded from the internet" mark when the Setup ZIP was downloaded in a browser and extracted with File Explorer. AutoCAD 2022-2024 then did not load it (`0x80131515`). The installer already cleared the mark from the server and now clears it from the plug-in too. To repair an existing install, run the installer again.

## 2.6.0 — 2026-12-17

### Installer (BW-INSTALL-001)

- **Behavior change:** `install.ps1` no longer configures every detected MCP client by default. Without `-Client` it changes no client config and reports the detected clients and the server path; `-Client <names>` or `-Client all` configures them. `-Client claude-desktop` is refused (use the `.mcpb` extension).
- Fix the install failing on any PC with Grok installed: the default client wiring reached `grok`, which had no config recovery path, and stopped the whole install with "Client grok has no verified config recovery path" (since 2.1.1). Grok is now configured with `grok mcp add --scope user` and `~/.grok/config.toml` is backed up and restored on failure; `-Client all` skips and reports a detected client it cannot configure instead of failing. A client named in `-Client` that cannot be configured (not detected, CLI not on PATH, config not valid JSON) now stops with exit 2 before any change instead of being skipped silently.
- New `-Inspect` (report the machine state and the install plan, change nothing) and `-ResultPath <file>` (JSON result, schema `bimwright.install/v1`) on `install.ps1` and `uninstall-all.ps1`, with fixed exit codes: 0 ok, 1 error, 2 invalid arguments, 10 AutoCAD running, 11 blocked, 20 package invalid, 30 no compatible AutoCAD year, 40 partial, 50 failed and rolled back, 60 needs repair.
- `-Years` naming a year the package does not ship now stops with exit 30 before any change; an install with no AutoCAD year to install stops with exit 30 instead of installing only the server.
- `install.ps1 -Uninstall -Years <years>` removes only those years and keeps the others.
- `uninstall-all.ps1` never prompts: without `-Yes` it lists the plan in the result (`dry_run: true`) and exits 2. With `-Yes` it also removes the `dwg-mcp` entry from every MCP client that has one, reading each config back: a missing or failing client CLI no longer reads as removed, the entry is cut from the config file (JSON, or the Codex/Grok TOML table), and an entry that still remains gives exit 40 with `UNCONFIGURE_CLIENT`. AutoCAD running stops it with exit 10 and `CLOSE_HOST`, like `install.ps1`.
- **Behavior change:** `uninstall-all.ps1` reports an MCP client whose config file it cannot read (not valid JSON or not a JSON object) as `failed` with the reason and `UNCONFIGURE_CLIENT`, and exits 40, because it cannot confirm the `dwg-mcp` entry is gone; it no longer reports that client as skipped or without an entry. The file is left unchanged, and the plug-in, the server and the other clients' entries are still removed. `install.ps1 -Uninstall -Client <name>` reports such a client the same way, and so do `-WhatIf` (still exit 0) and the plan without `-Yes` (still exit 2), which write nothing. A `dwg-mcp` entry in a config that is not valid JSON as a whole no longer counts as known: `-Inspect` and `-PruneOldServers` warn `CLIENT_REFERENCE_UNKNOWN` and keep every old server copy.
- `uninstall.ps1` in the repo is now the same wrapper of `uninstall-all.ps1` as in the Setup ZIP (it used to run `install.ps1 -Uninstall`).
- A failed first install now removes the folders it created, so a retry no longer stops as a foreign bundle (exit 11). `-PruneOldServers` keeps a server copy that a client still starts or that is running, and runs after client wiring. A Codex repoint keeps `config.toml.bak`. `-ResultPath` inside the Setup folder is refused with exit 2. `install.ps1 -Uninstall` reports a plug-in file it cannot remove (exit 40, `REMOVE_FAILED`) instead of stopping half way with exit 1.
- Fix the upgrade failing (exit 50, rolled back) while an MCP client runs the server from `server\current`: Claude Desktop and other launchers start `dwg-mcp.exe` with that folder as the working directory, and Windows does not let such a folder be renamed. The installer now keeps the folder and swaps the files in it (a running exe can be renamed); the old copy is kept until no client runs it, and a rollback swaps the files back. This applies to upgrades from any earlier version.
- Moving the pre-rename data root (`%LOCALAPPDATA%\Bimwright\Dwg\`) while a dwg-mcp server still runs from it now stops with exit 11 (`LEGACY_ROOT_IN_USE`, `next_steps: RESTART_CLIENT`) before any change, instead of failing with exit 50. `-Inspect` warns about it.
- Claude Code and Grok are configured at user scope only; a project or local entry is reported (`PROJECT_ENTRY_SHADOWS`) and no longer removed.
- The install writes a receipt (`server\current\manifest.json`) so the next run reports the installed version. The Setup ZIP ships `AGENTS.md` (the install flow for AI agents) and `install-contract.ps1`; `manifest.json` adds `packedYears`/`supportedYears`.
- `-PruneOldServers` keeps a server copy that a client still starts, however its entry is written (`env` order, `/` separators, JSONC, TOML, array or object command, launcher arguments). When an entry cannot be read, it keeps every copy and warns.
- The installer recognises a running server after its folder was moved, and an old server copy that runs as `Bimwright.Dwg.Server.exe` (the name before the rename): `-Inspect` reports it running and `-PruneOldServers` keeps it. This also works on Windows PowerShell 5.1 when `%TEMP%` holds letters the ANSI code page cannot write (for example a Vietnamese user name on an English Windows): the installer builds its process lookup in memory instead of compiling it with `Add-Type`.
- New `tests/installer/InstallerContract.Tests.ps1` runs the installer as a real process in an isolated profile on Windows PowerShell 5.1 and PowerShell 7.

### Reports window

- The Reports window does less work on a large report folder. A reload reads only reports that are new or changed since the last load. A report file over 8 MiB is skipped. A hidden window no longer reloads on every new report; it reloads once when shown again. Deleting a report no longer blocks AutoCAD while the file is removed, and now also evicts its in-process task map entry so saving the same `task_id` afterwards creates a fresh report instead of resurrecting the deleted ID. A reload no longer waits forever when AutoCAD shuts down during it.
- Clicking a `dwg:` link now keeps your zoom: AutoCAD centers the view on the linked entities and selects them, and zooms out only when they do not fit on screen. Before, every click zoomed to the entities plus a 10 % margin, so a small entity filled the screen and you had to zoom back out by hand. The size is measured in the view's own axes, so a twisted view or rotated UCS also keeps the entities on screen. Set `"reportLinkZoom": "fit"` in `settings.json` for the old behavior.

### Report sharing

- The Reports window can **Share** a report as a `.bwreport` file (sender, optional note) and **Import** such files, by button or drag and drop: up to 20 files at a time, 2 MiB each. Shared files leave out session tokens, local file paths and call references, keep only `acad_year` in `source`, and re-mask summary, body, sender and note. A file from another bimwright product, a newer format, or one that fails the report limits is refused and changes nothing. Imported reports live under `reports\imported\` (at most 200), show who shared them, match the open drawing by normalized filename, verify the recorded AutoCAD entity type before selecting/zooming, and are never read by `dwg_get_report_history`. When a link falls back from an open document token to matching by path or filename (for both local and imported reports), `AcadEntityNavigator` checks the active drawing first before scanning other open tabs.
- New bundled read-only skill `dwg-rebind-shared-report` (prompt `dwg_rebind_shared_report`, workflow `rebind_shared_report`). It re-links an imported report whose links do not reach the open drawing: it treats the file as untrusted data, locates matching entities with read-only tools, confirms matches with the user, and writes a new local report without modifying the drawing. The Reports window's **Copy prompt for agent** hands it the imported file path. `skills/list` and `dwg_get_workflow` now list four bundled workflows.

### History: Activities tab

- Redesign the History **Activities** tab ([#47](https://github.com/bimwright/dwg-mcp/pull/47)), as in rvt-mcp: commands are grouped into bursts, `dwg_batch_execute` rows expand into their sub-commands, and each call shows WHAT (the tool's full description), INPUT (highlighted C# for `dwg_send_code`, typed parameters, baked-tool and batch views), RUN (status, duration, estimated tokens, input and output sizes) and OUTPUT (highlighted JSON, a Table view for row arrays and the local spill receipt). Labels are in English, Vietnamese and Simplified Chinese.
- History opens only spill files inside the local `outputs` folder (no UNC, relative, out-of-root or reparse paths); code and output stay redacted as before.

### MCP 2026-07-28 (SDK, Tasks, Skills)

- Update `ModelContextProtocol` from `1.4.2` to `2.4.1`. The server now negotiates MCP `2026-07-28` (`server/discover`) while still accepting older clients (`initialize`), and refreshes per-request client identity via `AsyncLocal` (`SDK-CLIENT-NAME`).
- Add opt-in MCP Tasks (`ModelContextProtocol.Extensions.Tasks` `2.4.1`, SEP-2663) for 7 long-running AutoCAD tools (`dwg_get_drawing_profile`, `dwg_cluster_bands`, `dwg_translate_and_rewrite`, `dwg_collapse_and_rewrite`, `dwg_open_drawing`, `dwg_export_dxf`, `dwg_batch_execute`) with 1:1 `taskId`/`requestId` wire binding, 1-hour result retention, 10 s poll interval, honest pre/post-dispatch cancellation (`FC-BUSY-04`), and synchronous fallback for clients without task opt-in or on `2025-11-25`.
- Add bundled MCP Skills (`ModelContextProtocol.Extensions.Skills` `2.4.1`, SEP-2640) backed by a single-source `WorkflowCatalog` (`dwg-translate-text`, `dwg-review-large-drawing`, `dwg-safe-edit`), keep `dwg_translate_text` and `dwg_review_large_drawing` prompts as thin wrappers, and add read-only `dwg_get_workflow` (`meta` toolset; 55 tools default / 79 with `--toolsets all`, 24 default read-only / 30 with `--toolsets all --read-only`).
- Add bounded passive MCP feature logging (`[McpSession]`, `[Prompts]`, `[Skills]`, `[Workflows]`, `[Tasks]`) via `DiagnosticLog` to `dwg-mcp.log` (never creates `*.jsonl` call logs when `--disable-call-log` is set).
- The server instructions and the READMEs link the feedback page (https://bimwright.dev/feedback). The link is descriptive only; nothing is sent.
- Tighten eager startup tool descriptions (`dwg_list_available_targets`, `dwg_switch_target`, `dwg_health`) and move `dwg_report_task_result` to lazy loading (`alwaysLoad` off) with automated byte-budget tests (`<= 1,200 B` per eager tool, `<= 2,800 B` total eager metadata) so multi-gateway clients with tight startup budgets never evict startup tools.

### Code Modules and user skills (Q9)

- Add Code Modules, ported from rvt-mcp: `dwg_save_code_module`, `dwg_list_code_modules`, `dwg_delete_code_module` and a `modules` parameter on `dwg_send_code`. A module is a reusable C# helper (types, delegates and methods only) saved in `%LOCALAPPDATA%\Bimwright\dwg-mcp\modules\` after a compile-only check on the pinned AutoCAD (an active drawing is required; nothing runs). `dwg_send_code(modules=[...])` sends the saved modules and their `requires` with the script, and AutoCAD compiles them together, also with `compile_only`; errors name `module:<name>` and its line. Limits: 64 KiB per module, 32 resolved modules, 256 KiB in all, dependency depth 16. `expected_hash` on save and delete is optional: pass the `hash` from `dwg_list_code_modules` to change only that revision (`MODULE_CONFLICT` otherwise, nothing changes). Module source with credential-like values is refused (`SCRIPT_SOURCE_NOT_STORABLE`); the call log keeps the source length and SHA-256 only.
- `dwg_save_code_module` and `dwg_delete_code_module` are removed with `dwg_send_code` (`--disable-send-code`, `--read-only`); `dwg_list_code_modules` reads local storage only and stays available, also under `--read-only`. Modules never run LISP.
- Gateway and plugin must be updated together for modules: the gateway checks `script_modules_version` on plugin health and refuses an older plugin with `SCRIPT_MODULES_UNSUPPORTED` and `isError=true` before sending the script. Scripts without modules are unchanged.
- Add user skills, ported from rvt-mcp: `dwg_save_skill` and `dwg_delete_skill` save and remove Markdown procedures in `%LOCALAPPDATA%\Bimwright\dwg-mcp\skills\<name>\SKILL.md`. A saved skill appears at once after the bundled skills in MCP `skills/list`, `resources/list` and `dwg_get_workflow` (marked as user-saved guidance) and leaves them when deleted. Bundled skills cannot be overwritten or deleted; 96 KiB per skill, 50 skills; symlinks and junctions are refused. Both tools are removed under `--read-only`.
- Tool count: 84 (60 at bare default startup); `--read-only` exposes 25 by default and 31 with `--toolsets all`.
- Reject raw prefixed provider tokens (`AKIA`/`ASIA` AWS access keys, `gh[pousr]_`/`github_pat_` GitHub tokens, and PEM private key headers) in code-module persistence checks and `SecretMasker`, and harden `ToastContentBuilder` generic JSON field reads so a non-string `message` does not discard a valid string `summary`.

### Toast & Appearance

- Redesign the activity toast with Optical Glass and a 1-row Dynamic Island resting capsule. A deliberate hover expands it to the identity line, a 4-column counter dock (success, failed, capture, report; click a counter to show only those calls), the recent activity list, and a footer with **Pause for today** and a Settings gear that opens `MCPSETTINGS` on its Toast tab. Ported from rvt-mcp.
- Show a brief compact host-identity intro (`dwg-mcp <year>`, without agent or PID) on the resting 1-row capsule whenever a new activity card opens, then roll it upward into the latest tool name (skipped on status cards and reduced motion, cancelled immediately on hover or drag); update the left status orb to reflect the latest call's outcome (`✓` emerald vs `✕` crimson) while the red failed counter keeps the card's total failure count.
- **Behavior change:** a click on the card no longer opens History or a report. A report row in the expanded card opens that report in the Reports window, and the card stays open (only × or the idle time closes it); History stays on `MCPHISTORY` and Settings. A card with an agent report no longer stays 30 s longer: it closes after the normal idle time.
- Fix the expanded toast not collapsing when the pointer leaves: a `MouseLeave` read at the same pixel as the last `MouseMove` is no longer ignored, the 24 DIP shadow margin no longer counts as the card, and the card collapses on the next tick when Windows misses `WM_MOUSELEAVE`.
- Add **Glass opacity** (`toastOpacity`, 50–100 % in 2 % steps, default 80 %) and **Appearance** Light/Dark (`toastTheme`, default `"light"`, optional `"dark"`) to `MCPSETTINGS` → Toast, saved in `settings.json`. Both preview live on the card; the theme saves at once, the opacity when you release the slider. The appearance also themes the Reports window, live if it is open; a saved `"auto"` reads as `"light"`. A failed save shows under the control and the new value stays for this session.
- **Behavior change:** the card can be dragged by default (`toastDragEnabled` is on unless `settings.json` sets it to `false`). Dragging is steadier: a drag is committed when the mouse capture is lost or the button-up is missed, the card is not replaced, parked or resized while you drag, hover timers stop when a drag starts, a bottom-anchored card no longer jumps when dragged down after a hover, and dropping it with a thumbnail open keeps its resting height. A dragged position is saved off the UI thread; a failed save shows in open Settings.
- Drag across monitors with different DPI: the card moves in physical pixels, stays on a secondary or negative-coordinate monitor, and comes back onto a remaining monitor when one is unplugged.
- Capture thumbnails sit in a taller 156 DIP slot with a centred, hairline-bordered frame (decoded at 480 px), so 16:9, 4:3 and portrait captures show without dark side bars or cropping; the card is 324 DIP wide.
- A card that slides to another corner now always stops in its place. When the last frames of the slide were not drawn (for example while AutoCAD was busy), the card stayed where the last drawn frame left it until the next update moved it. Same fix as bimwright/rvt-mcp#136.

### Batch

- **Behavior change:** `dwg_batch_execute` now stops at the first failed step by default (including `send_code` reporting `ok:false` or a non-boolean status), caps batches at 20 commands, and returns outer `ok:false` (`BATCH_STEP_FAILED:` for non-atomic failures, `BATCH_ROLLED_BACK:` for atomic rollbacks) with MCP `isError=true` whenever any step fails (in both synchronous calls and MCP Tasks final results). The full batch body and every entry of `results` are preserved, and earlier committed writes in a non-atomic batch stay visible to change history and report reminders.
- Unexecuted steps after a failure are listed in order with `outcome:"skipped"`, `ok:false`, `command_ok:false`, `mutation_applied:false`, and `result:null`. Pass `continue_on_error=true` (non-atomic only; refused with `INVALID_ARGUMENT:` when combined with `atomic=true`) to run the remaining steps after a failure while still reporting outer `ok:false` and `isError=true`.
- **Behavior change:** a step whose per-entity results report an error (`update_texts`, entity edits such as `move_entities` and `change_layer`, `get_entity_properties`, and `set_block_attributes` with `strict_tags`) now counts as a failed step in non-atomic batches too, including baked macros run through `dwg_run_baked_tool`. The batch stops there by default, or continues with `continue_on_error=true`, and returns outer `ok:false` (`BATCH_STEP_FAILED:`) and `isError=true` with the per-entity details kept in the step's `result`. Before, only `atomic=true` batches checked these results; non-atomic batches reported the step as `succeeded` and the batch as `ok:true`.
- Batches over 20 commands are refused before anything is sent or started with `INVALID_ARGUMENT:` and `isError=true` at both gateway and plugin. Baked macros run through `dwg_run_baked_tool` keep running regardless of step count so existing saved macros do not break, and now stop at the first failed step with outer `ok:false` (`BATCH_STEP_FAILED:`), `isError=true`, and step results preserved. Any other `dwg_run_baked_tool` result with `ok:false` now also carries MCP `isError=true`.
- Gateway and plugin must be updated together for `dwg_batch_execute`: the gateway now checks `batch_contract_version` on plugin health before sending any batch (atomic or non-atomic) and refuses older plugins with `BATCH_CONTRACT_UNSUPPORTED:` and `isError=true` before sending any command.

### Errors

- **Behavior change:** a command that AutoCAD could not start because it was busy now returns `HOST_BUSY` instead of `ACAD_BUSY`, the code the other bimwright gateways use. The command was not started and does not run later; retry when AutoCAD is idle. For this release the message still names the former code `ACAD_BUSY`, and the gateway still understands `ACAD_BUSY` from an older plugin and reports it as `HOST_BUSY`. `dwg_health` keeps `UI_BUSY`.
- Every refusal or failure that carries an error code (any tool result whose JSON has `ok:false`, such as `HOST_BUSY`, `QUEUE_FULL`, `DOCUMENT_CHANGED`, `PAIRING_REQUIRED`, `TARGET_*` or `INVALID_ARGUMENT`) now sets MCP `isError=true`, in synchronous calls and MCP Tasks final results. Before, most tools returned these failures with `isError` unset.

### Permissions

- **Behavior change:** tools that delete or overwrite existing drawing data now advertise `destructiveHint=true`, even when AutoCAD UNDO can restore the change (BW-PERM-001): `dwg_erase_entities`, `dwg_explode_block` (erases the block reference it explodes), `dwg_purge_drawing`, `dwg_batch_execute` (its steps can erase, purge and overwrite), `dwg_set_block_attributes`, `dwg_update_texts`, `dwg_change_layer`, `dwg_change_color`, `dwg_move_entities`, `dwg_rotate_entities`, `dwg_scale_entities`, `dwg_translate_and_rewrite`, `dwg_apply_unicode_style` and `dwg_collapse_and_rewrite`. Their other annotations and their descriptions are unchanged, and `dwg_send_code` still carries no annotations, which MCP clients treat as destructive. MCP clients may ask for confirmation more often.

### Fixes

- Fix AutoCAD's MCP listener failing to start when the discovery descriptor file is briefly held open by another reader (`Unable to remove the file to be replaced`, affects v2.5.3): discovery file replacement now retries on any `IOException`, matching the other bimwright gateways.
- Fix plugin settings and task reports being lost when the file is briefly held open by another reader: file replacement now retries on `IOException` and `UnauthorizedAccessException` like the discovery file.
- Return `INVALID_TARGET_SELECTOR` with MCP `isError=true` when `dwg_switch_target` receives a malformed target selector (leaving the current binding unchanged without contacting AutoCAD), and set MCP `isError=true` on all other `dwg_switch_target` refusals (`TARGET_REBIND_REQUIRED`, `AMBIGUOUS_TARGET`, verification and discovery failures).
- Accept the `pid:` / `id:` target selector prefix in any case (`PID:<PID>`, `ID:acad-<year>-<PID>`) in `dwg_switch_target`, `--target`, and `BIMWRIGHT_DWG_TARGET`, as the target spec requires; the value after the prefix keeps its rules. An empty or blank selector in `dwg_switch_target` is refused with `INVALID_TARGET_SELECTOR` and MCP `isError=true`; it no longer selects automatically or confirms a session. Startup with no `--target` is unchanged.
- Accept `auto` (case-insensitive) as a target selector in `dwg_switch_target`, `--target`, and `BIMWRIGHT_DWG_TARGET`: picks the only running AutoCAD instance, refuses with `AMBIGUOUS_TARGET` when several match, and never moves an existing binding (`TARGET_REBIND_REQUIRED`, even with `rebind=true`).
- **Behavior change:** after another drawing becomes active in AutoCAD, read tools (for example `dwg_get_drawing_info`, `dwg_list_layers`, `dwg_query_entities`) run on the active drawing and report it in `_target`. Before, they were refused with `DOCUMENT_CHANGED` like writes. Writes are still refused with `DOCUMENT_CHANGED` before they start until `dwg_switch_target(verify=true)` confirms the drawing, and `dwg_survey_change_impact` and `dwg_get_change_records` without `drawing_key` still need the verified drawing. Takes effect with the updated AutoCAD plugin.
- When `dwg_switch_target` verification finds another process behind the selected PID (`TARGET_CHANGED`), the refusal now says that the previous binding was preserved, like the other verification refusals. The binding was already left unchanged.
- Fix diagnostic log compaction failing when the log file is briefly held open by another process: file replacement now retries up to five times on `IOException` and `UnauthorizedAccessException`, so log maintenance no longer fails on a transient antivirus or indexer handle.
- Fix log maintenance failing on transient file-swap refusals (`0x80070497`, `0x80070498`): log maintenance now also retries a log swap that Windows refused because another program briefly held the file, instead of marking maintenance as failed.
- Fix drawing history (opt-in) reporting a write that AutoCAD refused before it started as `outcome_unknown` (since 2.5.1, FC-BUSY-04). A write refused with `HOST_BUSY` (also an older plugin's `ACAD_BUSY`), `QUEUE_FULL`, `TARGET_CHANGED`, `TARGET_UNCONFIRMED`, `TARGET_UNAVAILABLE`, `DOCUMENT_CHANGED`, `DOCUMENT_UNCONFIRMED` or `PAIRING_REQUIRED` now gets no `_history` receipt, with history on or off, and records nothing, like the refusals the gateway makes before sending. A write that timed out or lost its connection after it was sent still reports `outcome_unknown`: inspect the drawing before retrying it.
- Fix results saved to the `outputs` folder at the same time (several gateways, AutoCAD sessions or MCP Tasks) coming back without their output file (`output_artifact` `reason: "storage_busy"`): each save held the shared lock while it wrote, flushed and re-read the whole file, and the next saves gave up after 250 ms, about five saves on a hard disk. A save now writes, flushes and hashes its file before it takes the lock, holds the lock only for retention and the final rename, and waits up to 2 s for it. A save that still cannot get the lock returns `storage_busy` as before; it never reports a file it did not keep.
- Fix the `outputs` folder deleting a result file only minutes after it was saved: when the folder was over its 64-file or 256 MiB cap, each new save evicted the oldest files at any age, so an agent could lose output it had just been told to read. The caps now evict only files older than 36 hours, oldest first; when every file is younger, the folder keeps them all and the new file is saved anyway. Files are still deleted after 7 days. The receipt's `retention` adds `min_retention_hours: 36`, and its `eviction` text no longer says that capacity may evict before max age.
- **Behavior change:** every tool's text result now has the family response budget: a warning at 64 KiB, a strong warning at 256 KiB and a 1 MiB limit (it was 1 MiB / 8 MiB / 80 MiB for every tool but `dwg_send_code`). A result with an inline image keeps 1 MiB / 8 MiB / 80 MiB. A read over the budget now fails with `isError=true`, `ok=false` and an error that starts with `RESPONSE_TOO_LARGE:` and says how to narrow the read (`_response_budget.code` is `RESPONSE_TOO_LARGE`); a completed write over the budget returns a short summary with its own outcome. Both keep the whole result in `output_artifact`. Change-history pages are capped at 1 MiB and get the 64 KiB warning. The thresholds stay settable (`--response-budget-bytes`, `--response-warn-bytes`, `--response-strong-warn-bytes`, their JSON and `BIMWRIGHT_DWG_RESPONSE_*` forms); set all three to `2147483647` to turn the guard off.
- Fix a result not being saved to the `outputs` folder (`storage_unavailable`) while an old output file was open in another program: a file over 7 days old, or over a cap and older than 36 hours, that cannot be deleted now is skipped and removed by a later save, and the new file is saved.
- Fix a result not being saved to the `outputs` folder (`storage_unavailable`) when a leftover temporary file was read-only, denied deletion, or held with a lock violation (antivirus or the indexer): such a file is now left for a later save to remove. Other errors, such as a missing folder or a full disk, still report `storage_unavailable`.
- `dwg_send_code`, `dwg_batch_execute` and `AGENTS.md` now say that output files are kept at least 36 hours and at most 7 days (they said only "7 days").
- Redact credentials (`sk-...`, `Bearer ...`, `api_key`/`password`/`token`/`secret` assignments and JSON fields), `http://`/`https://` URLs, Windows and UNC paths, and `.dwg`/`.dxf`/`.dwt`/`.dws` filenames from `title`, `description`, and `PayloadJson` in `dwg_create_bake_issue_draft` output while keeping suggestion metadata (`id`, `source`, `score`, `tool` name, and JSON keys) intact.
- Fix a deleted report coming back: after `ReportStore.Delete`, saving a result again with the same `task_id` reused the deleted report's ID. It now creates a new report ([#46](https://github.com/bimwright/dwg-mcp/pull/46)). Same fix as rvt-mcp.

## 2.5.3 — 2026-12-09

### Fixes

- Fix `dwg_send_code` failing on AutoCAD 2022–2024 with "The type initializer for 'PerTypeValues`1' threw an exception", even with `compile_only` (issue #37). The plug-in ships `System.Runtime.CompilerServices.Unsafe` 6.0.0.0 while `System.Memory` asks for 4.0.4.1, and AutoCAD has no binding redirect for it, so the script engine loaded only where AutoCAD itself provides 4.0.4.1 (AutoCAD 2024 does). The .NET Framework plug-ins now load their own copy of the script engine's dependencies when such a bind fails, if it is the same assembly at the requested version or newer. AutoCAD 2025–2027 were not affected. A script engine failure now reports the whole exception chain, including the assembly that could not be loaded, and a failure while loading the engine no longer escapes as a bare error message.

### Security and transport hardening

- **Path policy hardening (`ExportPathPolicy`, `dwg_inspect_lisp`, `dwg_attach_image`, `dwg_insert_block`, `BoundedLogFile`):** reject UNC (`\\server\share`), device/extended (`\\?\`, `\\.\`), wildcard and NTFS Alternate Data Stream paths, reject symlinks and directory junctions (including direct junction paths in `BoundedLogFile.RefuseLink`), resolve 8.3 short names and subst drives, re-reject UNC paths and mapped `DriveType.Network` drives after canonical resolution, and block writes to protected directories (`%LOCALAPPDATA%\Bimwright`, Autodesk ApplicationPlugins, Startup, Windows, Program Files, `.ssh`, and MCP client config directories). Fix repository-root detection in git worktrees (`.git` file) and boundary prefix matching. Validate `dwg_inspect_lisp` read paths (`.lsp`/`.fas`/`.vlx`/`.mnl`), validate `dwg_insert_block` `block_path` (`.dwg`) before probing the filesystem, and refuse ADS/reparse points in `dwg_attach_image`.
- **Fail-closed corrupt configuration:** if `dwgmcp.config.json` is unreadable, empty, malformed, has trailing tokens, duplicate keys, a non-object root, or non-boolean security flags, the gateway starts fail-closed (read-only, `send_code`/ToolBaker/LAN bind/change history locked off even if env/CLI flags try to re-enable them), warns on stderr, reports `config.code = "CONFIG_CORRUPT"` in `dwg_health`, and prefixes refusals with `CONFIG_CORRUPT:`.
- **`dwg_batch_execute`, `CommandDispatcher`, and ToolBaker policy enforcement:** enforce active toolsets (`TOOL_DISABLED`), ToolBaker policy (`TOOLBAKER_DISABLED`), and case-insensitive direct-call checks (`EntityQueryOptions.RequiresDirectCall`) on every batch subcommand before dispatch, reject untrimmed command whitespace in `CommandDispatcher.ValidateCommand` (closing `activate_document` guard and change-capture bypasses), reject non-object `runtime` envelopes, and monotonically latch tightened gateway runtime policy (`read_only`, `enable_send_code`, `enable_toolbaker`, `config_corrupt`, `toolsets`) per connection across TCP and Named Pipe frames.
- **Named Pipe / TCP hardening, pre-auth type safety, discovery concurrency, and disconnect cancellation:** create AutoCAD 2025-2027 Named Pipes with `PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance` and reject remote SMB pipe clients (`GetNamedPipeClientComputerNameW`). The gateway connects with `PipeOptions.CurrentUserOnly` + `TokenImpersonationLevel.Identification`, verifies the target server PID (`GetNamedPipeServerProcessId`) before sending requests, bounds wire JSON parsing (`MaxDepth = 72`) with sanitized error handling in `PluginClient.SendStreamAsync`, and turns `SwitchTargetAsync` transport/parse errors into structured `TARGET_VERIFICATION_FAILED` refusals. `CommandDispatcher` validates string types for `id`/`auth` pre-auth (preventing non-string JSON auth/toast bypasses) and rethrows `OperationCanceledException` on client disconnect so transports stop without writing to disconnected sockets. Both Pipe and TCP drop non-JSON and unauthorized connections immediately with a 15 s pre-auth idle limit and 250 ms unauthorized write cap; Named Pipe read/write timeouts use `CancelIoEx` preserving the `FirstPipeInstance` handle. Discovery writes prepare and ACL-restrict temp files outside the `Local\` mutex (2000 ms timeout), `AuthToken` snapshots descriptors under lock while querying `Process.StartTime` outside, and `TryReadLegacy` handles `Win32Exception` transiently so elevated AutoCAD 2024 `portAcad24.txt` files are never deleted.
- **Cryptographic session tokens, discovery file ACL and ToolBaker policy tokens:** generate 32-byte CSPRNG session tokens (`RandomNumberGenerator`) verified in constant time (replacing `Guid`), create temporary discovery files with current-user-only protected-DACL Windows file ACLs before writing tokens (`acad-<year>-<pid>.json`, `acad-<year>.json`, `portAcad24.txt`), and add LINQ expression tokens (`System.Linq.Expressions`, `Expression.`, `IQueryProvider`, `AsQueryable`) to `BakeCompilerPolicy`.
- **Strict argument validation (`ToolArgumentGuard` & `SchemaValidator`):** reject unknown top-level arguments on all non-read-only tools and reject safety/scope-like unknown keys (stripping whitespace, `_`, and `-` during normalization) on read-only tools with `INVALID_ARGUMENT` (key-only logging, never values) before dispatch. Sync `CommandSchemas.ApplyBake` with `AcceptBakeSuggestionHandler` and validate unknown keys for `batch_execute` subcommands.

### Performance and views

- **Scripting metadata cache & assembly lifecycle (`dwg_send_code`):** cache Roslyn `MetadataReference` entries in `ScriptReferences` (keyed by path, last write timestamp and length, loaded without holding OS file locks), cache compiled PE/PDB artifacts (64 entries) with fail-closed host-safe result detachment (forcing detachment when scan node/depth budgets are exceeded or for non-primitive wrapper structs/tuples such as `ITuple` and `KeyValuePair`), and load dynamic script assemblies in a collectible `AssemblyLoadContext` on .NET 8/10 (AutoCAD 2025-2027). Because AutoCAD's `Acdbmgd.dll` (`ExtensionLoader`) subscribes to `AppDomain.AssemblyLoad` and retains loaded assembly keys in-process, AutoCAD 2025-2027 reuses loaded script assemblies in a bounded 128-entry LRU cache (calling `Unload()` on eviction, matching `net48`'s 128-entry reuse on AutoCAD 2022-2024) so repeated identical scripts do not multiply pinned assemblies, while host-free runs unload immediately after each call.
- **View capture `include_image` toggle & delivery hardening:** add optional `include_image` (default `true`) to `dwg_capture_view_image` so callers can request metadata/file receipts without inline base64 image payloads; validate read paths against `ExportPathPolicy`, confine default captures to the captures directory, and stream inline reads within the 8 MiB cap.

### Installer, host UI, docs and CI

- Use `Platform="AutoCAD*"` in `scripts/PackageContents.xml` for all AutoCAD years (2022-2027) so the bundle autoloads in AutoCAD-based vertical products such as Advance Steel, Civil 3D, Map 3D, Plant 3D and MEP (issue #5, PR #21).
- Update notice layout improvements: show release notes, single-row footer, smooth scrollbar, and History/Reports trigger (PR #20).
- Implement BW-DOC-001 README contract, modular `docs/`, native AutoCAD 2025 showcase sheet, Private Vulnerability Reporting policy in `SECURITY.md`, recursive `docs/**/*.md` checks in `scripts/check-readme-contract.ps1`, and Dependabot configuration pinning Roslyn scripting to 4.13.x (PR #22, #23, #25, #26, #27, #28, #30, #32).

## 2.5.2 — 2026-11-26

This release begins an ongoing MCP gateway upgrade focused on cleaner server instructions, tool discovery, and client compatibility.

- Report `CLIENT_SANDBOXED` when the MCP client runs the gateway inside a Windows AppContainer (rvt-mcp#71, for example Codex Desktop). There the gateway can neither read AutoCAD's discovery files nor reach AutoCAD, and before it only reported no target. When the sandbox is detected and no AutoCAD is found, target tools and `dwg_switch_target` refuse with `CLIENT_SANDBOXED` and send nothing, `dwg_list_available_targets` adds a `sandbox` block and a `note`, and `dwg_health` reports `CLIENT_SANDBOXED`. `dwg_health` includes the `sandbox` block whenever the sandbox is detected. The message explains that the sandbox protects the computer and that a person must choose to let this one MCP server run outside it, preferably with a per-server exception. The gateway never tries to bypass the sandbox. Outside a sandbox nothing changes.
- Shorten the server instructions from 14,251 to at most 2,048 UTF-8 bytes. Claude Code cut them at 4,096 characters, so the tool guidance, `send_code`/`run_lisp` rules and report guidance were never read. The instructions now hold the product keywords, the start sequence (target, health, report), a short tool index (noting optional `--toolsets all` tools) and a final "Safety & permissions" block. Guidance that belongs to one tool moved into that tool's description (`dwg_health`, `dwg_switch_target`, `dwg_list_available_targets`, `dwg_get_current_target`, `dwg_list_open_documents`, `dwg_open_drawing`, `dwg_get_drawing_info`, `dwg_get_drawing_profile`, `dwg_query_entities`, `dwg_get_selected_texts`, `dwg_translate_and_rewrite`, `dwg_capture_view_image`, `dwg_batch_execute`, `dwg_send_code`), and `dwg_capture_view_image` states file-write impact and undo limits in its first sentence. Both the instructions and all existing-entity modifying/erasing/compound tools (`ModifyTools`, `BlockWriteTools`, `dwg_batch_execute`, `dwg_run_baked_tool`, `dwg_send_code`) point to `dwg_survey_change_impact` before modifying existing entities. Startup and report tools (`dwg_health`, `dwg_list_available_targets`, `dwg_switch_target`, `dwg_report_task_result`) set `_meta["anthropic/alwaysLoad"]: true` and `_meta["antigravity/alwaysLoad"]: true` when registered (`dwg_send_code` never does). Tests keep the instructions within 2,048 UTF-8 bytes, every tool description within 4,096 characters/bytes, and every parameter description within 2,048 UTF-8 bytes.

## 2.5.1 — 2026-11-23

This release was prepared as 2.2.0 and ships as 2.5.1, the shared release number of the four bimwright gateways (rvt-mcp, dwg-mcp, nwd-mcp, ipt-mcp). The number does not mark breaking changes; the entries below list what changed since 2.1.2.

- Update the gateway MCP SDK to 1.4.2.
- Update the isolated AutoCAD scripting runtime to Roslyn 4.13.0.
- Update Newtonsoft.Json to 13.0.4 and keep plugin JSON serialization compatible with older host-loaded versions.

- Move the gateway to .NET 10 LTS. Setup includes the gateway runtime. The framework-dependent NuGet tool requires .NET 10.
- Update the gateway SQLite provider and native engine used by ToolBaker and drawing history.
- Add `BIMWRIGHT_KEEP_ALL_LOGS` (`1`, `true`, `yes` or `on`) for the gateway and the AutoCAD plugin. When set, no log, call record, journal or report is deleted automatically: retention pruning, diagnostic and legacy `debug.log` compaction and report retention are skipped, and the diagnostic log rolls to a timestamped archive instead of replacing its single backup. Rotation still happens. It never turns on a recorder or changes what is recorded. Startup writes one diagnostic line when it is on. Unset, retention is unchanged.
- Bound the generated view captures in `%LOCALAPPDATA%\Bimwright\dwg-mcp\captures\` like rvt-mcp: after each capture written by `dwg_capture_view_image`, `dwg_inspect_view_region` or `dwg_restore_view`, generated `dwg-capture-…` images older than 30 days are deleted, then the oldest until the rest fits 200 MB. The capture just written, files you named, subfolders and other files are never deleted, and `BIMWRIGHT_KEEP_ALL_LOGS` keeps every capture.
- Fix the Setup installer keeping plug-ins from an earlier release in the bundle. A year already in `Bimwright.Dwg.bundle` but not selected in this run is now replaced from the package, or removed with a warning when the package does not ship it, so every plug-in matches the installed server. `-WhatIf` previews the replace/remove actions and `Verified:` covers every year left in the bundle.
- The gateway now sends the MCP client name from `initialize` with each request to the AutoCAD plugin (`client_name`, left out when the client sends no name). The plugin uses it only for the toast title; an older plugin ignores it.

### Drawing edits and scripting

- Add opt-in `atomic=true` to `dwg_batch_execute`. Supported drawing commands run in one outer AutoCAD transaction. A failed step, including a reported per-entity error, rolls back earlier changes and skips later steps. The gateway checks `atomic_batch_version` before dispatch. The default remains `atomic=false`.
- Add `dwg_attach_image` (issue #6). Link a local PNG, JPG, TIFF or BMP with an exact insertion point and width, optional height, rotation, layer and send-to-back. The image, definition, layer and draw order are written in one transaction. An existing definition is reused when its saved or resolved image path matches. Mapped network drives are refused.
- Add `result_contract=task_v1` to `dwg_send_code`. Scripts return `McpTaskResult.Pass(value)` or `McpTaskResult.Fail(code, message, details)`. The result includes `_task.status` (`passed`, `failed` or `not_reported`). The gateway checks `script_task_contract_version` before dispatch. Calls without `task_v1` keep their legacy behavior.
- Add optional `usage_context=project|test|unknown` to `dwg_send_code`. The gateway records it only when call logging is enabled. Compiler diagnostics now include an `excerpt` (issue #4) of up to two lines on either side of the error, a column marker and a 200-character cap per line.
- `dwg_send_code` text results follow the family response limits, as in rvt-mcp: warning at 64 KiB, strong warning at 256 KiB, and above 1 MiB the result is saved to a local `output_artifact` with a compact receipt. Before, they used the 80 MiB budget kept for inline images, so a script could return up to the plug-in's 10 MiB cutoff inline. Explicitly configured response thresholds still apply. Its receipt, and the plug-in's receipt for a result above 10 MiB, now carry `mutation_applied: null`; the gateway receipt also lists the stored result's key names in `schema`.
- `dwg_send_code` leaves out a loaded DLL whose metadata Roslyn cannot read and lists it in `skipped_references` (rvt-mcp #38). Before, one such add-in failed every compile with CS0009.
- Fix `dwg_save_drawing` with `confirm=true` and no `output_path` failing with `eFilerError` on a drawing opened from disk. The active file is now saved in place through a temporary file, and AutoCAD keeps its `.bak` backup.
- Return `ACAD_BUSY` or `QUEUE_FULL` when host admission rejects a request before it starts.
- An older plugin is refused before anything is sent: `atomic=true` returns `ATOMIC_BATCH_UNSUPPORTED` and `result_contract=task_v1` returns `SCRIPT_TASK_CONTRACT_UNSUPPORTED`. An atomic batch with a command outside the supported drawing reads and edits returns `ATOMIC_UNSUPPORTED_COMMANDS` before any step runs. Under `task_v1`, a script that does not return `McpTaskResult.Pass` or `McpTaskResult.Fail` gets `TASK_RESULT_REQUIRED`.

### Reports, workflows and localization

- Add `dwg_report_task_result` and the `MCPREPORTS` window. Entity links can activate another drawing that is already open. Reports support clickable `dwg:` entity links for selection and zoom. The AutoCAD toast can open the report. Successful write responses can include a `_report` reminder when reporting is enabled in the tool catalog.
- Expose the MCP prompts `dwg_translate_text` and `dwg_review_large_drawing`. Translation requires review before writeback. Large-drawing review uses WCS bounds and band clustering. Read-only sessions omit writeback and image capture.
- Check for stable releases in the background at most once per 24 hours and show an optional notice in AutoCAD. Settings can disable the notice. The notice links to release information.
- Add opt-in SQLite history for supported committed drawing edits. `dwg_record_change` records the goal and reason, `dwg_get_change_records` queries saved records, and `dwg_survey_change_impact` inspects supplied handles for context. Reports accept optional `call_ids` and `dwg_get_report_history` reads saved provenance even with AutoCAD closed.
- Add English, Vietnamese and Simplified Chinese catalogs for the plugin UI. English is the default. Language changes in Settings take effect after restarting AutoCAD.
- `dwg_report_task_result` saves each report as a local file under `%LOCALAPPDATA%\Bimwright\dwg-mcp\reports` and never changes a drawing. Links that do not resolve come back in `links.unresolved`. Sending the same `task_id` again from the same gateway session replaces the report. Reports older than `reportRetentionDays` in `settings.json` (1 to 3650, default 30) are deleted when AutoCAD starts.
- Drawing history capture is off by default. Set `BIMWRIGHT_DWG_ENABLE_CHANGE_HISTORY=true` on the gateway to turn it on; `--read-only` never captures, and `dwg_record_change` returns `HISTORY_DISABLED` while it is off. Each drawing's history is stored in `%LOCALAPPDATA%\Bimwright\dwg-mcp\history\<drawing_key>.db`.
- The release check is on by default and contacts `api.github.com`. Turning off **Check for new dwg-mcp releases** in Settings (`releaseNotificationsEnabled` in `settings.json`) stops the lookup as well as the notice.

### Toast

Update the gateway and plugins together to see the agent name; an older gateway leaves it out.

- The card title names the agent of the latest call from its MCP client name: `dwg-mcp 2027 · Claude` (Claude, Codex, Cline, Cursor, Windsurf, Antigravity, Gemini, Copilot, VS Code; any other client shows its own name, cleaned and capped at 20 characters). The gateway sends the name with each call (`client_name`); it is display text only.
- The AutoCAD process ID (`· PID 12345`) fades in when you point at the card and fades out when you leave, with or without branding. It no longer shows all the time.
- **Pause for today**: a button at the foot of the expanded card, and a switch in `MCPSETTINGS` → Toast, hide every card (errors included) in every AutoCAD on this computer until local midnight. Pressed on the card, the card stays open and the button turns into **Resume**, so a mis-click is undone at once. The choice is saved as the local date in `toastSnoozedDate`. Turn the switch off, or run `MCPTOAST`, to show cards again now; turning toasts on from `MCPTOAST` or Settings also ends the pause. While paused (or disabled), `dwg_report_task_result` returns `toast: "disabled"` (otherwise `"shown"`).

### Large drawings and open documents

- `dwg_list_blocks` reports direct and nested references and unused definitions (issue #4). `dwg_get_drawing_profile` can page unused block definitions and collect opt-in DBText/MText counts, a height histogram and bounded samples. Profile pages preserve coverage and continuation under the response budget.
- `dwg_list_layers(include_counts=true)` adds opt-in entity counts (issue #4). Type filters normalize `AcDb` aliases, and zero-match count and select-by-type results can suggest types present in the requested space. Use `dwg_query_entities` for selection by WCS bounding box.
- Add `dwg_list_open_documents` and standalone `dwg_activate_document` (issue #4). Verify the new drawing with `dwg_switch_target` before writing.
- Add read-only `dwg_cluster_bands` (issue #4) for X/Y band clustering with gap, WCS bounding-box, space and type filters, optional plain-text samples and cursor pagination. Entities without usable extents are counted separately.
- The catalog exposes 54 tools by default and 78 with `--toolsets all`. Read-only mode exposes 23 by default and 29 with all toolsets.

## 2.1.2 — 2026-11-01

- Add optional JSON `data` and `compile_only` to `dwg_send_code`, with structured compiler diagnostics and runtime source locations. Enhanced calls verify plugin support before dispatch and are refused inside batches/baked tools; code-only calls remain compatible.
- Keep script input values out of session History and call logs; History retains only input length and SHA-256.
- Fix issue #5 C# scripting on modern AutoCAD hosts that load an older Roslyn compiler: isolate the matching scripting/compiler set while sharing Autodesk types and retaining main-thread execution.
- Initialize leader MText before setting its location; use no-content leaders for omitted text and avoid text-only getters when describing non-text leaders.
- Require the scripting engine in plugin payloads and add a process-level compiler-conflict regression plus non-text leader readback coverage.
- Upgrade the gateway and AutoCAD plugins together to use the new script inputs. `modules` and `task_v1` result contracts are not part of this release.

## 2.1.1 — 2026-10-30

### Distribution and upgrading

- Ship Setup payloads for all six AutoCAD years, 2022–2027, with an exact file inventory and SHA-256 sidecar. Source, gateway and plugins are tied to the release commit.
- Publish the server-only `Bimwright.Dwg.Server` NuGet tool (requires .NET 8) alongside the Setup ZIP. AutoCAD plugins still come from Setup.
- Ship the Claude Desktop MCPB with the current 69-tool catalog and an exact SHA-256 pin to the Setup gateway. It does not install the gateway/plugins or fall back to another executable.
- Upgrade gateway and plugins together. Writes require verified PID/process and drawing binding; `--target` alone selects reads only. Existing settings and personal data are preserved by the installer.

### Rewrite height receipts

- Report `final_text_height` from the resulting `new_handle` entity after Unicode normalization and final scale, as read inside a successful rewrite transaction; unavailable values are null. Style-only receipts describe the anchor, and block-definition heights use local definition units.

### Explicit-source text reads

- Extend `dwg_get_selected_texts` with mutually exclusive handles/bbox sources and model/layout scope, without manual selection. Keep the original two-parameter selection/writeback path unchanged. Complete bounded sources are clustered before whole-cluster paging; cursors bind the text source, grouping and last delivered cluster ordinal.
- Mark source results read-only and not ready for writeback, using opaque cluster keys. Source reads leave existing manual-selection rewrite groups unchanged; per-entity translation can use `includeEntities=true` with `dwg_update_texts`, while cluster rewrite still requires a manual-selection read. Incomplete sources emit coverage without clusters or continuation; oversized sources must be narrowed.
- Bound final cluster pages to 16 KiB by default (4–64 KiB), preserve whole clusters, and refuse enhanced text reads in batch/baked dispatch before execution. `TEXT_FEATURE_UNSUPPORTED` rejects older-plugin selection data that did not honor the source. Tool counts remain unchanged.

### Spatial and paged entity reads

- Extend existing query/count tools with WCS 3D extents filtering and explicit model/layout scope. Opt-in query pages project allowlisted fields, retain mandatory handles and bind signed continuations to the document/revision, filters, fields and last delivered numeric handle. Incomplete matching coverage reports observed counts and disables continuation.
- Keep legacy query fields, geometry output, enumeration order and default/clamped limits; append new options without adding a tool. Legacy query/count/select calls without spatial or paging options now also accept the aliases `TEXT` -> `DBText`, `INSERT` -> `BlockReference`, and `LWPOLYLINE` -> `Polyline`; managed-name matching remains available. Extended query/count are direct calls, refused by gateway and plugin whole-batch preflight; select handle-list contracts remain unchanged.

- Refuse extended reads from older plugins with `QUERY_FEATURE_UNSUPPORTED` and discard legacy-shaped data that could ignore spatial/paging options. Original-parameter query/count calls remain available.
- Refuse the exact uppercase `POLYLINE` DXF token before query/count/select scans, including empty drawings. Use `Polyline`/`LWPOLYLINE` for lightweight polylines or explicit `Polyline2d`/`Polyline3d` managed types; existing managed-name spellings remain available.

### Drawing profile

- Add optional `space="all"` (unchanged default), `model` or one named layout. Model query/count/profile snapshots ignore viewport-only changes; all/layout profiles and layout queries retain those invalidations. Snapshots bind scope, model-only profiles avoid layout reads, and scoped replies from older plugins are refused with `PROFILE_SCOPE_UNSUPPORTED` instead of accepting ignored scope.
- Add read-only `dwg_get_drawing_profile` to default `query`: scan top-level entities in model space and every layout, count exact runtime types, layers and spaces, and keep observed/incomplete counts distinct from complete totals. Block references count once; block definitions and xref contents are not expanded.
- Start with `section="summary"`, then follow `output.next_calls` for `types`, `layers` or `spaces`. Every page rescans the drawing; continuation requires its `expected_snapshot` and refuses changes with `PROFILE_CHANGED`. `max_output_bytes` defaults to 16384 (4096–65536) and caps the final MCP tool result together with the global response budget. No cache or full-entity dump is introduced.

### Response budgets

- Measure final MCP tool results as serialized UTF-8, including escaping, metadata and image blocks. Configurable warning thresholds and a byte budget default to 80 MiB to preserve existing 8 MiB inline captures.
- Compact oversized output after a single invocation, preserving reported failure/partial/truncation facts and bounded effect evidence. Writes retain outcome-inspection guidance without replay; reads receive narrowing guidance. No output spill or automatic retry is performed.

### Tool argument diagnostics

- Check required top-level argument keys before SDK binding. Missing keys return `INVALID_ARGUMENT` with case-sensitive name suggestions and key-only diagnostics, without invoking the tool or AutoCAD. Rejection logs remain opt-in and exclude argument values.
- Warn about ignored extra keys with `_ignored_arguments` while running the tool once. Preserve SDK value coercion, tool errors and image content; schemas that explicitly allow additional properties keep accepting them without warnings.

### Instance and drawing targeting

- Publish per-instance `acad-<year>-<PID>.json` discovery with process start identity, retaining legacy year aliases. List and select by PID/target ID; refuse ambiguous automatic/year selection.
- Keep one binding for every host tool in a gateway, including health, catalog and send-code. Pin calls before asynchronous work, check binding generation immediately before transport writes, and never route to another instance after process loss or PID reuse. Concurrent or failed verification cannot replace a newer or previously valid binding.
- `dwg_switch_target` verifies authenticated host and drawing identity by default. Changing an existing instance binding requires an explicit `pid:`/`id:` selector; leaving a live confirmed target also requires `rebind=true`. Initial/`verify=false` bindings allow reads only; reselecting the same process without verification retains its previous expected drawing lifetime ID unless `rebind=true` resets it or an explicit `expected_document_id` replaces it. Confirming a different drawing requires a matching explicit `expected_document_id` or `rebind=true`. Validate the document lifetime on the AutoCAD UI thread under its lock before handlers, including batch/baked/send-code. Opening itself requires only a confirmed instance and never saves/closes drawings.
- Classify target switching as a routing write: exclude `dwg_switch_target` from read-only catalogs and refuse direct calls before changing the binding or contacting the host. Read-only startup selects `--target pid:<PID>`/`id:acad-<year>-<PID>`; target-loss recovery lists available targets and asks for a gateway restart with an explicit selector. No fallback instance is selected.
- Include process and drawing identities in routing recovery errors. Retry guidance uses the current verified process identity; lost or reused PID information is marked historical and requires review before reselection.
- Update gateway and plugin together for writes. Old plugins cannot satisfy target verification; new plugins refuse unguarded writes from old gateways. `--target` selects the initial instance and does not authorize writes. See the routing workflow in [README](README.md).

### send_code

- Mark AutoCAD 2025–2027 plugins as dynamically loaded so builds include Roslyn scripting and its runtime dependencies alongside the plugin DLL.
- Reject incomplete repo, Setup and installed plugin payloads, including missing runtime libraries declared by modern plugins' dependency manifests. Ship the shared validator with Setup and check dependency copying without AutoCAD in both PowerShell CI jobs.
- Report failed C# execution inside a batch as a failed item with `partial_failure=true`, preserving stdout and detailed compile/runtime errors while continuing subsequent commands.

### Drawing session tools

- Add `dwg_list_recent_drawings` and `dwg_open_drawing` on default `meta`, usable without an active drawing. Recent reads the connected product's HKCU MRU list using the Autodesk-reported registry root, returns up to 50 DWGs with existence/pinned metadata, and supports a case-insensitive filename filter before the limit. Ask the user to choose before opening.
- Open uses `DocumentCollectionExtension.Open` on the main thread in application context without a document lock. Requires an absolute drive/UNC DWG path and idle multi-document mode; optionally requests file read-only access and preserves the previous active drawing. Reuses already-open drawings, refuses access-mode mismatches, and never calls Save/Close or overwrites files. Native dialogs remain user-handled; response wait defaults to 600 seconds (1–900), and a timeout does not cancel running host work.
- Keep recent available in gateway read-only mode; exclude/refuse open even when file `read_only=true`. Refuse session commands during batch preflight before earlier drawing mutations; document/baked contexts cannot execute them. No-document errors now guide agents to recent → choose → open.
- Release counts are 45 default / 69 all-enabled / 17 default read-only / 23 all-enabled read-only. Existing production-handler tests with explicit Autodesk doubles, MRU/path/timeout regressions and stdio discovery/permission checks are retained. See [drawing session tools](README.md#drawing-session-tools).

### Bounded logs and transport lifecycle

- Call-log segments rotate before the next UTF-8 record would exceed 5 MiB; each generated group keeps at most 100 MiB for 30 days, and startup applies retention even when recording is off. Diagnostics use a bounded background writer (10 MiB active file plus one backup) with repeated messages summarized. Maintenance only touches known generated logs.
- Local transport limits: requests up to 16 MiB, responses up to 32 MiB, eight concurrent gateway calls, eight TCP clients and 16 queued AutoCAD API requests. Idle/incomplete input and blocked writes have 30-second deadlines, separate from host execution and the `dwg_open_drawing` wait.
- Stop closes the endpoint and connected clients and skips queued work that has not started; the pipe endpoint is reserved before readiness is published, and a failed Start rolls back. A running operation can still complete after a timeout or disconnect, so inspect the outcome before retrying a write. See [README](README.md).

### CI

- Fix installer matrix shell selection by resolving it through job defaults; Windows PowerShell and PowerShell 7 remain separate jobs.
- Run the server tests on Windows, like the rest of the family. The gateway only runs beside AutoCAD; on the Linux runner, repeated `Process.StartTime` reads of one process differed by microseconds, breaking the exact process-identity checks, and file-lock, junction and pipe tests need Windows. `WindowsFact` tests, previously skipped, now run in CI.
- Make the plugin dependency test independent of earlier builds (it runs `PrepareForBuild` with an isolated intermediate directory) so it passes on a fresh checkout, and run `upgrade.Tests.ps1` in the installer matrix. Installer test scripts exit 0 explicitly when every case passes: GitHub's PowerShell steps otherwise return the exit code of the last native command, which some cases intentionally fail.
- Run main-thread executor tests on dedicated workers so ThreadPool contention in parallel CI does not consume their five-second host-pump deadline.
- Start toast cleanup checks with real animation clocks attached synchronously, avoiding a race to observe a short animation through hover timers and render frames; keep the separate motion checks and post-close cleanup assertions.
- Create the output-artifact junction fixture with `cmd /c mklink`, as the log tests do, instead of starting PowerShell within its five-second setup deadline.
- Isolate the output-artifact storage test collection from parallel suites so its real background-maintenance and file-mutex timing checks retain their original deadlines without competing for ThreadPool workers.
- Add a public-tree CI check with positive/negative path fixtures. Move internal release checklists and WPF harness notes out of the public product tree.

### Setup integrity

- Write a SHA-256 sidecar next to each Setup ZIP and align the Autodesk bundle template version with the gateway. Product documentation points to each package's manifest for included AutoCAD years and its release notes for host validation coverage.

### Plugin builds

- All six AutoCAD shells (2022–2027) compile against Autodesk's `AutoCAD.NET` reference packages from nuget.org (24.1.51000, 24.2.0, 24.3.0, 25.0.1, 25.1.0, 26.0.0) instead of a local AutoCAD install, so the Setup ZIP and CI build every year. The packages are compile-time only; no Autodesk DLL is copied into the plugin output or the ZIP. A build does not verify the plugin in a running AutoCAD of that year.
- `package-client-setup.ps1` fails when a plugin year does not build instead of skipping it with a warning, and the CI plugin matrix no longer skips years without a local AutoCAD.

### Documentation

- Document exact read-only permission rules in all four README languages and check them against tool annotations. Correct capture/navigation tools that write image files being described as available in read-only mode.
- Add the security policy and agent install-guide markers. Expand send-code guidance with active-document requirements, transaction/undo limits, default namespaces and the current output truncation limitation.

### Health runtime and release checks

- Add one read-only `dwg_health` tool to query (including read-only mode): host/document state without requiring or locking a drawing, plus loaded server/plugin version/build/alignment. No target preserves gateway identity; legacy plugins remain explicitly unverified. A busy UI retains identity while marking document state unavailable. Authentication precedes health dispatch; health bypasses drawing locks, operation toasts and drawing batches.
- Optional `check_updates=true` compares both components with one official stable release/tag revision using a shared five-second budget and bounded metadata; routine calls remain offline. State-specific notifications distinguish new releases, revision review, missing identity, failed external lookup and newer local versions. Preserve protected components and obtain unobserved identities separately. Only a permitted `prepare_update` proposal contains installation steps and needs authorization; health never downloads packages, installs, edits client configs, saves/closes drawings or restarts processes.
- Full informational version in initialize, per-process health tool metadata in tools/list, and `client_verification` support same-connection reconnect checks. Loaded assembly/MVID and capture-time disk SHA-256 have separate evidence limits; neither alignment nor revision equality proves artifact bytes, compatibility or publisher trust. The server cannot verify client cache refresh.
- Development tool counts become 42 default / 66 all-enabled / 22 all-enabled read-only. Existing tools keep their parameters; health combines version/update checking in one endpoint. Add host-free protocol/runtime/release regression tests and agent/README guidance. AutoCAD 2024 and 2027 plugin builds verified; installed-host health acceptance is pending.

### Runtime settings and privacy

- Add `--enable-send-code` / `--disable-send-code` (default enabled) and `--enable-call-log` / `--disable-call-log` (default disabled), with JSON/env overrides and JSON → env → CLI precedence. Read-only still removes send_code; the server gate also refuses code-containing batches before dispatch and cannot be overridden by `MCPENABLECODE`.
- Call-log and legacy call-journal writers no longer create directories/files while disabled. Opted-in logs redact before persistence; code fields contain only length + UTF-8 SHA-256, including nested batch inputs. Code-related error text is omitted to avoid source echoes. Existing logs are preserved; no body cache/journal is added. ToolBaker adaptive usage and diagnostic logs are separate.
- Correct the CLI help's default toolset list (`query,modify,meta,view`) and document the paired switches in all README languages.

### Toast

- **History click-through** — clicking the card body opens/focuses a modeless History window and dismisses the card, like rvt-mcp. `MCPHISTORY` opens the same window. Search, Success/Failed and Read/Write filters, duration and a compact detail panel cover plugin-processed calls even when toasts are off. History keeps only the latest 1,000 outcomes in memory; no raw inputs/code bodies/JSON results or persistent history files are added.
- **Script failures count as Failed** — an inner `send_code` result with `ok:false` no longer increments Success merely because the transport envelope succeeded. The card, red failure accent and History agree.
- **Branding save feedback** — a failed settings save is shown under the branding switch while the chosen value remains active in the current session.
- **Server version identity** — the MCP initialize version is derived from the server assembly rather than a separate hard-coded version.

- **Toast card layout** — synced with rvt-mcp. The title names the gateway and AutoCAD year (`dwg-mcp 2024`), replacing the footer label and the `DWG-MCP -` prefix. The next line names the latest tool, and the Success · Failed · Capture counts spread evenly across the card, each number sized and aligned with its label.
- **Capture thumbnail** — the latest capture shows on the card in one fixed frame with the image centred on both axes, so the card keeps its size between captures of different shapes. It stays at least 5 seconds: a later result without an image clears it only after that, and back-to-back captures switch to the newest one every 5 seconds. The preview does not change while the pointer is on the card. Click the thumbnail to open the image (the card then closes); a click elsewhere on the card opens History and dismisses it.
- **Toast motion** — counters roll like an odometer: only the digits that change move, a new value continues the roll instead of restarting it, and a number that gains a digit widens gradually. The thumbnail frame opens with the card growing around it, cross-fades to the next capture, and fades out before the card closes up. All of it follows Windows' animation setting: with **Animation effects** off, everything changes at once.
- **Plugin version stamping** — all six AutoCAD plugin shells carry `<Version>`, so the add-in DLLs report the release version instead of `1.0.0` and server/add-in pairing checks can match them (rvt-mcp / ipt-mcp parity).
- **Installer wires Claude Code on Windows PowerShell 5.1** — client CLI calls (`claude`, `codex`, `grok`) no longer run under `$ErrorActionPreference = 'Stop'`, so a harmless stderr line such as `No MCP server named "dwg-mcp" in local scope` on a fresh machine no longer fails the wiring (it was reported as `claude: failed` while the install exited 0).
- **Settings file is never clobbered** — if `settings.json` has content that is not a JSON object, saving a toast setting now leaves the file untouched and returns failure instead of replacing it with a fresh object (rvt-mcp / ipt-mcp parity).
- **Show branding persists** — the Settings choice is saved as `showBranding` in `%LOCALAPPDATA%\Bimwright\dwg-mcp\settings.json` and restored at the next AutoCAD launch (rvt-mcp parity). It was session-only before.
- **WPF toast regression harness** — `tests/Bimwright.Dwg.Toast.Tests` runs the production toast window and manager on a real WPF dispatcher without AutoCAD (`dotnet run --project tests/Bimwright.Dwg.Toast.Tests`; `-- --demo` opens an interactive preview). It covers the card layout, odometer rolling, thumbnail centring, open / cross-fade / close, hover branding and the manager lifecycle.

### Setup

- **Data folder moved to `%LOCALAPPDATA%\Bimwright\dwg-mcp\`** — all per-user state (config, discovery, logs, captures, ToolBaker data, fonts cache) and the server (`server\current\dwg-mcp.exe`) now live under the shared bimwright family root. The installer moves an existing `%LOCALAPPDATA%\Bimwright\Dwg\` once, byte-identical (AutoCAD and MCP clients using dwg-mcp must be closed), repoints known client entries to the new `server\current` path, restores the old folder if the install fails, and stops when both folders exist. Server and add-ins must come from the same release.

### Fixed

- **Toast and History no longer drop calls with structured results** — a `send_code` script returning an object or array, or any tool result whose display field had an unexpected JSON type, threw `Cannot cast Newtonsoft.Json.Linq.JObject to Newtonsoft.Json.Linq.JToken` in `McpToastNotifier.OnCompleted`, so that call was missing from the toast and History. Scalar script results are still shown; other values use the generic completion text.
- **`-Years` and `-Client` lists work under `powershell -File`** — `install.ps1 -Years 2024,2025` arrived as one string and failed with "20242025 … greater than the maximum allowed range of 2027"; `-Client cursor,claude` failed the client name check. Comma or space lists are now split and validated the same way for `-File` and in-session calls.
- **`dwg_set_system_variable` accepts values again** — the `value` argument was declared as a Newtonsoft `JToken`, which the MCP SDK's System.Text.Json binder cannot create, so every call failed before reaching AutoCAD (since 1.0.0). Its published schema also required an array. `value` now binds any JSON number or string, the schema no longer restricts it to arrays, and the plugin wire format is unchanged.

## 2.0.1 — 2026-09-28

### Setup

- Installer rewritten for rvt-mcp parity: detects installed AutoCAD 2022–2027 years (a year counts when its `acad.exe` exists), requires AutoCAD closed, stages with per-file rollback on error, sweeps duplicate bundles with the same ProductCode, and blocks on a machine-wide `%ProgramData%` copy.
- The server installs at the fixed path `%LOCALAPPDATA%\Bimwright\Dwg\server\current\dwg-mcp.exe`, is smoke-checked with `--help`, and the run seeds `%LOCALAPPDATA%\Bimwright\Dwg\dwgmcp.config.json` with `toolsets=["all"]` (an existing `toolsets` key is kept). `-PruneOldServers` removes legacy versioned copies.
- The installer wires every detected MCP client by default (`-Client <names>` limits it, `-Client none` skips it): minimal JSONC-safe text edits with `<config>.bak` backup, repointing of old versioned server paths, and legacy `bimwright-dwg*` entries reported, never replaced.
- `uninstall-all.ps1` removes the bundle, the legacy global tool, server copies, discovery files and the spill cache while keeping settings, config, logs and captures; `-Purge` removes those too (`-KeepLogs` keeps logs). Client configs are never touched.
- `package-client-setup.ps1` refuses a dirty working tree unless `-AllowDirty` (recorded as `dirty` in `manifest.json`), ships `uninstall.ps1`/`uninstall-all.ps1`/`README.md`, and records SHA-256 + bytes for every file.
- Server: `--help` prints usage and exits; `DwgMcpConfig` defaults to `%LOCALAPPDATA%\Bimwright\Dwg\dwgmcp.config.json` when no `--config` is passed.

### Visual reading

- `dwg_capture_view_image` now returns an inline MCP image alongside the existing JSON envelope, with hash verification and an 8 MiB inline limit. Clients must accept multiple content blocks. Image-delivery failures preserve successful capture metadata and set MCP `isError`.
- Add default-on `dwg_inspect_view_region` and `dwg_restore_view`: navigate by a normalized rectangle on a source image, capture fresh detail with parent linkage, and return to an earlier camera. No coordinate dump or known entity handle is required.
- Keep bounded capture history (64 entries, 30 minutes) and reject stale/unsupported sources before zoom. Initial mapping is limited to one unrotated, top-down, orthographic model-space viewport; native image aspect checks and camera readback guard the operation. Failed navigation attempts restore the previous camera when context permits.
- These view tools remain available under `--read-only`, change the visible camera and write image files. Installed-host image/mapping acceptance remains pending; see [visual reading contract](docs/design/2026-09-24-visual-reading-loop.md).

### Fixed

- Reject `#load` before any `send_code` execution and disable external source resolution; loaded scripts can no longer bypass the synchronous syntax check.
- Sanitize LISP inspection file-read errors using the shared error sanitizer.
- Avoid quadratic SHELL matching on blank lines; bound regex matching with a timeout and report timed-out scans as incomplete/dangerous.
- Reject `run_lisp` during batch preflight before any item executes; direct execution is also blocked (see breaking change below).
- Detect bare AutoCAD SHELL commands and literal command forms in LISP inspection; report `execution_authorized=false`, `safety_assured=false` and scanner limitations even for `clean` findings.
- Remove the LISP wrapper/queued-command/result-file executor, eliminating its untrusted-load, early-result and timeout cleanup paths. This closes those paths by disabling execution, not by claiming a working sandbox or repaired asynchronous executor.
- Keep LISP severity detection active after the 200-finding display cap; refuse sources over 2,000,000 characters, including oversized files read with a bounded buffer.
- Reject `async`/`await` before executing `send_code` snippets, preserving the synchronous document-lock contract. Callers must not offload AutoCAD API work to other threads.
- Reject AutoCAD/COM return values before JSON property traversal, including values nested in DTOs or collections; preserve JSON-safe DTOs and stdout.
- Sanitize nested C# errors and keep LISP refusal messages free of input content. Add behavioral regression tests using the actual handlers with explicit AutoCAD test doubles.

### Changed (breaking)

- **LISP execution is blocked.** `dwg_run_lisp` retains its name/parameters for compatibility but refuses every input locally with `lisp_execution_blocked`, without file access or plugin dispatch. The plugin independently refuses `run_lisp` before document locking, including calls from older servers. No scanner verdict, `MCPENABLECODE`, input override, batch or ToolBaker authorizes it. There is no isolated executor or approved-script trust mechanism in this build. Both server and plugin need updating/restarting; previously installed binaries are unchanged. C# `send_code` remains full-trust and must not be used to bypass LISP refusal.
- `dwg_send_code` is now always-on like `revit_send_code_to_revit`: it ships on the default surface via the `meta` toolset and no longer needs `--enable-send-code` / `BIMWRIGHT_DWG_ENABLE_SEND_CODE` / `MCPENABLECODE` opt-in. The `code` toolset name remains as an explicit opt-in alias; `--read-only` still strips it.
- `MCPDISABLECODE` is now a per-session kill-switch in AutoCAD (enabled by default when the listener starts); `MCPENABLECODE` re-enables.
- `send_code` now runs its Roslyn script inline on the document-lock thread instead of a dedicated worker thread — `Document.LockDocument()` is thread-affine, so worker-thread execution could not write to the database (`eLockViolation`). The 30s limit is now cooperative cancellation; there is no abort fallback.
- `send_code` responses now carry a `result` field with the script's return value (`return <expr>;` or a trailing expression), alongside the existing `stdout` capture.

### Added

- `dwg_run_lisp` (`run_lisp`) — compatibility refusal only. Registered via `meta`, denied to ToolBaker and stripped by `--read-only`. With the visual-reading additions, the default registered surface is 41 tools, including this non-executing endpoint.
- `dwg_inspect_lisp` — static safety scan of `.lsp` files or inline AutoLISP (server-side, no AutoCAD needed; lives in `query` so it survives `--read-only`). Flags process exec, dangerous COM progIds, persistence vectors (`acaddoc.lsp`, registry writes), destructive file ops, staged `(load …)`, and obfuscation; returns `verdict` clean/caution/dangerous + findings.
- `dwg_inspect_lisp` is analysis only: `clean` means no known pattern matched, never authorization or a malware-free certificate. Static inspection cannot establish arbitrary code safety.
- **Activity toast and Settings (plugin)** — one card replaces the stack of four. It counts succeeded, failed and captured commands for the current card. The latest result is the counter tooltip. Clicking the card opens an allowlisted capture from that result, then closes the card; the close button only closes it. The footer shows the AutoCAD year, and the left edge is a vertical gradient. Idle is 10/20/30/60 seconds (default 20). Hover restarts the full interval. A minimized or modal AutoCAD frame parks the card instead of replaying each result. `MCPTOAST` and Settings share one on/off switch and show a confirmation card. `MCPSETTINGS` opens a modeless window (General, Toast, Tools, About) through AutoCAD's modeless-window API. Show branding is session-only and off by default. The server sends `set_tool_catalog` once per AutoCAD session; the Tools tab lists that catalog. `enableToast` and `toastIdleSeconds` persist in `%LOCALAPPDATA%\Bimwright\Dwg\settings.json`. `BIMWRIGHT_ENABLE_TOAST` still wins at the next launch while set.

## 1.0.0 — 2026-08-28

First GitHub Release. Client setup ZIP: `DwgMcp.Setup-v1.0.0-win-x64.zip` (self-contained `dwg-mcp.exe`). **Plugin years in this ZIP** are those that compiled on the release machine (AutoCAD **2024** and **2027**). Source still supports 2022–2027; other years need a local AutoCAD SDK build.

### Added

- `dwg_capture_view_image` — render the current view to an image.
- Japanese and Simplified Chinese README mirrors.

### Changed

- Public tool counts aligned in docs; P&ID toolset removed from the public surface.
- README locale parity (badges, read-only capture wording, family cross-links).

### Fixed

- Named-pipe discovery: nullable `Port`, stop the fake pipe server on dispose, and sequential connect retries so Linux CI does not flake (PR #2).
- CI accepts Unix absolute paths and refreshes the tools snapshot.

## 1.0.0-dev — 2026-05-25

Breaking changes:

- MCP tools now use the `dwg_` prefix. For example, `get_selected_texts` is now `dwg_get_selected_texts`, and `send_code` is now `dwg_send_code`.
- Server startup now supports toolset filtering with `--toolsets`, `--read-only`, and 4-digit AutoCAD target routing.

Added:

- AutoCAD 2022, 2023, 2025, 2026, and 2027 shell projects, with 2024 remaining the default local solution shell.
- Discovery v2 through `%LOCALAPPDATA%\Bimwright\Dwg\acad-YYYY.json`, plus legacy `portAcad24.txt` fallback for AutoCAD 2024.
- Target routing tools: `dwg_list_available_targets`, `dwg_get_current_target`, and `dwg_switch_target`.
- Optional ToolBaker toolset backed by server-owned SQLite storage.
- `dwg_batch_execute` and `dwg_create_bake_issue_draft` for meta and ToolBaker workflows.
- General CAD foundation tools: `dwg_get_drawing_info`, `dwg_get_entity_properties`, `dwg_list_layers`, `dwg_create_layer`, `dwg_create_line`, `dwg_create_circle`, and `dwg_change_layer`.
- AutoCAD API execution serialization through `DwgApiExecutor`.
- Command schema validation, response-size guardrails, batch execution preflight, and error/secret sanitization.
- Discovery v2 now writes `acad_year` and stable `pipe_name` fields; server still reads transitional `target`/`version` fields.
- Baked source redaction, `usage_events` storage, and minimal Memory/Logging support for ToolBaker pattern detection.
- Manual scratch-DWG smoke checklist for the CAD foundation tools, including active-document and hex-handle expectations.
- Plan 2 core CAD expansion tools: model-space query/count/select by layer/type, create point/polyline/rectangle/arc/ellipse, move/rotate/scale/copy/erase, change color, and offset curve entities.
- Plan 3 annotation, block, and dimension expansion tools: create text/mtext/leader/table; list blocks, insert block, get/set block attributes, and explode block; create linear/aligned/radial/diameter dimensions.
- Explicit rotation angle (degrees) and projected measurement distance validation along the rotation axis for linear dimensions.
- Split block toolset registration into read-only BlockTools and write-capable BlockWriteTools, allowing safe block inspection in read-only mode.
- Expanded manual smoke checklist for Plan 3 CAD tools (status: manual smoke pending).
- Plan 4 view navigation, guarded DXF export, and drawing variable/save/purge tools: zoom_extents, zoom_window, zoom_to_entity, export_dxf, get_variables, set_system_variable, save_drawing, and purge_drawing.
- Guarded file output policy enforcing absolute paths, matching extensions, overwrite checks, and repository root write protection.
- Deferred export_pdf, export_image, and capture_view from Plan 4 to prioritize stable DXF export and robust path security.
- Expanded manual smoke checklist for Plan 4 CAD tools (status: manual smoke pending).
- Manual smoke checklist covers Plan 2 core CAD operations, Plan 3 CAD operations (pending), Plan 4 drawing operations (pending), and the existing text translation workflow.

Notes:

- Default startup exposes 35 tools. Optional `code`, `toolbaker`, `annotation`, `block`, `dimension`, `export`, and `drawing` toolsets bring the backed MCP surface to 60 tools.
- Plan 2 query expansion is model-space only. `dwg_select_by_layer` and `dwg_select_by_type` return handle lists and do not change AutoCAD pickfirst selection.
- `dwg_send_code` still requires both server opt-in (`--enable-send-code` or `BIMWRIGHT_DWG_ENABLE_SEND_CODE=1`) and AutoCAD-side `MCPENABLECODE`.
- Server/tests can pass without release-building every AutoCAD shell. Shipping a year requires matching Autodesk managed assemblies on the release machine.
- `BIMWRIGHT_DWG_ALLOW_LAN_BIND` / `--allow-lan-bind` is parsed and reserved for a future plugin-side LAN bind transport path. The server emits a stderr warning when the flag is set so the operator is not misled.

Documented deviations from the design spec:

- ToolBaker stays opt-in by toolset selection (`--toolsets query,modify,meta,toolbaker` or `--toolsets all`). The spec listed it as default-on; v1.0 keeps it off to prevent accepted baked tools from running drawing mutations without an explicit opt-in. `--disable-toolbaker` or `BIMWRIGHT_DWG_ENABLE_TOOLBAKER=0` can still suppress it when requested.
- Schema validation uses a Newtonsoft-based `CommandSchema` validator instead of NJsonSchema. Net48 packaging risk drove the substitution; migration to NJsonSchema is planned for v1.1.
- `dwg_batch_execute` runs sub-commands as a logical batch without an AutoCAD undo group. Failed batches commit partial changes; a `TransactionGroup`-equivalent wrapper is a v1.1 candidate after a compile spike.
- ToolBaker baked tools are declarative preset/macro records dispatching existing `IAcadCommand` handlers. Full Roslyn-compiled user code is deferred to a separate release gate.
- `--allow-lan-bind` is parsed but not yet wired to the plugin transport binding. The plugin still listens on loopback only; the option is reserved.
- The `BakeInboxWindow` WPF UI is deferred to v1.1. v1.0 exposes the same workflow through MCP tools (`dwg_list_bake_suggestions`, `dwg_accept_bake_suggestion`, `dwg_dismiss_bake_suggestion`, `dwg_create_bake_issue_draft`).
- `Memory/` and `Logging/` modules ship as minimal scaffolding (session context, journal entries, pattern detector, session log, summary generator). Full audit-grade JSONL + rolling debug log roll-up is planned for v1.1.

## 0.1.0 — 2026-05-03

Initial public release.

- 6 MCP tools: get_selected_texts, translate_and_rewrite, collapse_and_rewrite, update_texts, apply_unicode_style, send_code
- Spatial text clustering (block-aware, Y-rows, X-columns, paragraphs)
- Automatic MText conversion, Unicode style, height scaling
- .NET 8 MCP server (dotnet global tool)
- AutoCAD 2024 plugin (.NET 4.8)
- TCP transport with token auth and PID-verified discovery
- Auto-deploy via ApplicationPlugins .bundle
- GitHub Actions CI (server + plugin)
- 86 unit tests
