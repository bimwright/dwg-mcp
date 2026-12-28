# Safety, Permissions, Scripting, and Health

## Security Model

- **Local-only transport:** Loopback TCP (`127.0.0.1`) for AutoCAD 2022-2024 and loopback Named Pipe for AutoCAD 2025-2027. Do not expose the plugin port to a network.
- **Per-session authentication token:** Generated as 32 CSPRNG bytes (Base64) when the plugin listener starts, stored in current-user-only protected-DACL discovery files, and verified with constant-time comparison on every request.
- **Explicit target and document confirmation:** Writes require a verified PID and confirmed active document (`dwg_switch_target(target="pid:<PID>", verify=true)`). Host responses attach a `_target` receipt with PID, process start, target ID, `acad_year`, and observed drawing lifetime ID/title.
- **Trusted agent assumption:** Only connect `dwg-mcp` to MCP clients you control.

## Permissions and Auto Mode

Every tool except `dwg_send_code` declares explicit `ReadOnly`, `Destructive`, `Idempotent`, and `OpenWorld` hints. A tool that deletes or overwrites existing drawing data is marked destructive even when AutoCAD UNDO can restore the change.

- Full mode (`--toolsets all`): **84 tools**.
- Default read-only mode (`--read-only`): **25 tools**.
- Full read-only mode (`--toolsets all --read-only`): **31 read-only tools** listed below.

Use exact rules for the tools you intend to allow. Avoid broad `mcp__dwg-mcp__*` wildcards because they also permit drawing/file writes and arbitrary C# execution. `dwg_send_code` carries no annotations and is intentionally excluded from this read-only allowlist; any persistent approval must be an explicit user choice in your MCP client.

Zoom tools can change transient UI state. Target switching, view capture, region inspection, and view restore are excluded from read-only mode. `dwg_health` is read-only; its optional `check_updates=true` reaches GitHub.

<!-- read-only-allowlist:start -->
```text
mcp__dwg-mcp__dwg_cluster_bands
mcp__dwg-mcp__dwg_count_entities
mcp__dwg-mcp__dwg_create_bake_issue_draft
mcp__dwg-mcp__dwg_get_block_attributes
mcp__dwg-mcp__dwg_get_change_records
mcp__dwg-mcp__dwg_get_current_target
mcp__dwg-mcp__dwg_get_drawing_info
mcp__dwg-mcp__dwg_get_drawing_profile
mcp__dwg-mcp__dwg_get_entity_properties
mcp__dwg-mcp__dwg_get_report_history
mcp__dwg-mcp__dwg_get_selected_texts
mcp__dwg-mcp__dwg_get_variables
mcp__dwg-mcp__dwg_get_workflow
mcp__dwg-mcp__dwg_health
mcp__dwg-mcp__dwg_inspect_lisp
mcp__dwg-mcp__dwg_list_available_targets
mcp__dwg-mcp__dwg_list_bake_suggestions
mcp__dwg-mcp__dwg_list_baked_tools
mcp__dwg-mcp__dwg_list_blocks
mcp__dwg-mcp__dwg_list_code_modules
mcp__dwg-mcp__dwg_list_layers
mcp__dwg-mcp__dwg_list_open_documents
mcp__dwg-mcp__dwg_list_recent_drawings
mcp__dwg-mcp__dwg_query_entities
mcp__dwg-mcp__dwg_report_task_result
mcp__dwg-mcp__dwg_select_by_layer
mcp__dwg-mcp__dwg_select_by_type
mcp__dwg-mcp__dwg_survey_change_impact
mcp__dwg-mcp__dwg_zoom_extents
mcp__dwg-mcp__dwg_zoom_to_entity
mcp__dwg-mcp__dwg_zoom_window
```
<!-- read-only-allowlist:end -->

## C# Scripting (`dwg_send_code`)

`dwg_send_code` executes inline synchronous Roslyn C# on the AutoCAD main thread under the active document lock with full local access. It is a full-trust escape hatch, not a sandbox.

