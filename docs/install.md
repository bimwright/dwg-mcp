# Installation, Upgrade, and Uninstall

`dwg-mcp` ships as a Windows Setup (`.exe`, see [Windows Setup](#windows-setup-exe)) and a Setup ZIP with the same files: a self-contained .NET 10 MCP server (`dwg-mcp.exe`) and version-specific AutoCAD plugins (`Bimwright.Dwg.bundle`).

## Setup ZIP (Recommended)

Download the latest release ZIP and its `.sha256` checksum from [GitHub Releases](https://github.com/bimwright/dwg-mcp/releases/latest). Release Setup ZIPs since `v2.1.1` pack prebuilt plugins for all 6 AutoCAD years (`2022-2027`). Verify `packedAutocadYears` in the downloaded ZIP's `manifest.json` and `PackageContents.xml`, and check release notes for host years verified live.

```powershell
$tag = (Invoke-RestMethod https://api.github.com/repos/bimwright/dwg-mcp/releases/latest).tag_name
$zip = "$env:TEMP\DwgMcp.Setup-$tag-win-x64.zip"
$dir = "$env:TEMP\DwgMcp.Setup-$tag-win-x64"
Invoke-WebRequest "https://github.com/bimwright/dwg-mcp/releases/download/$tag/DwgMcp.Setup-$tag-win-x64.zip" -OutFile $zip
Invoke-WebRequest "https://github.com/bimwright/dwg-mcp/releases/download/$tag/DwgMcp.Setup-$tag-win-x64.zip.sha256" -OutFile "$zip.sha256"
$expected = ((Get-Content "$zip.sha256" -Raw).Trim() -split '\s+')[0]
if ($expected -notmatch '^[a-fA-F0-9]{64}$' -or (Get-FileHash $zip -Algorithm SHA256).Hash -ne $expected) { throw 'Setup ZIP checksum mismatch' }
if (Test-Path -LiteralPath $dir) { throw 'Use a fresh extraction directory; existing files were preserved.' }
Expand-Archive $zip -DestinationPath $dir

# Preview first, then install (use -Client none to skip MCP client edits):
powershell -ExecutionPolicy Bypass -File "$dir\install.ps1" -WhatIf -Years 2024 -Client none -SetupZip $zip -ReleaseTag $tag
powershell -ExecutionPolicy Bypass -File "$dir\install.ps1" -Years 2024 -Client none -SetupZip $zip -ReleaseTag $tag
```

What `install.ps1` does:

- Detects installed AutoCAD years (where `acad.exe` exists) and installs every matching packed year; `-Years 2024,2025,2026` selects an explicit list, and only those years change.
- Requires AutoCAD to be closed; caught errors trigger hash-verified recovery of recorded server, plugin, and client-config replacements, reporting retained backup paths if restoration is incomplete.
- Deploys `%APPDATA%\Autodesk\ApplicationPlugins\Bimwright.Dwg.bundle\` (removing stale bundles with the same ProductCode) and installs the server at the fixed path `%LOCALAPPDATA%\Bimwright\dwg-mcp\server\current\dwg-mcp.exe`.
- Seeds `%LOCALAPPDATA%\Bimwright\dwg-mcp\dwgmcp.config.json` with `"toolsets": ["all"]` on a fresh install; an existing `toolsets` key is preserved.
- Configures only the MCP clients named with `-Client <names>` (`all` = every detected client; omitting `-Client` or `none` changes no client config and reports the detected clients and the server path instead). Claude Desktop uses the `.mcpb` extension, not `-Client`. Config edits preserve JSONC comments and keep unique `.bak` backups. Existing Codex entries receive command-only repoints so args, env, and other TOML tables survive. Entry name is `dwg-mcp`.

Restart AutoCAD and configured MCP clients after installation.

### For agents: `-Inspect`, `-ResultPath` and exit codes

`install.ps1 -Inspect -ResultPath $env:TEMP\dwg-mcp-plan.json` reports the AutoCAD years found, the years in the package, what is installed now, the MCP clients found and the install plan, and changes nothing. Every run with `-ResultPath <file>` writes a JSON result (schema `bimwright.install/v1`) with per-plug-in, server and client outcomes and `next_steps`. Keep the result file outside the Setup folder: a file left there fails the next install's package check, so a path inside it is refused with exit 2 and no result file. The exit code says what happened:

| Code | Meaning |
|---|---|
| 0 | Done (also `-Inspect` and `-WhatIf`) |
| 1 | Unexpected error, or a parameter PowerShell could not bind (no result file); run `-Inspect` |
| 2 | Invalid arguments: `uninstall-all.ps1` without `-Yes` (the result lists the plan), a client named in `-Client` that cannot be configured, or a result path inside the Setup folder; nothing changed |
| 10 | AutoCAD is running; close it, nothing changed |
| 11 | Blocked by the machine (machine-wide copy, foreign folder, two data roots, a server still running from the pre-rename data root); nothing changed |
| 20 | The setup ZIP is damaged or incomplete; nothing changed |
| 30 | No AutoCAD year to install, or `-Years` names a year this package does not ship; nothing changed |
| 40 | Partly done; see the result file |
| 50 | Failed and rolled back; nothing changed |
| 60 | Failed and the rollback was incomplete; see the result file |

The same flow for agents is in `AGENTS.md` inside the Setup ZIP.

## Windows Setup (.exe)

From v2.6.1, `DwgMcp.Setup-v<version>-win-x64.exe` is the same package with a wizard in front. Every step is done by the `install.ps1` and `uninstall-all.ps1` described on this page, so the result, the checks and the rollback are the same.

1. Compare the file with its `.sha256` asset: `Get-FileHash .\DwgMcp.Setup-v<version>-win-x64.exe`. The file is not code-signed yet, so Windows SmartScreen may show a warning.
2. Close AutoCAD and run the file as your normal Windows user. It needs no administrator rights.
3. Choose the AutoCAD versions to add or update. A version you leave unticked stays as it is. If it already has dwg-mcp, its older plug-in then runs with the newer server, and some tools may not work there until you update it too.
4. Tick the AI apps to connect. None is ticked for you, and an app that already starts this server needs no tick. Claude Desktop uses the [`.mcpb` extension](#claude-desktop-extension-mcpb) instead.
5. Check the plan and click **Install**. Nothing changes before that. The last page says what is left to do; "installed" does not mean that AutoCAD and your AI app are connected yet, so finish with the verification step of the [README quick start](../README.md#quick-start).

**Update:** run the newer `.exe`, or let an agent run the newer ZIP. Both update the same installation.

**Remove:** open **Windows Settings > Apps > Installed apps > dwg-mcp > Uninstall**. The downloaded `.exe` is not needed. It removes the same parts as `uninstall-all.ps1 -Yes` and asks whether to keep your settings and history; keeping them is the default.

Switches for an unattended run, for example by an IT administrator for the signed-in user:

| Command | Effect |
|---|---|
| `DwgMcp.Setup-v<version>-win-x64.exe /VERYSILENT /SUPPRESSMSGBOXES` | Install for every detected AutoCAD version; connect no AI app |
| `... /YEARS=2025,2026` | Only these AutoCAD versions; another one that already has dwg-mcp stays as it is |
| `... /CLIENTS=codex,vscode` | Also connect these AI apps, with the names `install.ps1 -Client` takes |
| `... /LOG="C:\path\setup.log"` | Write the log there instead of `%TEMP%` |
| `"%LOCALAPPDATA%\Bimwright\dwg-mcp\setup\unins000.exe" /VERYSILENT /SUPPRESSMSGBOXES` | Remove dwg-mcp and keep user data; add `/PURGE` to delete user data too |

A silent install that cannot finish (AutoCAD is open, an AI app cannot be configured) ends with a non-zero exit code and changes nothing. A silent removal also changes nothing while AutoCAD is open; if another program still uses a file, it removes the rest, ends with a non-zero exit code and stays in Installed apps, so run it again after closing that program. AI agents should keep using the ZIP, which reports a JSON result.

## Upgrade

1. Close AutoCAD and all MCP clients connected to `dwg-mcp`.
2. Download the reviewed release tag ZIP and verify its `.sha256` sidecar.
3. Preview with `-WhatIf`, then run `install.ps1` in place with the same year and client scope.

The server path stays `%LOCALAPPDATA%\Bimwright\dwg-mcp\server\current\dwg-mcp.exe`, and the installer preserves settings, ToolBaker data, and captures. Ambiguous legacy/current data roots stop without merging; a committed DWG migration marker permits retaining both separately. Uninstall is not an upgrade rollback.

## Uninstall

If you installed with the Windows Setup, use **Windows Settings > Apps > Installed apps > dwg-mcp**. The script below works for both kinds of installation and removes that entry as well.

Run `uninstall.ps1` from the Setup ZIP to remove the AutoCAD bundle, server copies, discovery files, and caches under `%LOCALAPPDATA%\Bimwright\dwg-mcp\`. User settings, config, logs, and captures are preserved unless you pass `-Purge`.

`uninstall.ps1` (same as `uninstall-all.ps1`) also removes the `dwg-mcp` entry from every MCP client that has one, Claude Desktop included; other entries stay. When a client CLI is missing or fails, the entry is removed from the config file directly; an entry that still cannot be removed is reported with exit 40. It asks for nothing: without `-Yes` it lists the plan and changes nothing. `install.ps1 -Uninstall` removes only the plug-in and keeps the server, so client entries keep working; `-Uninstall -Years 2024` removes only that year.

## NuGet (Gateway Only)

```powershell
dotnet tool install --global Bimwright.Dwg.Server --version 2.6.1
```

This installs only the framework-dependent gateway (requires .NET 10). Install the matching AutoCAD plugins from the Setup ZIP separately.

## Claude Desktop Extension (MCPB)

Download `dwg-mcp-desktop-2.6.1.mcpb` and its `.sha256` checksum from the same release as Setup ZIP, then install it in Claude Desktop via **Settings > Extensions > Advanced settings**.

- Install Setup ZIP with `-Client none` first so you do not create duplicate manual and extension registrations.
- The extension launches the exact `dwg-mcp.exe` installed by the matching 2.6.1 Setup ZIP (verified by SHA-256) and does not fall back to a NuGet or PATH copy.

## Build From Source (Developer)

All six AutoCAD plugin shells (2022-2027) compile against Autodesk's `AutoCAD.NET` NuGet reference packages without AutoCAD installed (requires .NET 8 and .NET 10 SDKs). Autodesk DLLs are compile-time only and are never redistributed.

```powershell
git clone https://github.com/bimwright/dwg-mcp.git
cd dwg-mcp
dotnet build src/Bimwright.Dwg.sln
powershell -ExecutionPolicy Bypass -File .\scripts\install.ps1 -Years 2024
```

Package the Setup ZIP, then the Windows Setup from the same files:

```powershell
pwsh -NoProfile -File .\scripts\package-client-setup.ps1 -Config Release
pwsh -NoProfile -File .\scripts\package-windows-setup.ps1
pwsh -NoProfile -File .\tests\installer\verify-windows-setup.ps1 -Setup .\build\client-setup\DwgMcp.Setup-v<x.y.z>-win-x64.exe
```

`package-windows-setup.ps1` needs [Inno Setup](https://jrsoftware.org/isinfo.php) 6.5.2 or a later 6.x. It builds the Windows Setup from the stage folder that `package-client-setup.ps1` left behind, so run it right after that script; the `.exe` and the ZIP of a release must come from the same run. `verify-windows-setup.ps1` installs into a disposable profile but registers the Installed apps name of that `.exe` for a moment; on a machine you use, build a second `.exe` with `-OutputDir <temp> -AppId <test name>` and pass the same `-AppId` and `-Stage` to the verifier. The wizard (`scripts/windows-setup/`) holds no install logic: change `install.ps1` or `uninstall-all.ps1` instead.

`NETLOAD` remains available inside AutoCAD for loading Debug builds directly.
