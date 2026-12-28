# Security policy

Security fixes target the latest stable release. Development candidates must be
identified by source commit and gateway/plugin build identity when reporting a
problem. The release package's manifest states which AutoCAD plugin years it ships.

## Trust boundary

dwg-mcp connects a local stdio MCP client to an AutoCAD plugin through loopback TCP
(AutoCAD 2022-2024) or a local Named Pipe (AutoCAD 2025-2027). Plugin requests
require the session token from local discovery data. Protect access to that data and
to the Windows account running AutoCAD; the token does not isolate other software
running as that same user. On a shared Windows machine (Switch User, Remote Desktop
Services), loopback TCP ports and `\\.\pipe\` are machine-wide, so prefer AutoCAD
2025-2027 (Named Pipe) on multi-user hosts.

`dwg_send_code` runs trusted synchronous C# with the privileges of AutoCAD,
including access to drawing data and the filesystem. It is not a sandbox. Use
`--disable-send-code` or `--read-only` to remove it from the MCP surface; the
AutoCAD `MCPDISABLECODE` command also disables it for the current host session.
`dwg_run_lisp` refuses execution in this build. Do not bypass that refusal through
another tool.

Call logging is off by default. Opted-in logs redact code bodies and credentials
before persistence. Read-only mode excludes drawing writes, code execution and
image-file creation; permitted view navigation can still change transient UI state.
See [PRIVACY.md](PRIVACY.md) for local storage inventory, GitHub update-check
opt-out controls, and the third-party AI client boundary.

## Mitigations in place

### Named Pipe, TCP and shared-machine isolation

- **Per-session cryptographic token and discovery ACL:** each AutoCAD plugin session
  generates a 32-byte cryptographic random token (`RandomNumberGenerator`, Base64)
  verified with constant-time comparison. Discovery files (`acad-<year>-<pid>.json`,
  `acad-<year>.json`, and legacy `portAcad24.txt`) are ACL-restricted (best-effort)
  with a protected DACL granting `FullControl` solely to the current Windows user SID.
- **TCP listener (AutoCAD 2022-2024):** binds `127.0.0.1` only. Non-JSON frames,
  unauthorized requests and idle unauthenticated peers (15 s) close the connection
  immediately. The gateway does not verify loopback socket ownership before sending
  the session token; on shared multi-user hosts, prefer Named Pipe (AutoCAD 2025-2027).
- **Named Pipe (AutoCAD 2025-2027):** the plugin creates the pipe with
  `PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance`, rejects remote SMB
  pipe clients (`GetNamedPipeClientComputerNameW`), and drops non-JSON or
  unauthorized connections immediately.
- **Gateway pipe client and UAC elevation:** the gateway connects with
  `PipeOptions.CurrentUserOnly` and `TokenImpersonationLevel.Identification`, and
  verifies the server process ID (`GetNamedPipeServerProcessId`) against the bound
  target PID before sending any request or token. Because an elevated Windows process
  owns kernel objects as `BUILTIN\Administrators`, run AutoCAD and the MCP client at
  the same Windows user and elevation level (both standard or both elevated); a
  mismatch refuses with `TARGET_UNAVAILABLE` without transmitting credentials.
- **Per-session mutexes:** discovery and bounded log locks use `Local\` session-scoped
  mutex names so another Windows session cannot hold or block them.
- **Disconnect cancellation:** if the peer disconnects while a request is still queued
  for AutoCAD's main thread, the queued item is cancelled before execution starts;
  already-started CAD operations run to completion without mid-transaction aborts.

### File paths and view captures

- **Caller-supplied export, read and image paths:** `ExportPathPolicy` rejects UNC
  (`\\server\share`), device/extended (`\\?\`, `\\.\`), wildcard, and NTFS Alternate
  Data Stream paths, rejects symlinks and directory junctions, resolves 8.3 short
  names and subst drives, and blocks writes into protected locations (`%LOCALAPPDATA%\Bimwright`, Autodesk
  ApplicationPlugins/Startup folders, Windows/Program Files, `.ssh`, and MCP client
  config directories such as `.claude`, `.cursor`, `.codex`, `.gemini`, Claude app
  data). `dwg_inspect_lisp` validates read paths (`.lsp`/`.fas`/`.vlx`/`.mnl`), and
  `dwg_attach_image` refuses ADS/reparse points and mapped network drives.
- **Inline capture reads:** the gateway validates capture file paths with
  `ExportPathPolicy` (confined to the requested `output_path` or the default captures
  directory), rejects symlinks and streams reads within a bounded 8 MiB cap.

### Configuration file fail-closed

- If `dwgmcp.config.json` exists but is unreadable, empty, malformed JSON, has
  trailing content, duplicate keys, non-object root, or non-boolean security flags,
  the gateway starts **fail-closed**: read-only with `send_code`, ToolBaker, LAN bind,
  change history, and update checks locked off (overriding env/CLI attempts to re-enable
  them). `dwg_health` reports `config.code = "CONFIG_CORRUPT"` and blocked tools include
  `CONFIG_CORRUPT:` until the file is fixed or removed.

### Secret masking and diagnostic redaction

- `SecretMasker` redacts API keys (`sk-*`, `AKIA*`/`ASIA*`, `gh[pousr]_*`/`github_pat_*`),
  Bearer tokens, `authorization:` headers, full multiline/JSON-escaped/truncated PEM
  private key blocks, and JSON/escaped-JSON/unquoted credential fields (`password`,
  `auth_token`, `token`, `access_token`, `refresh_token`, `secret`, `client_secret`,
  `api_key`).
- `ErrorSanitizer` strips Windows/UNC/Unix absolute paths and CAD drawing filenames from
  wire errors and shared diagnostic logs (`dwg-mcp.log`). See [PRIVACY.md](PRIVACY.md)
  for local storage and outbound update-check controls.

### Batch, ToolBaker and argument validation

- **`dwg_batch_execute` and ToolBaker:** every batch subcommand is validated against
  active toolsets and session policy before dispatch (`TOOL_DISABLED` /
  `TOOLBAKER_DISABLED`), blocking server-only commands, `apply_bake`,
  `list_baked_tools`, `run_baked_tool`, `batch_execute` and `run_lisp` regardless of
  case or whitespace. Restrictive gateway runtime flags are forwarded to the plugin
  as tighten-only policy.
- **Argument validation:** `ToolArgumentGuard` rejects unknown top-level keys on all
  non-read-only tools and rejects safety/scope-like unknown keys on read-only tools
  with `INVALID_ARGUMENT` before dispatch, logging only key names (never values).

## Reporting a vulnerability

Avoid public issues for reports containing credentials, private drawings or exploit
details. Report vulnerabilities privately using
[GitHub Private Vulnerability Reporting](https://github.com/bimwright/dwg-mcp/security/advisories/new)
(Security tab -> Report a vulnerability).

Include the gateway/plugin versions and build identities, AutoCAD year,
reproduction steps, expected and actual behavior, and the affected trust boundary.
Use a disposable drawing and remove private project data from attachments.
