# Configuration, Response Budgets, and Logging

Configuration resolves in order: code defaults < JSON file < environment variables < CLI flags. For repeated CLI flags, the last occurrence wins.

- **Gateway config:** `%LOCALAPPDATA%\Bimwright\dwg-mcp\dwgmcp.config.json` (override with `--config <path>`).
- **Plugin UI settings:** `%LOCALAPPDATA%\Bimwright\dwg-mcp\settings.json`.

## Gateway Switches

| Feature | CLI flag | JSON key | Environment variable | Default |
|---|---|---|---|---|
| Target selector | `--target <sel>` | `target` | `BIMWRIGHT_DWG_TARGET` | auto |
| Toolsets | `--toolsets <csv\|all>` | `toolsets` | `BIMWRIGHT_DWG_TOOLSETS` | `query,modify,meta,view` (`all` via installer) |
| Read-only mode | `--read-only` | `readOnly` | `BIMWRIGHT_DWG_READ_ONLY` | `false` |
| C# scripting | `--enable-send-code` / `--disable-send-code` | `enableSendCode` | `BIMWRIGHT_DWG_ENABLE_SEND_CODE` | `true` |
| Call logging | `--enable-call-log` / `--disable-call-log` | `enableCallLog` | `BIMWRIGHT_DWG_ENABLE_CALL_LOG` | `false` |
| Change history | (env/JSON) | `enableChangeHistory` | `BIMWRIGHT_DWG_ENABLE_CHANGE_HISTORY` | `false` |
| ToolBaker | (env/JSON) | `enableToolbaker` | `BIMWRIGHT_DWG_ENABLE_TOOLBAKER` | `true` |
| Disable GitHub update checks (server and plugin) | `--disable-update-check` / `--enable-update-check` | `disableUpdateCheck` | `BIMWRIGHT_DISABLE_UPDATE_CHECK` | `false` |

Note: passing a custom `--toolsets` list replaces the default set (for example `query,modify,meta,view,annotation`).

## Response Budgets and Output Artifacts

MCP response budgets measure the final serialized UTF-8 tool result (including text, structured content, and inline images, excluding the JSON-RPC envelope).

| CLI option | JSON property | Environment variable | Default bytes (text result) | Default bytes (result with an image) |
|---|---|---|---|---|
| `--response-budget-bytes` | `responseBudgetBytes` | `BIMWRIGHT_DWG_RESPONSE_BUDGET_BYTES` | `1048576` (1 MiB) | `83886080` (80 MiB) |
| `--response-warn-bytes` | `responseWarnBytes` | `BIMWRIGHT_DWG_RESPONSE_WARN_BYTES` | `65536` (64 KiB) | `1048576` (1 MiB) |
| `--response-strong-warn-bytes` | `responseStrongWarnBytes` | `BIMWRIGHT_DWG_RESPONSE_STRONG_WARN_BYTES` | `262144` (256 KiB) | `8388608` (8 MiB) |

- The text defaults apply to every tool result without an inline image block; the image defaults apply to results with one. A value you set applies to both kinds; a text threshold is never above the text budget.
- To turn the guard off, set all three values to `2147483647`.
- An oversized read is refused: `isError=true`, `ok=false`, an `error` that starts with `RESPONSE_TOO_LARGE:` and says how to narrow the read, and `_response_budget.code="RESPONSE_TOO_LARGE"`. A read that already failed keeps its own error. An oversized completed write returns a short summary with its own `ok`/`isError`; do not replay it to recover output. In both cases the whole result is in `output_artifact`.
- Budget values must be ASCII decimal integers with `budget >= 4096` and `0 < warn <= strong <= budget`.
- Warnings attach under `_meta["bimwright/dwg-mcp/response_budget"]` when they fit inside the budget.
- Oversized results compact into a bounded receipt after writing complete UTF-8 JSON snapshots under `%LOCALAPPDATA%\Bimwright\dwg-mcp\outputs` (`scope=plugin_result` before the plugin's 10 MiB cutoff, and `scope=mcp_tool_result` at the gateway). Artifacts carry byte count and SHA-256 and are subject to 128 MiB per-file, 256 MiB group, 64-file, and 7-day retention caps. The group and file caps evict only artifacts older than 36 hours, oldest first; younger artifacts are kept even when the folder is over a cap. A file that another process holds is skipped, does not fail the new save, and is removed by a later prune.
- Compaction happens after tool execution and never cancels or retries a write. Verify `output_artifact` SHA-256 before reading and inspect outcomes rather than replaying mutations.

## Batch Execution Receipts

- By default (`atomic=false`, `continue_on_error=false`), `dwg_batch_execute` runs up to 20 sequential logical steps with no group rollback and stops at the first failed step, listing later steps with `outcome="skipped"`. Pass `continue_on_error=true` (non-atomic only) to run remaining steps after a failure. A step whose per-entity results report an error (`update_texts`, entity edits such as `move_entities`, `get_entity_properties`, and `set_block_attributes` with `strict_tags=true`) is a failed step, and its per-entity `result` is kept. Any batch with a failed step returns outer `ok=false` (`BATCH_STEP_FAILED` or `BATCH_ROLLED_BACK`) with MCP `isError=true` while preserving every step entry. Each step reports zero-based `index`, `command_ok`, `ok`, `outcome`, nullable `mutation_applied`, and `output_verified` (for file-producing steps backed by `file_receipt` SHA-256 checks).
- With `atomic=true`, supported drawing reads and database edits run inside a single AutoCAD transaction: the first failing step (including per-entity errors) aborts the transaction, sets `rolled_back=true` and `mutation_applied=false` on executed steps, and marks later steps `skipped`.
- Views, file operations, system variables, `send_code`, `purge_drawing`, and text-rewrite commands are refused in atomic batches before any step starts.

## Call Logging and Retention

- Call logging is **off by default**. When enabled, `%LOCALAPPDATA%\Bimwright\dwg-mcp\dwg-mcp-calls.jsonl` records redacted parameters and timing/outcome metadata, never tool results.
- Code fields (including nested batches) store only character length and UTF-8 SHA-256; code error text is omitted so source is not echoed.
- Call-log segments rotate at 5 MiB (100 MiB total, 30 days retention). Diagnostics (`%LOCALAPPDATA%\Bimwright\dwg-mcp\dwg-mcp.log`) use a 10 MiB active file with 1 backup; secrets and absolute paths/CAD filenames are redacted before writing. See [PRIVACY.md](../PRIVACY.md) for the full local data inventory and update-check opt-out details.
- Set `BIMWRIGHT_KEEP_ALL_LOGS=1` (in both gateway and AutoCAD environments) on a development machine to disable automatic deletion of call logs, journals, diagnostic logs, reports, and generated captures (disk usage grows without bound).
- Maintenance retries transient file-lock violations up to 3 times with 1-second backoff without blocking startup.

## Transport Limits and Listener Startup

- Local transport framing limits: 16 MiB requests, 32 MiB responses; 8 concurrent calls per gateway; 8 TCP clients; 16 queued AutoCAD API requests.
- Idle/write deadlines are 30 seconds; `open_drawing` waits up to 600 seconds by default (configurable 1-900).
- AutoCAD starts the plugin listener automatically by default. Set `"autoStartTransport": false` in `settings.json`, override with `BIMWRIGHT_DWG_AUTO_START_TRANSPORT`, or toggle via `MCPSTART` / `MCPSTOP` and `MCPSETTINGS`.
