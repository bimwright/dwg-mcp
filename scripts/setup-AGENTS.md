# Installing dwg-mcp: guide for AI agents

This folder is the dwg-mcp Setup ZIP. It installs the AutoCAD plug-in and the
local MCP server for the current Windows user. No administrator rights.

## Before you start

- Windows 10/11, 64-bit, with AutoCAD 2022-2027.
- The ZIP was checked against its `.sha256` file and extracted into an empty
  folder. Run `Get-ChildItem -Recurse | Unblock-File` in this folder.
- Run every script with
  `powershell -NoProfile -ExecutionPolicy Bypass -File <script> ... -ResultPath <file>`
  and read the JSON result file (schema `bimwright.install/v1`) and the exit code.
- Write the result file **outside** this folder, for example
  `$env:TEMP\dwg-mcp-plan.json`. A file left in this folder makes the next
  install fail its package check, so the scripts refuse such a path with
  exit 2 and write no result file.

## Flow

1. **Inspect.** `install.ps1 -Inspect -ResultPath $env:TEMP\dwg-mcp-plan.json`. It changes
   nothing and reports the AutoCAD years found (`host.years_detected`), the
   years this package ships (`package.packed_years`), what is installed now
   (`installed_before`), the MCP clients found (`clients`) and the plan
   (`plugins`, `server`, `warnings`, `next_steps`).
2. **Ask the user.** Show the plan: AutoCAD years, which MCP clients to
   configure, and what is kept. Ask which clients to configure; do not pick
   all of them because they were found.
3. **AutoCAD open?** If `host.running` is true, ask the user to close every
   AutoCAD window. Never stop AutoCAD yourself.
4. **Install.** `install.ps1 -Years <years> -Client <names> -ResultPath $env:TEMP\dwg-mcp-result.json`.
   Without `-Client` no client config changes; then add an MCP server named
   `dwg-mcp` whose command is `mcp_entry.command` yourself.
   Claude Desktop uses the `.mcpb` extension from the GitHub release.
5. **Read the outcome.** Act on the exit code (table below) and `next_steps`.
6. **Report.** "Installed" is not "working": list `next_steps`
   (restart AutoCAD, restart the MCP client).
7. **Verify.** After AutoCAD and the client restart, call `dwg_health`.

## Exit codes

| Code | Meaning | What to do |
|---|---|---|
| 0 | Done | Follow `next_steps` |
| 1 | Unexpected error, or a parameter PowerShell could not bind (no result file) | Run `-Inspect`, report the error |
| 2 | Invalid arguments: `uninstall-all.ps1` without `-Yes` (the result lists the plan), a client named in `-Client` that cannot be configured (`CLIENT_UNAVAILABLE`), or a result path inside this folder (no result file) | Fix the arguments; nothing changed |
| 10 | AutoCAD is running | Ask the user to close it, then run again |
| 11 | Blocked by the machine (machine-wide copy, foreign folder, two data roots, a server still running from the pre-rename data root) | Show `errors` and `next_steps` to the user; nothing changed |
| 20 | The setup ZIP is damaged or incomplete | Download and extract it again |
| 30 | No AutoCAD year to install, or a year this package does not ship | Show `package.packed_years`; nothing changed |
| 40 | Partly done | Show `plugins`, `clients`, `data.remaining` |
| 50 | Failed and rolled back | Show `errors`; nothing changed |
| 60 | Failed and the rollback was incomplete | Show `errors`; ask the user before anything else |

## Updates and removal

- Running `install.ps1` again updates in place: the server path stays the same
  and user data is kept. With `-Years` only those AutoCAD years change: another
  year that already has dwg-mcp keeps its plug-in (`unchanged`), with the warning
  `MANAGED_YEAR_KEPT` when it does not match the new server; tell the user that
  some tools may not work there. Without `-Years` every AutoCAD year already
  installed is updated, and one this package no longer ships is removed and
  reported as `MANAGED_YEAR_DROPPED`.
- These scripts also update and remove an installation made with the Windows
  Setup (`.exe`).
- `install.ps1 -Uninstall [-Years <years>]` removes the plug-in and keeps the
  server and the client entries.
- `uninstall-all.ps1 -Yes` removes the plug-in, the server and the `dwg-mcp`
  entry from every MCP client. An entry it cannot remove is reported as
  `failed` with `UNCONFIGURE_CLIENT` and exit 40. User data is kept unless
  `-Purge`. Without `-Yes` it changes nothing, lists the plan in the result
  (`dry_run: true`) and exits 2.