- **Server toggle:** `--enable-send-code` / `--disable-send-code` (`enableSendCode`, `BIMWRIGHT_DWG_ENABLE_SEND_CODE`). Disabled code is also refused inside batches before any command runs. `--read-only` strips `dwg_send_code`.
- **Host session toggle:** Run `MCPDISABLECODE` in AutoCAD to disable C# execution for the active session, or `MCPENABLECODE` to re-enable (cannot override a disabled server setting).
- **Structured JSON input:** Pass changing values in `data` (up to 512 KiB UTF-8, depth 64, unique keys, finite numbers), exposed as a `Newtonsoft.Json.Linq.JToken` without altering source line numbers:

```json
{"code":"return (double)data[\"width\"] * (double)data[\"height\"];","data":{"width":12.5,"height":4},"compile_only":false}
```

- **`compile_only=true`:** Compiles without executing statements or emitting stdout, returning up to 20 compiler diagnostics (`line`, `column`, `code`, `message`, `severity`).
- **`result_contract="task_v1"`:** Scripts return `McpTaskResult.Pass(value)` or `McpTaskResult.Fail(code, message, details)`. Inspect `ok` and `_task.status`.
- **Constraints:** `async`/`await` and `#load` are rejected before execution; keep AutoCAD API calls on the calling thread; return JSON-safe DTOs (AutoCAD/COM objects are rejected). Compilation stops after 30 seconds, but a running script cannot be cancelled: it keeps AutoCAD's main thread until it returns, so a slow native call (for example `Hatch.EvaluateHatch` on a dense pattern) can leave AutoCAD busy or freeze it. Input `data` values are omitted from call logs and shown only as length/hash metadata in session History.

### Code Modules

Reusable C# helpers are saved with `dwg_save_code_module`, listed with `dwg_list_code_modules` and removed with `dwg_delete_code_module`. They are stored in `%LOCALAPPDATA%\Bimwright\dwg-mcp\modules\modules.json` (atomic file swap; storage that fails integrity validation is refused, never reset) and used with `dwg_send_code(modules=[...])`.

- **Same trust as `dwg_send_code`:** a module is full-trust C#. `dwg_save_code_module` and `dwg_delete_code_module` disappear with `dwg_send_code` (`--disable-send-code`, `--read-only`). `dwg_list_code_modules` only reads local storage and stays available, including under `--read-only`. `MCPDISABLECODE` blocks module scripts in AutoCAD like any other script. Modules never run LISP: `dwg_run_lisp` stays blocked.
- **Save:** the module and its `requires` are compiled on the pinned AutoCAD with `compile_only` (an active drawing is required, nothing runs) before anything is written. Modules hold declarations only (types, delegates, methods); top-level statements, fields, `async`, `#load`, `#r` and `#line` are refused. Source with credential-like values is refused with `SCRIPT_SOURCE_NOT_STORABLE`; pass secrets as `data` at run time.
- **`expected_hash` (optional):** pass the `hash` from `dwg_list_code_modules` to replace or delete only that revision; a mismatch returns `MODULE_CONFLICT` and changes nothing. Without it, save creates or replaces and delete removes the current module. `MODULE_IN_USE` refuses deleting a module another module requires.
- **Limits:** 64 KiB per module, 32 resolved modules, 256 KiB resolved source, dependency depth 16, names `^[a-z][a-z0-9_]{0,63}$`.
- **Run:** the gateway resolves `modules` and their dependencies and sends them with the script; the plug-in checks every revision hash and compiles script and modules together, also with `compile_only`. A plug-in that has not confirmed module support is refused with `SCRIPT_MODULES_UNSUPPORTED` before anything is sent. Errors name `module:<name>` and the module's own line.
- **Logs:** the opt-in call log keeps module names, hashes and the source length and SHA-256, never the source.

### User Skills

