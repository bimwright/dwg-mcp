# Privacy and Data Notice

`dwg-mcp` is a local-only, open-source Model Context Protocol (MCP) gateway for Autodesk AutoCAD 2022-2027, maintained as an independent open-source project by BIMwright.

## Summary

- **No telemetry or analytics:** `dwg-mcp` does not collect usage metrics, crash reports, license pings, account identifiers, or drawing contents. BIMwright operates no cloud relay or backend server for `dwg-mcp`.
- **GitHub release checks (default ON, opt-out supported):** By default, `dwg-mcp` queries `https://api.github.com/repos/bimwright/dwg-mcp/...` to check whether a newer stable release is available. (The only other outbound request is an optional, SHA-256-verified fallback download of `OpenSans-CondensedLight.ttf` from GitHub if that font is missing locally when creating the Unicode text style.)
- **Local storage only:** Configuration, session discovery files, optional call logs, optional drawing change history, reports, oversized-output snapshots, captures, and logs stay under your own Windows user profile (`%LOCALAPPDATA%\Bimwright\dwg-mcp\`).
- **AI client boundary:** Any CAD drawing data read by `dwg-mcp` tools is returned to the MCP client (AI app) you connect. Transmission of that data to an LLM provider is controlled solely by your AI app and its provider terms.

## Outbound Network Activity

By default, `dwg-mcp` checks GitHub's public REST API for stable releases through two paths:

1. **AutoCAD plugin (`Bimwright.Dwg.Plugin`):** While MCP is running in AutoCAD and release notifications are enabled, sends `GET https://api.github.com/repos/bimwright/dwg-mcp/releases/latest` (`User-Agent: dwg-mcp/<version>`, no auth headers, no drawing or user identifiers) at most once every **24 hours** while idle, and with a **4-hour** cooldown when you open History or Reports. Failures are silent and cached in `release-check.txt`.
2. **MCP server (`dwg-mcp.exe`):** Offline by default. Sends `GET https://api.github.com/repos/bimwright/dwg-mcp/releases/latest` (plus tag metadata endpoints `/git/ref/tags/<tag>` and `/git/tags/<sha>`) with `User-Agent: dwg-mcp/<version>` only when an AI client calls `dwg_health(check_updates=true)`.

GitHub receives the standard HTTPS connection metadata (your public IP address, request timestamp, and User-Agent header) under GitHub's own privacy statement.

In addition, if you invoke Unicode text-style setup (`Bimwright_Unicode`) and `OpenSans-CondensedLight.ttf` is not present in Windows Fonts, AutoCAD Fonts, the bundled plugin `Fonts\` folder, or `%LOCALAPPDATA%\Bimwright\dwg-mcp\Fonts\`, the plugin downloads the font once from `https://github.com/googlefonts/opensans/raw/main/fonts/ttf/OpenSans-CondensedLight.ttf` and verifies its SHA-256 hash before use.

### How to Disable All Update Checks

To disable GitHub release checks across **both** the MCP server and the AutoCAD plugin at the same time:

- **Shared config file (recommended):** Add `"disableUpdateCheck": true` to `%LOCALAPPDATA%\Bimwright\dwg-mcp\dwgmcp.config.json`, then restart your MCP client (the plugin reads the setting automatically; you can also toggle plugin notifications in `MCPSETTINGS`).
- **Windows environment variable:** Set `BIMWRIGHT_DISABLE_UPDATE_CHECK=1` (also accepts `true`, `yes`, or `on`) in your Windows user or system environment so both `acad.exe` and `dwg-mcp.exe` inherit it.
- **Server-only CLI / client env:** Pass `--disable-update-check` to `dwg-mcp.exe`, or set `BIMWRIGHT_DISABLE_UPDATE_CHECK=1` in your MCP client's server `env` block (note: MCP client `env` blocks reach the server process only, not `acad.exe`).

Precedence follows standard `dwg-mcp` configuration rules: **CLI** (`--disable-update-check` / `--enable-update-check`) > **environment** (`BIMWRIGHT_DISABLE_UPDATE_CHECK`) > **JSON** (`disableUpdateCheck`). When disabled, `dwg_health(check_updates=true)` makes no network request and reports `update.reason = "disabled_by_config"` and `update_guidance.mode = "disabled"`.

## Local Data Stored on Your PC

All runtime files live under `%LOCALAPPDATA%\Bimwright\dwg-mcp\`. None of these files are uploaded by `dwg-mcp`.

| Location | Default | What is stored | Retention and controls |
|---|---|---|---|
| `dwgmcp.config.json` | Always (seeded by installer) | Gateway settings (`toolsets`, `readOnly`, `disableUpdateCheck`, budgets, logging flags) | Kept until edited or purged |
| `settings.json` | When UI preferences change | AutoCAD UI language, toast preferences, auto-start toggle, release-notification toggle, optional `reportsShareFrom` display name if entered in Reports Share dialog | Kept until edited or purged |
| `acad-<year>-<pid>.json` (and legacy `acad-<year>.json`) | While AutoCAD MCP is ON | Local PID, port or Named Pipe name, process start time, per-session random auth token (ACL-restricted to current Windows user) | Removed on clean shutdown; stale files cleaned up |
| `release-check.txt`, `release-skip.txt` | When update check is ON | Last check timestamp, latest release tag, skipped version | Overwritten in place |
| `ready-shown.txt` | When toasts are ON | Local date stamp for the once-per-day ready notice | Overwritten in place |
| `dwg-mcp.log` and `dwg-mcp.log.1` | Always | Shared gateway/plugin diagnostics; secrets (`SecretMasker`) and absolute user/UNC paths and CAD filenames (`ErrorSanitizer`) are redacted before writing | 10 MiB active + 10 MiB backup (unless `BIMWRIGHT_KEEP_ALL_LOGS=1`) |
| `dwg-mcp-calls.jsonl`, `journal.jsonl` | **OFF** | Opt-in redacted tool-call parameters and timing/outcome metadata (`--enable-call-log`); code bodies are replaced with length + SHA-256 | 5 MiB rotate, 30 days / 100 MiB per group (unless `BIMWRIGHT_KEEP_ALL_LOGS=1`) |
| `history\*.db` | **OFF** (`enableChangeHistory`) | Opt-in per-drawing SQLite change history (entity handle deltas, tool receipts, user-recorded change goals/reasons) | Enable/disable via `enableChangeHistory` or `BIMWRIGHT_DWG_ENABLE_CHANGE_HISTORY` |
| `reports\` | When agent sends reports | Local clickable agent reports shown in AutoCAD Reports window | Pruned per retention policy unless `BIMWRIGHT_KEEP_ALL_LOGS=1` |
| `outputs\` | On oversized outputs | Complete JSON snapshots of compacted tool results with SHA-256 receipts | 128 MiB/file, 256 MiB group, 64 files, 7 days (36h minimum age floor) |
| `captures\` | On view capture | View images exported by capture tools | Pruned per retention policy unless `BIMWRIGHT_KEEP_ALL_LOGS=1` |
| `baked\` (`bake.db`, `usage.jsonl`, `bake-audit.jsonl`) | When ToolBaker runs | Local ToolBaker registry, usage records, and audit trail | Disable via `--disable-toolbaker` / `BIMWRIGHT_DWG_ENABLE_TOOLBAKER=0` |
| `modules\`, `skills\` | When user saves them | Local user-created C# helper modules and workflow skills | Kept until deleted |
| `Fonts\` | Only on font fallback | Cached `OpenSans-CondensedLight.ttf` (SHA-256 verified) | Kept until purged |

### Deleting Local Data

To remove all local `dwg-mcp` data:

- **Windows Setup uninstaller:** Open **Windows Settings -> Apps -> Installed apps -> dwg-mcp -> Uninstall** and choose **Delete them as well** (or pass `/PURGE` silently).
- **PowerShell script:** Run `uninstall-all.ps1 -Purge`.
- **Manual cleanup:** Close AutoCAD and your MCP clients, then delete `%LOCALAPPDATA%\Bimwright\dwg-mcp\`. Your `.dwg` / `.dxf` drawing files are never modified by uninstallation.

## Third-Party AI Clients and Legal Compliance Responsibility

`dwg-mcp` runs strictly on your local machine and acts as a bridge between Autodesk AutoCAD and the MCP client you choose (such as Claude, Codex, Antigravity, or a local LLM client).

- **Outbound drawing data is controlled by your AI client:** When you ask an AI client to inspect texts, layers, blocks, attributes, or views, the tool results returned by `dwg-mcp` are sent by your AI client to your configured LLM provider, which may process data outside your country.
- **User and organizational compliance (including Vietnam regulations):** If you use `dwg-mcp` on projects containing personal data, proprietary/regulated design drawings, or public/critical infrastructure documentation, you are responsible for ensuring compliance with applicable laws and contractual obligations before connecting a cloud AI provider. For users in Vietnam, this includes evaluating:
  - Cross-border personal data transfer and data-controller obligations under the **Law on Personal Data Protection No. 91/2025/QH15** (and implementing decrees such as Decree 356/2025/ND-CP).
  - Core and important data classification and cross-border transfer controls under the **Law on Data No. 60/2024/QH15** (and Decision 20/2025/QD-TTg).
  - Human-in-the-loop oversight and professional engineering accountability for AI-assisted design/construction workflows under the **Law on Artificial Intelligence No. 134/2025/QH15** (and Decision 33/2026/QD-TTg).
- **Built-in risk-reduction controls:** Use `--read-only` to prevent drawing writes and file creation, `--disable-send-code` or AutoCAD's `MCPDISABLECODE` to block arbitrary C# execution, `"disableUpdateCheck": true` (or `BIMWRIGHT_DISABLE_UPDATE_CHECK=1`) for air-gapped environments, and consider a self-hosted/local LLM endpoint when project data must not leave your network.

## Related Documents

- [SECURITY.md](SECURITY.md): Threat model, token authentication, path policies, and secret masking.
- [docs/safety.md](docs/safety.md): Permissions, 31-tool read-only allowlist, target/drawing pinning, and `dwg_health`.
- [docs/configuration.md](docs/configuration.md): Full CLI, environment variable, and `dwgmcp.config.json` reference.
- Website privacy policy (for `bimwright.dev` and feedback submissions): https://bimwright.dev/privacy
