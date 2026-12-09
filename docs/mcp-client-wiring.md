# MCP Client Wiring and Multi-Instance Targeting

After running `install.ps1`, the gateway executable lives at a fixed path:

`%LOCALAPPDATA%\Bimwright\dwg-mcp\server\current\dwg-mcp.exe`

## Standard MCP Client Configuration

Use this entry in `.mcp.json`, Claude Desktop (`claude_desktop_config.json`), Antigravity, Codex, Grok Build, Pi, OpenCode, Devin, Kilo, Hermes, OpenClaw, or another stdio MCP client:

```json
{
  "mcpServers": {
    "dwg-mcp": {
      "command": "C:\\Users\\<user>\\AppData\\Local\\Bimwright\\dwg-mcp\\server\\current\\dwg-mcp.exe",
      "args": []
    }
  }
}
```

### Pin an Initial AutoCAD Instance

```json
{
  "mcpServers": {
    "dwg-mcp": {
      "command": "C:\\Users\\<user>\\AppData\\Local\\Bimwright\\dwg-mcp\\server\\current\\dwg-mcp.exe",
      "args": ["--target", "pid:12345"]
    }
  }
}
```

### Read-Only Client Profile

```json
{
  "mcpServers": {
    "dwg-mcp": {
      "command": "C:\\Users\\<user>\\AppData\\Local\\Bimwright\\dwg-mcp\\server\\current\\dwg-mcp.exe",
      "args": ["--read-only", "--target", "pid:12345"]
    }
  }
}
```

## Installer `-Client` Wiring

`install.ps1` changes a client config only when you name the client: `-Client <names>`, or `-Client all` for every detected client. Without `-Client` it changes no client config and reports the detected clients and the server path. Preview with `-WhatIf`; check the `Client :` summary lines or the `clients` list in the `-ResultPath` result.

- Grok is configured with `grok mcp add --scope user`; its `~/.grok/config.toml` is backed up and restored if the install fails. With `-Client all`, a detected client that cannot be configured is skipped and reported, and does not stop the install. A client named in `-Client` that cannot be configured (not detected, CLI not on PATH, config not valid JSON) stops the install with exit 2 before anything changes. An entry that starts your own launcher is left unchanged and reported as skipped.
- A project or local entry that may shadow the user entry is reported (`PROJECT_ENTRY_SHADOWS`) and never removed.
- Existing Codex TOML entries receive command-only repoints so args, env, and unrelated tables stay intact; the file is backed up to `config.toml.bak` first.
- Claude Desktop uses the optional `.mcpb` extension (see [docs/install.md](install.md)); `-Client claude-desktop` is refused.

## Session Target and Document Confirmation

1. Call `dwg_list_available_targets` to enumerate live AutoCAD instances (PID, year, target ID, process start time).
2. Call `dwg_switch_target(target="pid:<PID>")` to bind and verify the intended process and active drawing (`verify=true` by default; `verify=false` permits reads only).
3. Call `dwg_health(check_updates=true)` once at session start; keep later routine probes offline.

Important binding rules:

- `--target` sets initial selection and does not authorize writes until verified.
- A year or automatic selector matching multiple running instances returns `AMBIGUOUS_TARGET`.
- Once bound, moving to a different AutoCAD process requires an explicit `pid:<PID>` or `id:acad-<year>-<PID>` selector, plus `rebind=true` when leaving a live confirmed target.
- After opening or switching drawings (`dwg_open_drawing` or `dwg_activate_document`), inspect `dwg_health().target` and confirm the new `expected_document_id` (or `rebind=true`) before writing.
- In `--read-only` mode, `dwg_switch_target` is excluded and refused. Start the gateway with `--read-only --target pid:<PID>`. On `TARGET_LOST` or `TARGET_CHANGED`, list available targets and restart the gateway with the explicit `--target`.
- Subagents inherit the parent's verified binding and must report needed target or drawing changes to the parent rather than switching targets directly.
