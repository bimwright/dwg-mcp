# AutoCAD Host UI, Reports, and Change History

The AutoCAD plugin provides modeless WPF panels inside AutoCAD so engineers can see what AI agents are doing without losing keyboard focus.

## Activity Toast

Activity toasts are on by default and never steal keyboard focus:

- Names the app, its year and the active agent (for example `AutoCAD 2027 - Claude`; hovering reveals the AutoCAD PID), so cards from several Autodesk apps are told apart. Below that it shows the latest tool name. The odometer-style Success, Failed, Capture and Report counters are in the expanded card.
- The mark on the left tells the latest result: a green tick for a success, a blue tick for a capture, a violet tick for an agent report and a red cross for anything that failed.
- The card opens downward. When the full card, with a capture, does not fit below it and there is more space above, it opens upward as a mirror image. The header stays under the pointer either way, and the direction is checked again after each drag. A new card slides in from above, or from below when it opens upward, and leaves the same way.
- A thin streak of light runs once around the card in the last 10 seconds before it closes. A new result takes it away, because the card then stays longer; it is hidden while the pointer is on the card.
- The first AutoCAD session of each day shows `dwg-mcp is ready` for 20 seconds: once per computer, whatever the AutoCAD year, and only while MCP is on. A session with toasts off or paused stays silent and leaves it to the next one. The date is kept in `%LOCALAPPDATA%\Bimwright\dwg-mcp\ready-shown.txt`.
- Allowlisted view captures appear as a centered thumbnail for at least 5 seconds; click the thumbnail to open the image and close the card.
- Hovering expands the recent-results list with a **Pause for today** button (silences all `dwg-mcp` activity cards on the machine until local midnight, with immediate **Resume**). In the expanded card, click a report row to open that report, a counter to show only those results (click again to show all), or the gear to open Settings on its Toast tab.
- Clicking anywhere else on the card opens nothing. Session history is on `MCPHISTORY` and in `MCPSETTINGS`.
- The card does not animate when Windows animations are off or AutoCAD runs in a Remote Desktop session.
- The card has its own thread, so it does not freeze while AutoCAD opens or regenerates a drawing or runs a script. The gear and report rows open their window as soon as AutoCAD is free.
- While AutoCAD is minimized or showing a modal dialog, counts continue tracking and the card renders once the frame is usable again.
- Commands: `MCPTOAST` toggles toasts; `MCPSETTINGS` opens Settings (idle timeout 10/20/30/60s, default 20s, toast corner, branding toggle, UI language, and update check toggle).
- Stored in `%LOCALAPPDATA%\Bimwright\dwg-mcp\settings.json`; `BIMWRIGHT_DWG_ENABLE_TOAST=0` overrides at launch.

## Session History (`MCPHISTORY`)

Run `MCPHISTORY` in AutoCAD (or **Open session History** in `MCPSETTINGS`) to inspect the latest 1,000 plugin-processed calls in memory:

- Filter by text search, Success/Failed, and Read/Write; view duration and sanitized **What**, **Input**, and **Output** details (capped at 4,096 characters with explicit omission markers).
- Code fields retain only character length and SHA-256; secrets and local paths are redacted; binary payloads are omitted.
- **New session** clears in-memory entries. History is session-only and does not enable persistent call logging.

## Agent Reports (`MCPREPORTS`)

Run `MCPREPORTS` in AutoCAD to open the Reports window:

- Agents call `dwg_report_task_result` once after completing, failing, or cancelling drawing work, passing a one-line summary, optional Markdown body, optional `call_ids`, and clickable entity links formatted as `[label](dwg:<handle>[,<handle>...][?doc=<document_id>])`.
- Clicking a `dwg:` link in the Reports window selects the referenced entities and centers the view on them at your current zoom. It zooms out only when they do not fit on screen. To zoom to the entities instead (the behavior before this release), set `"reportLinkZoom": "fit"` in `%LOCALAPPDATA%\Bimwright\dwg-mcp\settings.json`; it applies on the next click.
- `dwg_get_report_history` reads saved reports from disk even after AutoCAD closes.
- **Sharing a report:** Use **Share** in the Reports window to export a `.bwreport` file (strips session tokens, local paths, and call history, masks secrets, and enforces a 2 MiB cap). Recipients can **Import** or drop `.bwreport` files onto the Reports window (stored under `%LOCALAPPDATA%\Bimwright\dwg-mcp\reports\imported\`, kept invisible to `dwg_get_report_history`). Imported links match open drawings by normalized drawing filename and check entity type before selecting/zooming; when a drawing was renamed or entities are missing, **Copy prompt for agent** hands re-linking to the read-only `dwg-rebind-shared-report` skill.

## Per-Drawing Change History

Set `BIMWRIGHT_DWG_ENABLE_CHANGE_HISTORY=true` (or `"enableChangeHistory": true` in `dwgmcp.config.json`) to record supported committed edits per drawing in `%LOCALAPPDATA%\Bimwright\dwg-mcp\history\<drawing_key>.db`.

- Use `dwg_record_change` to attach a goal and reason to 1-100 stored `call_ids`.
- Use `dwg_get_change_records` to query history newest first by handle and UTC range.
- Close all `dwg-mcp` gateways before copying or deleting SQLite history files. Reports referencing deleted history show `history_unavailable`.

## UI Language and Background Release Checks

- **UI Language:** In `MCPSETTINGS`, choose English, Vietnamese, Simplified Chinese, or Russian (Русский) and restart AutoCAD to apply. In Russian, the Tools tab also searches localized descriptions. MCP tool names and the original server descriptions stay unchanged.
- **Release Check:** The plugin checks `api.github.com` for new stable releases at most once every 24 hours by default, or every 30 minutes when you open `MCPHISTORY` or `MCPREPORTS`, and only while MCP is running: with MCP off it neither checks nor shows the update card. The card links to the release page (**What's new**) and offers a short prompt for your AI agent. Turn off **Check for new dwg-mcp releases** in `MCPSETTINGS` to disable it.
