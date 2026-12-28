<!-- agents-install-guide -->
<!-- mcp-name: io.github.bimwright/dwg-mcp -->

# AGENTS.md — dwg-mcp health and update contract

These instructions apply to dwg-mcp v2.6.2, v2.6.1, v2.6.0, v2.5.3, v2.5.2, v2.5.1, v2.1.2 and v2.1.1. Earlier v2.0.1 does not expose `dwg_health`.

## Session startup

In writable mode, select the intended AutoCAD instance with `dwg_list_available_targets` then `dwg_switch_target(target="pid:<PID>")`; the default verification confirms the process and active drawing before writes. Changing an existing instance binding requires `pid:`/`id:`; leaving a live confirmed target also requires `rebind=true`. `--target` and `verify=false` select reads only. Reselecting the same process with `verify=false` removes write confirmation. The previous expected drawing lifetime ID is preserved unless `rebind=true` resets it or an explicit `expected_document_id` replaces it. After opening/switching drawings, inspect health; confirm a different drawing with its matching `expected_document_id` or `rebind=true`. Do not bypass `AMBIGUOUS_TARGET`, `TARGET_LOST`, `TARGET_CHANGED` or `DOCUMENT_CHANGED`. Gateway and plugin must both support target guards for writes.

In `--read-only` mode, `dwg_switch_target` is absent and direct calls are refused. Select the initial instance with `--read-only --target pid:<PID>` or `--target id:acad-<year>-<PID>`. On `TARGET_LOST`/`TARGET_CHANGED`, list the available targets and restart the gateway with the intended explicit `--target`; do not call the unavailable switch tool. The gateway never falls back to another instance.

Call `dwg_health(check_updates=true)` once at session start if network access is permitted; later routine probes remain offline. If network access is unavailable or disallowed, report not checked/unknown, never up to date.

Health is read-only, does not require or lock a drawing, and never creates, activates, saves or closes one. A successful host/state probe requires `host_connected=true` and `ok=true`. No target preserves the gateway identity. A responding legacy dispatcher may return `HEALTH_UNSUPPORTED` with `host_connected=true`, but health/state and the plugin's loaded identity remain unverified. A busy UI retains observed plugin identity and marks document state unavailable. Do not infer corruption, a closed host or missing installation from unavailable evidence.

## Runtime evidence

Subagents inherit the parent's verified target and must never switch or rebind it. Report a needed instance/drawing change to the parent. A response's `_target` is observed host context, separate from the request's expected binding: drawing calls capture the locked drawing before the guard/handler; session calls capture the active drawing after the operation. A drawing-guard refusal may include the observed changed drawing. Missing receipts are unavailable evidence. A receipt does not prove success, batch atomicity, or that arbitrary code affected only that drawing.

Preserve `setup_gateway` and `setup_plugin`. Informational version and MVID describe loaded assemblies. `artifact_sha256` is a disk observation at identity capture, not a hash of loaded memory or proof that copying a new file reloaded the process. Version/revision alignment is not proof of compatibility or publisher trust.

For compacted output, inspect `output_artifact.complete`, `scope`, path, byte count and SHA-256. Verify the file before reading; `plugin_result` precedes plugin truncation, while `mcp_tool_result` only preserves what the gateway received. Output artifacts may contain sensitive returned data and are separate from opt-in call logs/filtered History. Output files are kept at least 36 hours and at most 7 days: copy needed artifacts outside `outputs` before then. The 256 MiB/64-file caps evict only files older than 36 hours, oldest first; the per-file cap is 128 MiB. Unavailable storage is not an execution failure and never authorizes replaying a write. Batch `command_ok` and effective `ok` differ for scripts; inspect each step's outcome and file `output_verified`/`file_receipt`. Unknown mutation/readback stays null; a logical batch does not provide atomic rollback.

Inspect both `update.components`, not only the notification's affected component list. Read the full `update.notification.message`, `lookup_reason`, `protected_components`, `protected_component_reasons` and `unobserved_components` before summarizing:

- `NEW_RELEASE_AVAILABLE`: report the newer version; discovery alone is not authorization to replace a bundle.
- `RELEASE_REVIEW_REQUIRED` / `RELEASE_IDENTITY_UNVERIFIED`: review the missing or mismatched evidence. A review warning does not mean a newer version exists.
- `LOCAL_VERSION_AHEAD`: informational; preserve newer components and never downgrade.
- `UPDATE_CHECK_UNAVAILABLE`: report the external lookup reason, not a local runtime fault or request for installation authorization.

Unobserved components need the intended connection and runtime metadata; observed newer/unresolved builds must be preserved. `comparison_reason=release_revision_unavailable` describes missing external tag evidence even if the notification says identity unverified. Stop the update workflow, not otherwise healthy AutoCAD work.

`update.status=checked` confirms lookup only. Equal versions, matching revisions, semantic `update_available=false`, or null notification do not verify artifact bytes or independently authenticate a publisher.

## Update proposals and installation

Only `update_guidance.mode=prepare_update` with `update.notification.bundle_update_proposal_allowed=true` contains installation steps and permits a bundle update proposal. Installation needs explicit user authorization; reuse an existing authorization for the same scope. Other modes contain only check/report/review actions. Authorization alone does not override blocked eligibility, and development builds must never be automatically replaced.

For an eligible authorized update, keep the exact release tag from the fresh health response. Use its official `DwgMcp.Setup-*-win-x64.zip` and matching SHA-256 sidecar; verify the ZIP and extracted manifest/inventory before replacement. Do not substitute another release or a source build. Back up the installed server, plugin bundle and client configuration. The candidate installer journals replacements and verifies rollback on caught errors; incomplete recovery retains backups and reports their exact paths. Crash/power-loss recovery is outside this contract. Preview `install.ps1 -WhatIf -Client none -Years <reviewed-years> -SetupZip <zip> -ReleaseTag <exact-tag>` and apply the same options to leave client configs untouched. Any client-config edit needs its own exact preview and approval; CLI routes without verified recovery paths are refused. Keep pre-existing `.bak` files. An unmarked dual-root conflict stops installation; only a valid `.migrated-from-dwg-v1.json` for those exact DWG roots permits keeping both separately. Never merge or delete arbitrary legacy/current data. Close AutoCAD and affected clients with the user's involvement; do not save/close drawings or kill processes automatically. Restore backups on upgrade failure instead of uninstalling. Preserve personal data.

Health only reports metadata/guidance: it never downloads packages, installs, changes configs, saves/closes drawings or restarts processes.

## Reconnect verification

After an authorized upgrade, restart AutoCAD and reconnect/restart the MCP client. On the same new connection, record fresh `initialize.serverInfo`, `tools/list`, then health:

- Compare server name/full informational version with `client_verification.expected_server_info`.
- Compare the health tool's `_meta["bimwright/dwg-mcp/runtime"]` with `client_verification.expected_runtime` (version, MVID, PID, start time).
- Check optional boolean `check_updates`, read-only true, destructive false, idempotent true, open-world true.
- Verify loaded plugin identity and a successful host/state probe; do not rely on tool count alone.

The server returns `not_observable_by_server`, not a client-cache refresh pass. If the client cannot expose its fresh handshake/catalog evidence, report that portion unverified. A separate direct-server probe does not replace actual client evidence.