`dwg_save_skill` and `dwg_delete_skill` save and remove Markdown workflow skills in `%LOCALAPPDATA%\Bimwright\dwg-mcp\skills\<name>\SKILL.md`. A saved skill is served at once after the bundled skills in MCP `skills/list`, `resources/list` and `dwg_get_workflow`, starting with a notice that it is user-saved guidance that changes no safety rule, and leaves them when deleted. Bundled skills cannot be overwritten or deleted. Limits: 96 KiB per skill, 500-character description, 50 skills. Paths with a symlink, junction or reparse point (also in a parent folder) are refused. Both tools are removed under `--read-only`. Skills are plain text: keep credentials out of them; the opt-in call log keeps the content length and SHA-256 only and masks secret-looking text in the other arguments.

## AutoLISP Refusal and Static Triage

- **`dwg_run_lisp` is always blocked** at both server and plugin regardless of input, scanner verdict, or `MCPENABLECODE`. No LISP wrapper, trusted path, or `SECURELOAD` change occurs. Never bypass a LISP refusal through `dwg_send_code`, batches, or ToolBaker.
- **`dwg_inspect_lisp`** provides local read-only static triage of `.lsp` files or inline LISP without executing code or requiring AutoCAD. Sources over 2,000,000 characters or regex timeouts report incomplete/dangerous. Reports always set `execution_authorized=false` and `safety_assured=false`; `clean` means no known pattern matched, not safe.

### Why AutoLISP Execution Is Blocked While C# Scripting Is Allowed

- **Legacy LISP risk:** Third-party and team-shared `.lsp` scripts circulating in CAD environments have a long history of unreviewed side effects, security risks (including AutoLISP malware and hidden command side effects), and reliance on weakening AutoCAD's `SECURELOAD` / `TRUSTEDPATHS` protections.
- **Execution boundary:** Running AutoLISP from an external gateway relies on asynchronous command-line injection (`SendStringToExecute`), which cannot be wrapped in a single atomic transaction, can hang on hidden prompts or modal dialogs, and lacks cooperative cancellation.
- **Deliberate re-implementation over blind execution:** Rather than running legacy LISP as-is, `dwg-mcp` blocks `dwg_run_lisp` outright, provides `dwg_inspect_lisp` so an agent can inspect legacy `.lsp` logic without executing it, and lets the agent intentionally rebuild the needed workflow with typed MCP tools or controlled, reviewable synchronous C# via `dwg_send_code` (single `Document.LockDocument()` transaction, JSON DTO return, call logging, and explicit `--disable-send-code` / `MCPDISABLECODE` off switches).

## Runtime Health and Update Checks (`dwg_health`)

- `dwg_health()` is offline and read-only. Select the target at session start, call `dwg_health(check_updates=true)` once, and keep later routine probes offline.
- Reports host connectivity, document state (without locking the document), and loaded server/plugin assembly versions, MVIDs, disk SHA-256, and alignment. Missing evidence stays `unknown`; equal semantic versions never prove identical builds.
- `UPDATE_CHECK_UNAVAILABLE` reports external lookup failure, not a runtime fault. `LOCAL_VERSION_AHEAD` is informational; never downgrade newer local builds. Only `update_guidance.mode=prepare_update` with `bundle_update_proposal_allowed=true` permits an update proposal, and installation always requires explicit user authorization.
- After reconnecting to an upgraded build, compare fresh `initialize.serverInfo` and `dwg_health` `_meta["bimwright/dwg-mcp/runtime"]` in `tools/list` with `client_verification` on the same connection.
- Separately, while MCP is running in AutoCAD and release notifications are enabled, the plugin checks `api.github.com` at most once per 24 hours (and with a 4-hour cooldown when opening History or Reports) to show a non-blocking update card. To disable GitHub release checks in **both** the server and the plugin, set `"disableUpdateCheck": true` in `%LOCALAPPDATA%\Bimwright\dwg-mcp\dwgmcp.config.json` or `BIMWRIGHT_DISABLE_UPDATE_CHECK=1` in your Windows user environment (or pass `--disable-update-check` for the server). When disabled, `dwg_health(check_updates=true)` makes no network call and returns `update.reason = "disabled_by_config"` with `update_guidance.mode = "disabled"`. See [PRIVACY.md](../PRIVACY.md).
