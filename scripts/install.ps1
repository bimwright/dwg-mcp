#Requires -Version 5.1
<#
.SYNOPSIS
  Install, update or uninstall the dwg-mcp AutoCAD plugin bundle and MCP server.

.DESCRIPTION
  In a client setup ZIP, this script installs:
    - the plugin bundle (bundle/) into
      %APPDATA%\Autodesk\ApplicationPlugins\Bimwright.Dwg.bundle for every
      installed AutoCAD 2022-2027 that the package ships (a year counts when
      its acad.exe exists and the package has a Contents\<year> payload)
    - the self-contained MCP server from server/ at the fixed path
      %LOCALAPPDATA%\Bimwright\dwg-mcp\server\current\dwg-mcp.exe
    - a default %LOCALAPPDATA%\Bimwright\dwg-mcp\dwgmcp.config.json with
      toolsets=["all"] (skipped when the file already sets toolsets)

  It changes MCP client configs only for the clients named with -Client
  (BW-INSTALL-001): without -Client it reports the detected clients and the
  server path to configure. Config edits are minimal text edits (JSONC comments
  survive) with a <config>.bak backup first; custom launchers and legacy
  bimwright-dwg* entries are reported but never replaced. Updating keeps the
  server path, so configured clients only need a restart.

  -Inspect reports the machine state and the install plan without changing
  anything. -ResultPath writes a JSON result (schema bimwright.install/v1);
  the exit code says what happened: 0 ok, 1 error, 2 invalid arguments,
  10 AutoCAD running, 11 blocked, 20 package invalid, 30 no compatible
  AutoCAD year, 40 partial, 50 failed and rolled back, 60 needs repair.

  Every replacement is recorded and rolled back on error. Other bundles
  carrying dwg-mcp's ProductCode (Bimwright-era copies) are removed; a
  machine-wide copy under %ProgramData% blocks the install. With -Years
  only those AutoCAD years change: another year already in the bundle keeps its
  plug-in, with a warning when it does not match the new server. Without -Years
  every year in the bundle is replaced from the package, or removed with a
  warning when the package does not ship it. The installed bundle is verified
  against the package and the server is started once
  with --help.

  From the repo (no bundle/ beside this script) it deploys
  src\plugin-acad<YY>\bin\<Config>\<tfm> for the selected -Years/-Version.

.PARAMETER SourceDir
  Setup root or plugin source directory. Defaults to the current setup root
  when bundle/ or server/ exists beside this script.

.PARAMETER Years
  AutoCAD years to install or update, as a comma list (2022-2027). Other years
  are left as they are. Omitted: every detected AutoCAD the package ships and
  every year already in the bundle. With -Uninstall, removes only those years.

.PARAMETER Uninstall
  Remove the Bimwright.Dwg plugin bundle (and stale bundles with the same
  ProductCode). The server and user data stay; use uninstall-all.ps1 for a
  full removal.

.PARAMETER Client
  MCP clients to configure after installing: a comma list of client names
  (claude, codex, grok, cursor, vscode, ...), or 'all' (alias 'auto') for
  every detected client. Omitted or 'none': no client config is changed.
  Claude Desktop uses the .mcpb extension instead. Every edit is previewed
  under -WhatIf and backed up to <config>.bak first. With -Uninstall, removes
  the dwg-mcp entry from the named clients.

.PARAMETER Inspect
  Report the machine state and the install plan; change nothing.

.PARAMETER ResultPath
  Write the result as JSON (schema bimwright.install/v1) to this file.

.PARAMETER PruneOldServers
  Remove legacy version-named server copies (for example 1.0.0\) beside
  current\ after a successful install. Repoint clients that still use them
  first.

.PARAMETER SetupZip
  Verify this release ZIP and its matching .sha256 sidecar, and bind the
  extracted manifest to it. Requires -ReleaseTag with the exact reviewed tag.

.PARAMETER ReleaseTag
  Exact v-prefixed release tag for -SetupZip; never resolves another release.

.EXAMPLE
  pwsh .\install.ps1 -Inspect -ResultPath $env:TEMP\dwg-mcp-plan.json
  pwsh .\install.ps1 -WhatIf
  pwsh .\install.ps1                        # bundle and server; no client config change
  pwsh .\install.ps1 -Client cursor,claude  # also configure these clients
  pwsh .\install.ps1 -Years 2024            # repo build: deploy acad24 bin output
  pwsh .\install.ps1 -Uninstall -Client cursor
#>
[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [string]$SourceDir,
    [switch]$Uninstall,
    [object[]]$Years,   # 2022-2027; validated by Resolve-YearsArgument
    [ValidateSet("2022", "2023", "2024", "2025", "2026", "2027")]
    [string]$Version,   # legacy single-year alias for -Years
    [ValidateSet('Debug', 'Release')][string]$Config = 'Debug',
    [string[]]$Client = @(),   # validated by Resolve-ClientArgument
    [string]$ServerInstallRoot,
    [string]$SetupZip,
    [string]$ReleaseTag,
    [switch]$PruneOldServers,
    [switch]$Inspect,
    [string]$ResultPath
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'install-contract.ps1')
$script:bwResult = New-BwInstallResult 'dwg-mcp' $(if ($Inspect) { 'inspect' } elseif ($Uninstall) { 'uninstall' } else { 'install' })
# Every terminating error ends here: record it, write -ResultPath, exit with its code.
trap { Complete-BwInstallFailure $_ $ResultPath }
Assert-BwResultPathOutside $PSScriptRoot
. (Join-Path $PSScriptRoot 'plugin-payload.ps1')
. (Join-Path $PSScriptRoot 'setup-validation.ps1')
if ([bool]$SetupZip -ne [bool]$ReleaseTag) { throw (New-BwInstallError 'invalid_arguments' 'INVALID_ARGUMENT' 'Use -SetupZip and -ReleaseTag together for a pinned release.') }
if ($Inspect -and $Uninstall) { throw (New-BwInstallError 'invalid_arguments' 'INVALID_ARGUMENT' 'Use -Inspect without -Uninstall.') }

$bundleName = 'Bimwright.Dwg.bundle'
$bundleTargetRoot = Join-Path $env:APPDATA "Autodesk\ApplicationPlugins\$bundleName"
$machineBundleTarget = Join-Path $env:ProgramData "Autodesk\ApplicationPlugins\$bundleName"
# Product identity: every Bimwright.Dwg bundle carries this ProductCode.
$DwgMcpProductCode = '{8A3F7B2D-1C4E-4D5F-9A6B-7E8C9D0F1A2B}'

# AutoCAD release series <-> calendar year (same map PackageContents.xml uses).
$YearSeries = @{
    2022 = 'R24.1'; 2023 = 'R24.2'; 2024 = 'R24.3'
    2025 = 'R25.0'; 2026 = 'R25.1'; 2027 = 'R26.0'
}
$YearTfm = @{
    2022 = 'net48'; 2023 = 'net48'; 2024 = 'net48'
    2025 = 'net8.0-windows'; 2026 = 'net8.0-windows'; 2027 = 'net10.0-windows'
}

$hasSetupLayout = $false
if (-not $SourceDir) {
    $hasSetupLayout = (Test-Path (Join-Path $PSScriptRoot 'bundle')) -or (Test-Path (Join-Path $PSScriptRoot 'server'))
    if ($hasSetupLayout) {
        $SourceDir = $PSScriptRoot
    }
}
if ($SourceDir -and (Test-Path $SourceDir)) {
    $SourceDir = (Resolve-Path $SourceDir).Path
}
if ($SourceDir) {
    $hasSetupLayout = (Test-Path (Join-Path $SourceDir 'bundle')) -or (Test-Path (Join-Path $SourceDir 'server'))
}

$bundleSourceDir = if ($SourceDir -and (Test-Path (Join-Path $SourceDir 'bundle'))) {
    Join-Path $SourceDir 'bundle'
} else {
    $null
}
$serverSourceDir = if ($SourceDir -and (Test-Path (Join-Path $SourceDir 'server'))) {
    Join-Path $SourceDir 'server'
} else {
    $null
}

$manifestPath = if ($SourceDir) { Join-Path $SourceDir 'manifest.json' } else { $null }
$manifest = $null
$setupVersion = 'dev'
if ($manifestPath -and (Test-Path $manifestPath)) {
    try {
        $manifest = Get-Content -Raw -Path $manifestPath | ConvertFrom-Json
        if ($manifest.version) { $setupVersion = [string]$manifest.version }
    } catch {
        throw (New-BwInstallError 'package_invalid' 'PACKAGE_INVALID' ("[setup] could not parse manifest.json: {0}" -f $_.Exception.Message))
    }
}
if ($setupVersion -notmatch '^v?\d+\.\d+\.\d+(?:[-+][A-Za-z0-9.-]+)?$' -and $setupVersion -ne 'dev') {
    throw (New-BwInstallError 'package_invalid' 'PACKAGE_INVALID' '[setup] Invalid version in manifest.json.')
}

# Fixed path for every version: MCP clients are configured once and an update
# only replaces the files behind it.
if (-not $ServerInstallRoot) {
    $ServerInstallRoot = Join-Path $env:LOCALAPPDATA 'Bimwright\dwg-mcp\server\current'
}

# A year counts only when acad.exe exists: registry keys can survive uninstalls.
function Get-InstalledAutoCadYears([string]$RegistryRoot = 'HKLM:\SOFTWARE\Autodesk\AutoCAD', [string]$ProgramFilesRoot = $env:ProgramFiles) {
    $detected = @()
    foreach ($year in 2022..2027) {
        $candidates = @()
        $seriesKey = Join-Path $RegistryRoot $script:YearSeries[$year]
        if (Test-Path -LiteralPath $seriesKey) {
            foreach ($sub in Get-ChildItem -LiteralPath $seriesKey -ErrorAction SilentlyContinue) {
                $location = (Get-ItemProperty -LiteralPath $sub.PSPath -ErrorAction SilentlyContinue).AcadLocation
                if ($location) { $candidates += (Join-Path $location 'acad.exe') }
            }
        }
        if ($ProgramFilesRoot) { $candidates += (Join-Path $ProgramFilesRoot "Autodesk\AutoCAD $year\acad.exe") }
        if (@($candidates | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf }).Count) { $detected += $year }
    }
    return $detected
}

# --- bundle manifest (PackageContents.xml) -------------------------------

# Unreadable or foreign manifests belong to someone else: return $null, never throw.
function Read-BundleManifest([string]$BundleDir) {
    $xmlPath = Join-Path $BundleDir 'PackageContents.xml'
    if (-not (Test-Path -LiteralPath $xmlPath -PathType Leaf)) { return $null }
    try { [xml]$xml = [IO.File]::ReadAllText($xmlPath) } catch { return $null }
    $code = $null
    try { $code = [string]$xml.ApplicationPackage.ProductCode } catch { return $null }
    $modules = @()
    try {
        foreach ($entry in @($xml.ApplicationPackage.Components.ComponentEntry)) {
            $mod = [string]$entry.ModuleName
            if (-not $mod) { continue }
            if ($mod -match '(\d{4})[\\/][^\\/]+\.dll') { $modules += [int]$Matches[1] }
        }
    } catch { return $null }
    return [pscustomobject]@{
        Path = $xmlPath
        ProductCode = if ($code) { $code.Trim().Trim('{', '}').ToLowerInvariant() } else { $null }
        Years = $modules
    }
}

# Years a bundle carries: Contents\<year> payload folders and manifest
# components. Rollback backups (<year>.dwgmcp-rollback-*) never match.
function Get-BundleYears([string]$BundleDir) {
    $years = @()
    $contents = Join-Path $BundleDir 'Contents'
    if (Test-Path -LiteralPath $contents -PathType Container) {
        $years += @(Get-ChildItem -LiteralPath $contents -Directory | Where-Object { $_.Name -match '^\d{4}$' } | ForEach-Object { [int]$_.Name })
    }
    $m = Read-BundleManifest $BundleDir
    if ($m) { $years += @($m.Years) }
    return @($years | Sort-Object -Unique)
}

# ProductCode-shaped check: our GUID regardless of brace/case formatting.
function Test-DwgMcpBundle([string]$BundleDir) {
    $m = Read-BundleManifest $BundleDir
    return ($null -ne $m -and $m.ProductCode -eq $DwgMcpProductCode.Trim('{}').ToLowerInvariant())
}

# Other bundles carrying our ProductCode (Bimwright-era copies, stray
# duplicates). Two bundles with one ProductCode are undefined for AutoCAD.
function Get-DuplicateBundleItems([string]$KeepBundle) {
    $roots = @((Split-Path -Parent $bundleTargetRoot))
    $found = @()
    $keep = [IO.Path]::GetFullPath($KeepBundle).TrimEnd('\')
    foreach ($root in $roots) {
        if (-not (Test-Path -LiteralPath $root -PathType Container)) { continue }
        foreach ($dir in Get-ChildItem -LiteralPath $root -Directory -Filter '*.bundle' -ErrorAction SilentlyContinue) {
            if ([IO.Path]::GetFullPath($dir.FullName).TrimEnd('\') -eq $keep) { continue }
            if (Test-DwgMcpBundle $dir.FullName) { $found += $dir.FullName }
        }
    }
    return $found
}

# A machine-wide bundle with the same ProductCode would shadow or be shadowed
# by the per-user one, and a per-user installer cannot remove it.
function Find-MachineWideDuplicates {
    $found = @()
    $machineRoot = Split-Path -Parent $machineBundleTarget
    if (Test-Path -LiteralPath $machineRoot -PathType Container) {
        foreach ($dir in Get-ChildItem -LiteralPath $machineRoot -Directory -Filter '*.bundle' -ErrorAction SilentlyContinue) {
            if (Test-DwgMcpBundle $dir.FullName) { $found += $dir.FullName }
        }
    }
    return $found
}

# The host year a PackageContents.xml component is for; 0 when it names none.
function Get-ComponentYear($Component) {
    if ([string]$Component.ComponentEntry.ModuleName -match '(\d{4})[\\/][^\\/]+\.dll') { return [int]$Matches[1] }
    return 0
}

# Write a PackageContents.xml covering $coverYears to $OutPath, from a
# template (the package's own manifest when present, else the repo's
# scripts\PackageContents.xml). XmlWriter to file keeps the utf-8
# declaration honest - StringWriter would mislabel it utf-16.
# With $KeepYears, only those years come from $ExistingPath, as it has them.
function Save-BundleManifest([string]$OutPath, [int[]]$CoverYears, [string]$TemplatePath, [string]$ExistingPath, [int[]]$KeepYears = @()) {
    [xml]$xml = Get-Content -LiteralPath $TemplatePath -Raw
    if ($ExistingPath -and [IO.File]::Exists($ExistingPath)) {
        [xml]$existing = [IO.File]::ReadAllText($ExistingPath)
        $existingYears = @($existing.ApplicationPackage.Components | ForEach-Object { Get-ComponentYear $_ })
        foreach ($component in @($xml.ApplicationPackage.Components)) {
            $year = Get-ComponentYear $component
            if ($KeepYears -contains $year -and $existingYears -contains $year) { [void]$xml.ApplicationPackage.RemoveChild($component) }
        }
        foreach ($component in @($existing.ApplicationPackage.Components)) {
            if ($KeepYears.Count -and $KeepYears -notcontains (Get-ComponentYear $component)) { continue }
            $module = [string]$component.ComponentEntry.ModuleName
            if ($module -match '(\d{4})[\\/][^\\/]+\.dll' -and $CoverYears -contains [int]$Matches[1] -and
                @($xml.ApplicationPackage.Components | Where-Object { [string]$_.ComponentEntry.ModuleName -eq $module }).Count -eq 0) {
                $imported = $xml.ImportNode($component, $true)
                # Releases before 2.5.3 wrote AutoCAD, which Civil 3D, Plant 3D and other verticals do not load.
                foreach ($requirements in @($imported.SelectNodes('RuntimeRequirements[@Platform="AutoCAD"]'))) { $requirements.SetAttribute('Platform', 'AutoCAD*') }
                [void]$xml.ApplicationPackage.AppendChild($imported)
            }
        }
    }
    $toRemove = @()
    foreach ($comp in @($xml.ApplicationPackage.Components)) {
        $mod = [string]$comp.ComponentEntry.ModuleName
        $year = 0
        if ($mod -match '(\d{4})[\\/][^\\/]+\.dll') { $year = [int]$Matches[1] }
        if ($CoverYears -notcontains $year) { $toRemove += $comp }
    }
    foreach ($comp in $toRemove) { [void]$xml.ApplicationPackage.RemoveChild($comp) }
    $settings = New-Object Xml.XmlWriterSettings
    $settings.Encoding = New-Object Text.UTF8Encoding($false)
    $writer = [Xml.XmlWriter]::Create($OutPath, $settings)
    try { $xml.Save($writer) } finally { $writer.Dispose() }
}

# --- rollback transaction -------------------------------------------------

# Every backup is beside its target. Never delete a caller-supplied directory
# unless it is a recorded target of this transaction or our unique staging area.
function Remove-InstallPath([string]$Path) {
    $full = [IO.Path]::GetFullPath($Path)
    Assert-SetupPlainPath $full
    $allowed = @($script:installStage)
    foreach ($change in $script:installChanges) { $allowed += $change.Path; $allowed += $change.Backup }
    if ($full -notin $allowed -or $full.TrimEnd('\') -eq [IO.Path]::GetPathRoot($full).TrimEnd('\')) {
        throw "Refusing cleanup outside this install transaction: $full"
    }
    if (Test-Path -LiteralPath $full) { Remove-Item -LiteralPath $full -Recurse -Force }
}

function Set-InstallPath([string]$Source, [string]$Destination) {
    $full = [IO.Path]::GetFullPath($Destination)
    Assert-SetupPlainPath $Source
    Assert-SetupPlainPath $full
    if ($full.TrimEnd('\') -eq [IO.Path]::GetPathRoot($full).TrimEnd('\')) { throw 'Cannot install into a drive root.' }
    New-InstallParent (Split-Path -Parent $full)
    $backup = $null
    $snapshot = @()
    $inPlace = $false
    if (Test-Path -LiteralPath $full) {
        $snapshot = @(Get-InstallSnapshot $full)
        $backup = $full + '.dwgmcp-rollback-' + [guid]::NewGuid().ToString('N')
        try { Move-Item -LiteralPath $full -Destination $backup -ErrorAction Stop }
        catch {
            # A client that starts the server with server\current as its working
            # directory (Claude Desktop) holds that folder: it cannot be renamed or
            # deleted while the server runs, but the files in it can move
            # (IC-HST-03). Keep the folder and swap its content instead.
            if (-not [IO.Directory]::Exists($full) -or (Test-Path -LiteralPath $backup)) { throw }
            Move-DirectoryContents $full $backup
            $inPlace = $true
        }
    }
    $script:installChanges.Add([pscustomobject]@{Path=$full;Backup=$backup;Snapshot=$snapshot;InPlace=$inPlace})
    if ($inPlace) {
        Move-DirectoryContents $Source $full
        [IO.Directory]::Delete($Source)
    } else {
        Move-Item -LiteralPath $Source -Destination $full
    }
}

# Moves every entry of $From into $To one by one; a running server exe can be
# renamed even when its folder cannot. On failure the entries already moved go
# back, a $To created here is removed again, and the error is rethrown.
function Move-DirectoryContents([string]$From, [string]$To) {
    Assert-SetupPlainPath $From
    Assert-SetupPlainPath $To
    $created = -not (Test-Path -LiteralPath $To)
    New-Item -ItemType Directory -Path $To -Force | Out-Null
    $moved = @()
    try {
        foreach ($entry in @([IO.Directory]::GetFileSystemEntries($From))) {
            Assert-SetupPlainPath $entry
            $target = Join-Path $To ([IO.Path]::GetFileName($entry))
            Move-Item -LiteralPath $entry -Destination $target -ErrorAction Stop
            $moved += ,@($entry, $target)
        }
    } catch {
        for ($i = $moved.Count - 1; $i -ge 0; $i--) {
            try { Move-Item -LiteralPath $moved[$i][1] -Destination $moved[$i][0] -ErrorAction Stop } catch { Write-Warning "Could not move $($moved[$i][1]) back: $_" }
        }
        if ($created -and -not @([IO.Directory]::GetFileSystemEntries($To)).Count) { [IO.Directory]::Delete($To) }
        throw
    }
}

# Create a missing parent chain and record each directory it creates: a failed
# first install removes them again once empty, so a retry does not meet an
# unowned Contents\ folder and stop as a foreign bundle (IC-LAY-02).
function New-InstallParent([string]$Directory) {
    $created = @()
    $dir = $Directory
    while ($dir -and -not (Test-Path -LiteralPath $dir)) { $created += $dir; $dir = Split-Path -Parent $dir }
    New-Item -ItemType Directory -Path $Directory -Force | Out-Null
    if ($null -eq $script:installChanges) { return }
    for ($i = $created.Count - 1; $i -ge 0; $i--) { $script:installChanges.Add([pscustomobject]@{Kind='CreatedDir'; Path=$created[$i]; Backup=$null}) }
}

# Uninstall has no transaction: a locked file must not stop the run half way.
# Record it; the result reports the year as failed and the run as partial.
function Remove-UninstallPath([string]$Path) {
    try { Remove-Item -LiteralPath $Path -Recurse -Force }
    catch { Add-BwResultItem 'errors' ([ordered]@{ code = 'REMOVE_FAILED'; message = "Could not fully remove ${Path}: $($_.Exception.Message)" }) }
}

function Move-ToRollback([string]$Path) {
    $full = [IO.Path]::GetFullPath($Path)
    Assert-SetupPlainPath $full
    $snapshot = @(Get-InstallSnapshot $full)
    $backup = $full + '.dwgmcp-rollback-' + [guid]::NewGuid().ToString('N')
    Move-Item -LiteralPath $full -Destination $backup
    $script:installChanges.Add([pscustomobject]@{Path=$full;Backup=$backup;Snapshot=$snapshot})
}

function Get-InstallSnapshot([string]$Path) {
    Assert-SetupPlainPath $Path
    if ([IO.File]::Exists($Path)) { return 'file|' + (Get-SetupSha256 $Path) }
    $prefix = [IO.Path]::GetFullPath($Path).TrimEnd('\') + '\'
    foreach ($file in @(Get-SetupFiles $Path | Sort-Object)) { $file.Substring($prefix.Length) + '|' + (Get-SetupSha256 $file) }
}

function Assert-InstallSnapshot([string]$Path, [object[]]$Snapshot) {
    if ((@(Get-InstallSnapshot $Path) -join "`n") -cne ($Snapshot -join "`n")) { throw "Recovery checksum mismatch; preserve both target and backup: $Path" }
}

# File snapshots do not move an active config out of place. Preserve bytes and
# attributes, and keep unique recovery copies until the whole install succeeds.
function Register-InstallFile([string]$Path) {
    if ($null -eq $script:installChanges) { return }
    $full = [IO.Path]::GetFullPath($Path)
    Assert-SetupPlainPath $full
    if (@($script:installChanges | Where-Object { $_.Kind -eq 'File' -and $_.Path -eq $full }).Count) { return }
    $backup = $null; $hash = $null; $attributes = $null
    if (Test-Path -LiteralPath $full) {
        if (-not [IO.File]::Exists($full)) { throw "Expected a config file: $full" }
        $backup = $full + '.dwgmcp-rollback-' + [guid]::NewGuid().ToString('N')
        Copy-Item -LiteralPath $full -Destination $backup
        $hash = Get-SetupSha256 $backup
        $attributes = [IO.File]::GetAttributes($full)
    }
    $script:installChanges.Add([pscustomobject]@{Kind='File';Path=$full;Backup=$backup;Hash=$hash;Attributes=$attributes})
}

function Write-InstallText([string]$Path, [string]$Text) {
    $full = [IO.Path]::GetFullPath($Path)
    Assert-SetupPlainPath $full
    Register-InstallFile $full
    New-Item -ItemType Directory -Path (Split-Path -Parent $full) -Force | Out-Null
    $temporary = $full + '.tmp-' + [guid]::NewGuid().ToString('N')
    try {
        [IO.File]::WriteAllText($temporary, $Text, (New-Object Text.UTF8Encoding($false)))
        if ([IO.File]::Exists($full)) { [IO.File]::Replace($temporary, $full, [System.Management.Automation.Language.NullString]::Value) }
        else { [IO.File]::Move($temporary, $full) }
    } finally { if ([IO.File]::Exists($temporary)) { Remove-Item -LiteralPath $temporary -Force } }
}

function Test-LegacyMigrationMarker([string]$OldRoot, [string]$NewRoot) {
    $path = Join-Path $NewRoot '.migrated-from-dwg-v1.json'
    Assert-SetupPlainPath $path
    if (-not [IO.File]::Exists($path)) { return $false }
    try { $marker = [IO.File]::ReadAllText($path) | ConvertFrom-Json } catch { return $false }
    return $marker.product -eq 'dwg-mcp' -and $marker.schema -eq 1 -and $marker.completed -eq $true -and
        $marker.legacy_root -eq [IO.Path]::GetFullPath($OldRoot) -and $marker.current_root -eq [IO.Path]::GetFullPath($NewRoot)
}

function Complete-LegacyMigration {
    if (-not $script:legacyRootRelocated) { return }
    $old = Join-Path $env:LOCALAPPDATA 'Bimwright\Dwg'
    $current = Join-Path $env:LOCALAPPDATA 'Bimwright\dwg-mcp'
    $path = Join-Path $current '.migrated-from-dwg-v1.json'
    if (Test-Path -LiteralPath $path) { throw "Migration marker already exists; retained without overwriting: $path" }
    Write-InstallText $path ([ordered]@{product='dwg-mcp';schema=1;completed=$true;legacy_root=[IO.Path]::GetFullPath($old);current_root=[IO.Path]::GetFullPath($current)} | ConvertTo-Json)
}

# Executables of dwg-mcp servers running from a folder under $Root. Such a
# server keeps the folder from being moved, and would keep writing its data
# there while it moves (IC-HST-03).
function Get-ServerProcessPathsUnder([string]$Root) {
    $prefix = [IO.Path]::GetFullPath($Root).TrimEnd('\') + '\'
    @(foreach ($process in @(Get-Process -Name 'dwg-mcp', 'Bimwright.Dwg.Server' -ErrorAction SilentlyContinue)) {
        $path = $null
        try { $path = $process.Path } catch { }
        if ($path -and $path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { $path }
    }) | Sort-Object -Unique
}

# Pre-rename installs kept every per-user file under %LOCALAPPDATA%\Bimwright\Dwg\.
# The product root is now %LOCALAPPDATA%\Bimwright\dwg-mcp\. The old tree is
# moved whole - a rename, never a copy - so data stays byte-identical, and its
# server\current lands exactly on the new server path. The rename is recorded
# as a Relocate entry so a failed install restores the old folder exactly;
# Remove-InstallPath never sees these entries, so neither root can be deleted
# by the transaction.
function Move-LegacyProductRoot {
    [CmdletBinding(SupportsShouldProcess = $true)]
    param([string]$LocalAppData = $env:LOCALAPPDATA)
    $oldRoot = Join-Path $LocalAppData 'Bimwright\Dwg'
    $newRoot = Join-Path $LocalAppData 'Bimwright\dwg-mcp'
    Assert-SetupPlainPath $oldRoot
    Assert-SetupPlainPath $newRoot
    if (-not (Test-Path -LiteralPath $oldRoot -PathType Container)) { return }
    if (Test-Path -LiteralPath $newRoot) {
        if (Test-LegacyMigrationMarker $oldRoot $newRoot) {
            Write-Host '[migrate] verified DWG migration marker; keeping current data and legacy recovery files separately.'
            return
        }
        throw (New-BwInstallError 'blocked' 'LEGACY_ROOT_CONFLICT' "Both $oldRoot and $newRoot exist. Move or remove one of them manually, then run the installer again - nothing was changed.")
    }
    $running = @(Get-ServerProcessPathsUnder $oldRoot)
    if ($running.Count) {
        Add-BwNextStep 'RESTART_CLIENT' "Close the MCP clients that run dwg-mcp from $oldRoot, then run the installer again."
        throw (New-BwInstallError 'blocked' 'LEGACY_ROOT_IN_USE' ("A dwg-mcp server is running from {0} ({1}), so that folder cannot be moved to {2}. Close the MCP clients that use dwg-mcp, then run the installer again - nothing was changed." -f $oldRoot, ($running -join ', '), $newRoot))
    }
    $closeHint = 'Close AutoCAD and any MCP clients using dwg-mcp, then run the installer again.'
    if (-not $PSCmdlet.ShouldProcess("$oldRoot -> $newRoot", 'Relocate legacy dwg-mcp data folder')) {
        Write-Host ("[migrate] preview move {0} -> {1}" -f $oldRoot, $newRoot)
        return
    }
    $familyParent = Split-Path -Parent $newRoot
    $createdFamilyParent = -not (Test-Path -LiteralPath $familyParent)
    New-Item -ItemType Directory -Path $familyParent -Force | Out-Null
    try {
        [IO.Directory]::Move($oldRoot, $newRoot)
    } catch {
        throw ("Could not move {0} to {1}: {2} {3} Nothing was changed." -f $oldRoot, $newRoot, $_.Exception.Message, $closeHint)
    }
    $script:installChanges.Add([pscustomobject]@{Kind='Relocate'; From=$oldRoot; To=$newRoot; CreatedParent=$(if ($createdFamilyParent) { $familyParent } else { $null })})
    $script:legacyRootRelocated = $true
    Write-Host ("[migrate] moved {0} -> {1}" -f $oldRoot, $newRoot)
}

function Undo-InstallChanges {
    $failures = @()
    $failedPaths = @()
    for ($i = $script:installChanges.Count - 1; $i -ge 0; $i--) {
        $change = $script:installChanges[$i]
        try {
            if ($change.PSObject.Properties['Kind'] -and $change.Kind -eq 'Relocate') {
                $prefix = $change.To.TrimEnd('\') + '\'
                if (@($failedPaths | Where-Object { $_ -and $_.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase) }).Count) {
                    throw "Relocated root retained at $($change.To) because it contains recovery data; do not merge it into $($change.From)."
                }
                Assert-SetupPlainPath $change.From
                Assert-SetupPlainPath $change.To
                if (Test-Path -LiteralPath $change.To) { [IO.Directory]::Move($change.To, $change.From) }
                # Roll back a family parent we created once it is empty again;
                # sibling products or pre-existing content keep it alive.
                if ($change.PSObject.Properties['CreatedParent'] -and $change.CreatedParent -and
                    (Test-Path -LiteralPath $change.CreatedParent -PathType Container) -and
                    @(Get-ChildItem -LiteralPath $change.CreatedParent -Force -ErrorAction SilentlyContinue).Count -eq 0) {
                    Remove-Item -LiteralPath $change.CreatedParent -Recurse -Force
                }
            } elseif ($change.PSObject.Properties['Kind'] -and $change.Kind -eq 'CreatedDir') {
                # Only an empty directory goes: anything left in it is someone's.
                if ((Test-Path -LiteralPath $change.Path -PathType Container) -and
                    @(Get-ChildItem -LiteralPath $change.Path -Force -ErrorAction SilentlyContinue).Count -eq 0) {
                    Remove-Item -LiteralPath $change.Path -Force
                }
            } elseif ($change.PSObject.Properties['Kind'] -and $change.Kind -eq 'File') {
                Assert-SetupPlainPath $change.Path
                if ($change.Backup) {
                    Assert-SetupPlainPath $change.Backup
                    if ((Get-SetupSha256 $change.Backup) -ne $change.Hash) { throw 'Recovery backup checksum mismatch; target was not overwritten.' }
                    if (-not [IO.File]::Exists($change.Path) -or (Get-SetupSha256 $change.Path) -ne $change.Hash) {
                        Copy-Item -LiteralPath $change.Backup -Destination $change.Path -Force
                    }
                    [IO.File]::SetAttributes($change.Path, $change.Attributes)
                    if ((Get-SetupSha256 $change.Path) -ne $change.Hash) { throw 'Restored file hash mismatch.' }
                    Remove-InstallPath $change.Backup
                } else { Remove-InstallPath $change.Path }
            } else {
                if ($change.Backup -and $change.PSObject.Properties['Snapshot']) { Assert-InstallSnapshot $change.Backup $change.Snapshot }
                if ($change.PSObject.Properties['InPlace'] -and $change.InPlace) {
                    # The folder stays (a client may run the server from it): swap the content back.
                    foreach ($entry in @([IO.Directory]::GetFileSystemEntries($change.Path))) {
                        Assert-SetupPlainPath $entry
                        Remove-Item -LiteralPath $entry -Recurse -Force
                    }
                    Move-DirectoryContents $change.Backup $change.Path
                    [IO.Directory]::Delete($change.Backup)
                } else {
                    Remove-InstallPath $change.Path
                    if ($change.Backup) { Move-Item -LiteralPath $change.Backup -Destination $change.Path }
                }
                if ($change.PSObject.Properties['Snapshot'] -and $change.Backup) { Assert-InstallSnapshot $change.Path $change.Snapshot }
            }
        } catch {
            $failedPaths += $change.Path; $failedPaths += $change.Backup
            if ($change.PSObject.Properties['Kind'] -and $change.Kind -eq 'Relocate') {
                $failures += "$($change.To): $_ (restore to $($change.From))"
            } else {
                $failures += "$($change.Path): $_ (backup: $($change.Backup))"
            }
        }
    }
    if ($failures.Count) { throw ("Rollback incomplete; retain backup files and restore manually:`n" + ($failures -join "`n")) }
}

function Assert-AutoCadClosed {
    if (@(Get-Process -Name acad -ErrorAction SilentlyContinue).Count) {
        Add-BwNextStep 'CLOSE_HOST' 'Close every AutoCAD window, then run the installer again.'
        throw (New-BwInstallError 'host_running' 'HOST_RUNNING' 'AutoCAD running. Close every AutoCAD window before installing or uninstalling plugins; no files have been replaced.')
    }
}

# --- package validation ---------------------------------------------------

function Get-StreamSha256($Stream) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($sha.ComputeHash($Stream)).Replace('-', '') } finally { $sha.Dispose() }
}

# The setup bundle must carry the ProductCode and a Contents\<year>\ payload
# with the plugin DLL for every requested year.
function Assert-BundlePackage([string]$BundleDir, [int[]]$InstallYears) {
    if (-not $BundleDir -or -not (Test-Path -LiteralPath $BundleDir -PathType Container)) {
        throw (New-BwInstallError 'package_invalid' 'PACKAGE_INVALID' 'Setup bundle directory is missing (expected bundle\ beside install.ps1).')
    }
    if (-not (Test-DwgMcpBundle $BundleDir)) {
        throw (New-BwInstallError 'package_invalid' 'PACKAGE_INVALID' "Setup bundle at $BundleDir has no PackageContents.xml with dwg-mcp's ProductCode.")
    }
    foreach ($year in $InstallYears) {
        $dll = Join-Path $BundleDir ("Contents\{0}\Bimwright.Dwg.Plugin.Acad{1}.dll" -f $year, "{0:D2}" -f ($year - 2000))
        if (-not (Test-Path -LiteralPath $dll -PathType Leaf)) {
            throw (New-BwInstallError 'package_invalid' 'PACKAGE_INVALID' "Missing plugin payload for AutoCAD ${year}: $dll")
        }
        try { Assert-PluginPayload -PayloadDir (Split-Path -Parent $dll) -Year $year }
        catch { throw (New-BwInstallError 'package_invalid' 'PACKAGE_INVALID' $_.Exception.Message) }
    }
}

# A repo build deploys src\plugin-acad<YY>\bin\<Config>\<tfm>; it must contain
# the plugin DLL and its send_code runtime dependencies.
function Assert-RepoPayload([string]$RepoRoot, [int]$Year, [string]$Configuration) {
    $tfm = $script:YearTfm[$Year]
    $dir = Join-Path $RepoRoot ("src\plugin-acad{0}\bin\{1}\{2}" -f ("{0:D2}" -f ($Year - 2000)), $Configuration, $tfm)
    $dll = Join-Path $dir ("Bimwright.Dwg.Plugin.Acad{0}.dll" -f ("{0:D2}" -f ($Year - 2000)))
    if (-not (Test-Path -LiteralPath $dll -PathType Leaf)) {
        throw "Build output missing for AutoCAD ${Year}: $dll. Run: dotnet build src\plugin-acad$("{0:D2}" -f ($Year - 2000)) -c $Configuration"
    }
    Assert-PluginPayload -PayloadDir $dir -Year $Year
    return $dir
}

# The installed bundle must carry the ProductCode, and every requested year
# must land its DLL; package installs also hash-verify against the payload.
function Assert-InstalledPlugin([int[]]$InstallYears, [string]$BundleDir) {
    $prefix = 'Add-in verification failed:'
    if (-not (Test-DwgMcpBundle $BundleDir)) {
        throw "$prefix expected PackageContents.xml with dwg-mcp's ProductCode under $BundleDir"
    }
    foreach ($year in $InstallYears) {
        $dll = Join-Path $BundleDir ("Contents\{0}\Bimwright.Dwg.Plugin.Acad{1}.dll" -f $year, "{0:D2}" -f ($year - 2000))
        if (-not (Test-Path -LiteralPath $dll -PathType Leaf)) { throw "$prefix missing file $dll" }
        Assert-PluginPayload -PayloadDir (Split-Path -Parent $dll) -Year $year
        if ($script:bundleSourceDir -and (Test-Path -LiteralPath (Join-Path $script:bundleSourceDir "Contents\$year"))) {
            if ($script:manifest) { Assert-InstalledPayload -Prefix "bundle/Contents/$year/" -Destination (Join-Path $BundleDir "Contents\$year") }
            $expectedStream = [IO.File]::OpenRead((Join-Path $script:bundleSourceDir "Contents\$year\Bimwright.Dwg.Plugin.Acad$("{0:D2}" -f ($year - 2000)).dll"))
            try { $expected = Get-StreamSha256 $expectedStream } finally { $expectedStream.Dispose() }
            $actualStream = [IO.File]::OpenRead($dll)
            try { $actual = Get-StreamSha256 $actualStream } finally { $actualStream.Dispose() }
            if ($expected -ne $actual) { throw "$prefix $dll differs from the package" }
        }
    }
}

function Assert-InstalledPayload([string]$Prefix, [string]$Destination) {
    foreach ($file in $script:manifest.files | Where-Object { $_.path.StartsWith($Prefix, [StringComparison]::OrdinalIgnoreCase) }) {
        $path = Join-Path $Destination $file.path.Substring($Prefix.Length)
        Assert-SetupPlainPath $path
        if (-not [IO.File]::Exists($path) -or (Get-Item -LiteralPath $path).Length -ne $file.bytes -or (Get-SetupSha256 $path) -ne $file.sha256) {
            throw "Installed payload verification failed: $path"
        }
    }
}

function Assert-InstallOwnership {
    Assert-SetupPlainPath $script:bundleTargetRoot
    Assert-SetupPlainPath $script:ServerInstallRoot
    if ((Test-Path -LiteralPath $script:bundleTargetRoot) -and @(Get-ChildItem -LiteralPath $script:bundleTargetRoot -Force).Count -and
        -not (Test-DwgMcpBundle $script:bundleTargetRoot)) { throw (New-BwInstallError 'blocked' 'FOREIGN_BUNDLE' 'Existing bundle root is foreign/unreadable; no replacement is allowed.') }
    if ((Test-Path -LiteralPath $script:ServerInstallRoot) -and @(Get-ChildItem -LiteralPath $script:ServerInstallRoot -Force).Count -and
        -not (Test-ServerCopy $script:ServerInstallRoot)) { throw (New-BwInstallError 'blocked' 'FOREIGN_SERVER_ROOT' 'Existing server root has no recognized dwg-mcp executable; data was preserved.') }
}

# --- server ----------------------------------------------------------------

function Find-ServerSourceExe {
    param([string]$ServerDir)
    if (-not $ServerDir) { return $null }
    $preferred = Join-Path $ServerDir 'dwg-mcp.exe'
    if (Test-Path $preferred) { return $preferred }
    $fallback = Join-Path $ServerDir 'Bimwright.Dwg.Server.exe'
    if (Test-Path $fallback) { return $fallback }
    return $null
}

function Install-DwgMcpServer {
    [CmdletBinding(SupportsShouldProcess = $true)]
    param(
        [string]$ServerDir,
        [string]$InstallRoot
    )
    $sourceExe = Find-ServerSourceExe -ServerDir $ServerDir
    if (-not $sourceExe) { return $null }

    $plannedExe = Join-Path $InstallRoot 'dwg-mcp.exe'
    if ($PSCmdlet.ShouldProcess($InstallRoot, 'Install self-contained dwg-mcp server')) {
        Set-InstallPath -Source $ServerDir -Destination $InstallRoot
        Write-Host ("[server] installed -> {0}" -f $plannedExe)
    } else {
        Write-Host ("[server] preview install -> {0}" -f $plannedExe)
    }
    return $plannedExe
}

# --help returns before any side effect in src/server/Program.cs, so this only
# proves the installed executable can start (antivirus, policy, corruption).
function Test-ServerExecutable([string]$Path, [int]$TimeoutSeconds = 30, [string]$Arguments = '--help') {
    $hint = 'Antivirus or policy may have blocked it. Previous installation restored.'
    $psi = New-Object Diagnostics.ProcessStartInfo $Path
    $psi.Arguments = $Arguments
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    try { $process = [Diagnostics.Process]::Start($psi) }
    catch { throw ("Server executable could not start ({0}). {1}" -f $_.Exception.Message, $hint) }
    try {
        $null = $process.StandardOutput.ReadToEndAsync()
        $null = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
            try { $process.Kill() } catch { }
            throw ("Server executable could not start (no exit after {0} s). {1}" -f $TimeoutSeconds, $hint)
        }
        if ($process.ExitCode -ne 0) { throw ("Server executable could not start (exit code {0}). {1}" -f $process.ExitCode, $hint) }
    } finally { $process.Dispose() }
}

function Get-OtherServerVersions([string]$InstallRoot) {
    $parent = Split-Path -Parent $InstallRoot
    if (-not $parent -or -not (Test-Path -LiteralPath $parent)) { return @() }
    $current = Split-Path -Leaf $InstallRoot
    return @(Get-ChildItem -LiteralPath $parent -Directory | Where-Object {
        $_.Name -ne $current -and $_.Name -match '^v?\d+\.\d+\.\d+([-+][A-Za-z0-9.-]+)?$'
    })
}

function Test-ServerCopy([string]$Dir) {
    return (Test-Path -LiteralPath (Join-Path $Dir 'dwg-mcp.exe')) -or (Test-Path -LiteralPath (Join-Path $Dir 'Bimwright.Dwg.Server.exe'))
}

# A running server's exe cannot be deleted. Probe it first so a copy that an
# MCP client still runs is kept whole instead of half-deleted.
function Remove-ServerCopy([string]$Dir) {
    foreach ($name in 'dwg-mcp.exe', 'Bimwright.Dwg.Server.exe') {
        $exe = Join-Path $Dir $name
        if (Test-Path -LiteralPath $exe) {
            try { Remove-Item -LiteralPath $exe -Force -ErrorAction Stop } catch { return $false }
        }
    }
    try { Remove-Item -LiteralPath $Dir -Recurse -Force -ErrorAction Stop; return $true }
    catch { Write-Warning ("Could not fully remove {0}: {1}" -f $Dir, $_.Exception.Message); return $false }
}

# Only names this installer creates: <name>.dwgmcp-rollback-<32 hex>.
function Get-LeftoverServerCopies([string]$ServerParent) {
    if (-not (Test-Path -LiteralPath $ServerParent -PathType Container)) { return @() }
    return @(Get-ChildItem -LiteralPath $ServerParent -Directory | Where-Object { $_.Name -match '^.+\.dwgmcp-rollback-[0-9a-f]{32}$' })
}

# Legacy version directories (from installers before server\current) are kept
# by default because clients may still point at them; -PruneOldServers opts
# into removal. Only version-shaped directories are touched (current\, dev\ and
# arbitrary names are preserved). Each move is recorded in the transaction:
# rollback restores them, and the post-install sweep deletes the backups with
# the exe-first rule. A locked directory is skipped, not fatal.
function Remove-StaleServerVersions {
    [CmdletBinding(SupportsShouldProcess = $true)]
    param([string]$InstallRoot)
    $dirs = @(Get-OtherServerVersions -InstallRoot $InstallRoot)
    if ($dirs.Count -eq 0) { return }
    $refsByCopy = Get-DwgOldServerReferences -InstallRoot $InstallRoot -CopyDirs @($dirs | ForEach-Object { $_.FullName })
    foreach ($dir in $dirs) {
        # IC-LAY-04: a copy a client still names, or one that runs, stays.
        $normDir = ConvertTo-DwgNormalizedPath $dir.FullName
        $refs = @()
        if ($normDir -and $refsByCopy.ContainsKey($normDir)) { $refs = @($refsByCopy[$normDir].ToArray()) }
        $isRunning = (Test-BwExecutableRunning (Join-Path $dir.FullName 'dwg-mcp.exe')) -or
            (Test-BwExecutableRunning (Join-Path $dir.FullName 'Bimwright.Dwg.Server.exe'))
        if ($refs.Count -or $isRunning) {
            Write-Warning ("[server] kept {0}: {1}" -f $dir.FullName, $(if ($refs.Count) { "still used by $($refs -join ', ')" } else { 'running' }))
            continue
        }
        if ($PSCmdlet.ShouldProcess($dir.FullName, 'Remove stale server version')) {
            $backup = "$($dir.FullName).dwgmcp-rollback-$([guid]::NewGuid().ToString('N'))"
            try {
                Move-Item -LiteralPath $dir.FullName -Destination $backup
                $script:installChanges.Add([pscustomobject]@{Path=$dir.FullName;Backup=$backup})
                Write-Host ("[server] removed stale version -> {0}" -f $dir.FullName)
            } catch {
                Write-Warning ("[server] could not remove stale version {0}: {1}" -f $dir.FullName, $_.Exception.Message)
            }
        } else {
            Write-Host ("[server] preview remove stale version -> {0}" -f $dir.FullName)
        }
    }
}

# ==== MCP client wiring (minimal JSONC-safe text edits, scripted) =========
# -Client wires the installed server into MCP clients after a successful
# install. File configs get a minimal text edit - never a JSON round-trip,
# so JSONC comments and key order survive - with a <path>.bak backup and a
# parse-check that restores the backup on failure. CLI clients go through
# their own `mcp add`. Nothing is touched unless -Client names it.
# The config entry key is always the literal 'dwg-mcp'.

# Per-client spec. Kind: cli (own `mcp` command), file (edit config),
# deeplink (no safe file path - hand the user a cherrystudio:// URL).
# RootKey/EntryKind describe the entry shape; DetectPaths/Paths use
# %USERPROFILE%/%APPDATA%/%LOCALAPPDATA% so tests can sandbox them.
function Get-McpClientSpecs {
    $up = $env:USERPROFILE; $la = $env:LOCALAPPDATA; $ra = $env:APPDATA
    $codexRoot = if ($env:CODEX_HOME) { $env:CODEX_HOME } else { Join-Path $up '.codex' }
    @(
        [pscustomobject]@{ Name='claude';    Kind='cli'; Cli='claude'; DetectPaths=@((Join-Path $up '.claude.json')); Paths=@((Join-Path $up '.claude.json')); RootKey='mcpServers'; EntryKind='standard' }
        [pscustomobject]@{ Name='codex';     Kind='cli'; Cli='codex'; Paths=@((Join-Path $codexRoot 'config.toml')); DetectPaths=@($codexRoot) }
        [pscustomobject]@{ Name='grok';      Kind='cli'; Cli='grok';   Paths=@((Join-Path $up '.grok\config.toml')); DetectPaths=@((Join-Path $up '.grok')) }
        # claude-desktop: MSIX keeps its virtualized Roaming under the package
        # LocalCache - the package family name varies by install channel, so
        # glob any name. Classic/native installers use %APPDATA%\Claude; the
        # AnthropicClaude installer still reads that same Roaming path.
        # Version 19 moved the MSIX data to Claude-Data\<package family> and no
        # longer reads the config it left behind (MovedPath).
        [pscustomobject]@{ Name='claude-desktop'; Kind='file'; EntryKind='standard'; RootKey='mcpServers'; ProcName='claude'; ProcPathLike='*WindowsApps*'; MovedPath=(Join-Path $la 'Claude-Data\*\claude_desktop_config.json'); Paths=@((Join-Path $la 'Packages\*\LocalCache\Roaming\Claude\claude_desktop_config.json'), (Join-Path $ra 'Claude\claude_desktop_config.json')); DetectPaths=@((Join-Path $la 'Packages\*\LocalCache\Roaming\Claude'), (Join-Path $ra 'Claude'), (Join-Path $la 'AnthropicClaude')) }
        [pscustomobject]@{ Name='cursor';    Kind='file'; EntryKind='standard'; RootKey='mcpServers'; Paths=@((Join-Path $up '.cursor\mcp.json'));            DetectPaths=@((Join-Path $up '.cursor')) }
        # Cline and Roo-style VS Code extensions keep their MCP settings under
        # globalStorage\<publisher>.<ext>\settings - first existing wins.
        [pscustomobject]@{ Name='cline';     Kind='file'; EntryKind='standard'; RootKey='mcpServers'; Paths=@((Join-Path $ra 'Code\User\globalStorage\saoudrizwan.claude-dev\settings\cline_mcp_settings.json'), (Join-Path $ra 'Code\User\globalStorage\rooveterinaryinc.roo-cline\settings\mcp_settings.json'), (Join-Path $ra 'Code\User\globalStorage\rooveterinaryinc.roo-cline\settings\cline_mcp_settings.json')); DetectPaths=@((Join-Path $ra 'Code\User\globalStorage\saoudrizwan.claude-dev'), (Join-Path $ra 'Code\User\globalStorage\rooveterinaryinc.roo-cline')) }
        [pscustomobject]@{ Name='gemini';    Kind='file'; EntryKind='standard'; RootKey='mcpServers'; Paths=@((Join-Path $up '.gemini\settings.json'));           DetectPaths=@((Join-Path $up '.gemini\settings.json')) }
        [pscustomobject]@{ Name='antigravity'; Kind='file'; EntryKind='standard'; RootKey='mcpServers'; Paths=@((Join-Path $up '.gemini\antigravity\mcp_config.json'), (Join-Path $up '.gemini\config\mcp_config.json')); DetectPaths=@((Join-Path $up '.gemini\antigravity'), (Join-Path $up '.gemini\config')) }
        [pscustomobject]@{ Name='devin';     Kind='file'; EntryKind='standard'; RootKey='mcpServers'; Paths=@((Join-Path $ra 'Devin\mcp_config.json'));              DetectPaths=@((Join-Path $ra 'Devin')) }
        [pscustomobject]@{ Name='lmstudio';  Kind='file'; EntryKind='standard'; RootKey='mcpServers'; Paths=@((Join-Path $up '.lmstudio\mcp.json'));                 DetectPaths=@((Join-Path $up '.lmstudio')) }
        [pscustomobject]@{ Name='kiro';      Kind='file'; EntryKind='standard'; RootKey='mcpServers'; Paths=@((Join-Path $up '.kiro\settings\mcp.json'));            DetectPaths=@((Join-Path $up '.kiro')) }
        [pscustomobject]@{ Name='qwen';      Kind='file'; EntryKind='standard'; RootKey='mcpServers'; Paths=@((Join-Path $up '.qwen\settings.json'));                DetectPaths=@((Join-Path $up '.qwen')) }
        [pscustomobject]@{ Name='windsurf';  Kind='file'; EntryKind='standard'; RootKey='mcpServers'; Paths=@((Join-Path $up '.codeium\windsurf\mcp_config.json'));  DetectPaths=@((Join-Path $up '.codeium\windsurf')) }
        [pscustomobject]@{ Name='opencode';  Kind='file'; EntryKind='opencode'; RootKey='mcp';        Paths=@((Join-Path $up '.config\opencode\opencode.json'));     DetectPaths=@((Join-Path $up '.config\opencode')) }
        [pscustomobject]@{ Name='kilo';      Kind='file'; EntryKind='opencode'; RootKey='mcp';        Paths=@((Join-Path $up '.config\kilo\kilo.jsonc'));            DetectPaths=@((Join-Path $up '.config\kilo')) }
        [pscustomobject]@{ Name='vscode';    Kind='file'; EntryKind='vscode';   RootKey='servers';    Paths=@((Join-Path $ra 'Code\User\mcp.json'));                 DetectPaths=@((Join-Path $ra 'Code\User')) }
        [pscustomobject]@{ Name='kun';       Kind='file'; EntryKind='kun';      RootKey='servers';    Paths=@((Join-Path $up '.kun\mcp.json'));                      DetectPaths=@((Join-Path $up '.kun')) }
        [pscustomobject]@{ Name='zed';       Kind='file'; EntryKind='zed';      RootKey='context_servers'; Paths=@((Join-Path $ra 'Zed\settings.json'));             DetectPaths=@((Join-Path $ra 'Zed')) }
        [pscustomobject]@{ Name='cherry-studio'; Kind='deeplink'; DetectPaths=@((Join-Path $ra 'Cherry Studio')) }
    )
}

# The dwg-mcp entry literal per client shape (path escaped for JSON).
function Get-McpEntryText([string]$EntryKind, [string]$Exe) {
    $e = $Exe.Replace('\', '\\')
    switch ($EntryKind) {
        'opencode' { return '{ "type": "local", "command": ["' + $e + '"], "enabled": true }' }
        'vscode'   { return '{ "type": "stdio", "command": "' + $e + '", "args": [] }' }
        'kun'      { return '{ "command": "' + $e + '", "args": [], "env": {}, "url": null }' }
        'zed'      { return '{ "command": { "path": "' + $e + '", "args": [] } }' }
        default    { return '{ "command": "' + $e + '", "args": [] }' }
    }
}

# Next index in $Text that is not whitespace or a // / /* */ comment.
# Never past $Text.Length, so callers can Substring the span they get.
function Skip-JsonSpace([string]$Text, [int]$i) {
    while ($i -lt $Text.Length) {
        $c = $Text[$i]
        if ($c -eq ' ' -or $c -eq "`t" -or $c -eq "`r" -or $c -eq "`n") { $i++; continue }
        if ($c -eq '/' -and $i + 1 -lt $Text.Length -and $Text[$i + 1] -eq '/') {
            while ($i -lt $Text.Length -and $Text[$i] -ne "`n") { $i++ }
            continue
        }
        if ($c -eq '/' -and $i + 1 -lt $Text.Length -and $Text[$i + 1] -eq '*') {
            $i += 2
            while ($i + 1 -lt $Text.Length -and -not ($Text[$i] -eq '*' -and $Text[$i + 1] -eq '/')) { $i++ }
            # An unterminated /* runs to the end of the text.
            $i = [Math]::Min($i + 2, $Text.Length)
            continue
        }
        break
    }
    return $i
}

# Index of the char that ends the JSON value starting at $i (string,
# object/array via bracket balance, or scalar until , } ] ). Strings and
# comments are skipped, so braces inside them cannot unbalance the count.
function Get-JsonValueEnd([string]$Text, [int]$i) {
    $i = Skip-JsonSpace $Text $i
    if ($i -ge $Text.Length) { return $i }
    if ($Text[$i] -eq '"') {
        $i++
        while ($i -lt $Text.Length) {
            if ($Text[$i] -eq '\') { $i += 2; continue }
            if ($Text[$i] -eq '"') { return $i + 1 }
            $i++
        }
        return [Math]::Min($i, $Text.Length)
    }
    if ($Text[$i] -eq '{' -or $Text[$i] -eq '[') {
        $open = $Text[$i]; $close = $(if ($open -eq '{') { '}' } else { ']' })
        $depth = 0
        while ($i -lt $Text.Length) {
            $c = $Text[$i]
            if ($c -eq '"') { $i = Get-JsonValueEnd $Text $i; continue }
            if ($c -eq '/' -and $i + 1 -lt $Text.Length -and ($Text[$i + 1] -eq '/' -or $Text[$i + 1] -eq '*')) {
                $i = Skip-JsonSpace $Text $i; continue
            }
            if ($c -eq $open) { $depth++ }
            elseif ($c -eq $close) { $depth--; if ($depth -eq 0) { return $i + 1 } }
            $i++
        }
        return $i
    }
    while ($i -lt $Text.Length -and $Text[$i] -notin @(',', '}', ']')) { $i++ }
    return $i
}

# Span of `"name": <value>` inside the object whose '{' is at $ObjOpen.
# Returns MemberStart..MemberEnd (value end, comma excluded) or $null.
function Get-JsonMemberSpan([string]$Text, [int]$ObjOpen, [string]$Name) {
    $i = Skip-JsonSpace $Text ($ObjOpen + 1)
    while ($i -lt $Text.Length -and $Text[$i] -ne '}') {
        if ($Text[$i] -eq '"') {
            $strStart = $i
            $i = Get-JsonValueEnd $Text $i
            if ($i -le $strStart + 1 -or $Text[$i - 1] -ne '"') { return $null }
            $member = $Text.Substring($strStart + 1, $i - $strStart - 2)
            $afterColon = Skip-JsonSpace $Text $i
            if ($member -eq $Name -and $afterColon -lt $Text.Length -and $Text[$afterColon] -eq ':') {
                $valueStart = Skip-JsonSpace $Text ($afterColon + 1)
                return [pscustomobject]@{ MemberStart = $strStart; ValueStart = $valueStart; MemberEnd = (Get-JsonValueEnd $Text $valueStart) }
            }
            if ($afterColon -lt $Text.Length -and $Text[$afterColon] -eq ':') {
                $i = Get-JsonValueEnd $Text (Skip-JsonSpace $Text ($afterColon + 1))
            }
            $i = Skip-JsonSpace $Text $i
            continue
        }
        if ($Text[$i] -eq ',') { $i = Skip-JsonSpace $Text ($i + 1); continue }
        $i++
    }
    return $null
}

# All member names of the JSON object whose '{' is at $ObjOpen.
function Get-JsonObjectMemberNames([string]$Text, [int]$ObjOpen) {
    $names = New-Object System.Collections.Generic.List[string]
    $i = Skip-JsonSpace $Text ($ObjOpen + 1)
    while ($i -lt $Text.Length -and $Text[$i] -ne '}') {
        if ($Text[$i] -eq '"') {
            $s = $i; $i = Get-JsonValueEnd $Text $i
            $names.Add($Text.Substring($s + 1, $i - $s - 2))
            $afterColon = Skip-JsonSpace $Text $i
            if ($afterColon -lt $Text.Length -and $Text[$afterColon] -eq ':') {
                $i = Get-JsonValueEnd $Text (Skip-JsonSpace $Text ($afterColon + 1))
            }
            $i = Skip-JsonSpace $Text $i
            continue
        }
        $i++
    }
    return $names
}

# Skip-JsonSpace backwards: whitespace and /* */ blocks; // line comments are
# left for the parse-check to catch (rare between a comma and a member).
function Skip-JsonSpaceBack([string]$Text, [int]$i) {
    while ($i -ge 0) {
        $c = $Text[$i]
        if ($c -eq ' ' -or $c -eq "`t" -or $c -eq "`r" -or $c -eq "`n") { $i--; continue }
        if ($i -ge 1 -and $Text[$i] -eq '/' -and $Text[$i - 1] -eq '*') {
            $i -= 2
            while ($i -ge 0 -and -not ($Text[$i] -eq '/' -and $i + 1 -lt $Text.Length -and $Text[$i + 1] -eq '*')) { $i-- }
            $i--
            continue
        }
        break
    }
    return $i
}

# Strips // and /* */ comments and valid trailing commas so ConvertFrom-Json
# can parse JSONC files on both Windows PowerShell 5.1 and PowerShell 7.
function ConvertFrom-JsoncText([string]$Text) {
    $out = New-Object Text.StringBuilder
    $lastSig = [char]0
    $i = 0
    while ($i -lt $Text.Length) {
        $c = $Text[$i]
        if ($c -eq '"') {
            $end = Get-JsonValueEnd $Text $i
            [void]$out.Append($Text.Substring($i, $end - $i)); $lastSig = '"'; $i = $end; continue
        }
        if ($c -eq '/' -and $i + 1 -lt $Text.Length -and $Text[$i + 1] -eq '/') {
            while ($i -lt $Text.Length -and $Text[$i] -ne "`n") { $i++ }
            [void]$out.Append(' '); continue
        }
        if ($c -eq '/' -and $i + 1 -lt $Text.Length -and $Text[$i + 1] -eq '*') {
            $close = $Text.IndexOf('*/', $i + 2)
            if ($close -lt 0) { throw 'Unterminated block comment in JSONC.' }
            $i = $close + 2
            [void]$out.Append(' '); continue
        }
        if ($c -eq ',') {
            $next = Skip-JsonSpace $Text ($i + 1)
            if ($next -lt $Text.Length -and ($Text[$next] -eq '}' -or $Text[$next] -eq ']') -and
                $lastSig -ne [char]0 -and $lastSig -ne ',' -and $lastSig -ne '{' -and $lastSig -ne '[') {
                $i++; continue
            }
        }
        if ($c -ne ' ' -and $c -ne "`t" -and $c -ne "`r" -and $c -ne "`n") { $lastSig = $c }
        [void]$out.Append($c); $i++
    }
    $json = $out.ToString()
    if ($json -notmatch '\S') { throw 'Empty JSON document.' }
    try { return ($json | ConvertFrom-Json) }
    catch {
        # Keys that differ only in case (Claude Code's per-project Windows
        # paths) are valid JSON that ConvertFrom-Json rejects; parse
        # case-sensitively before calling the file broken.
        if ($PSVersionTable.PSVersion.Major -ge 6) { return ($json | ConvertFrom-Json -AsHashtable) }
        Add-Type -AssemblyName System.Web.Extensions
        $serializer = New-Object System.Web.Script.Serialization.JavaScriptSerializer
        $serializer.MaxJsonLength = [int]::MaxValue
        return $serializer.DeserializeObject($json)
    }
}

# Back up, write, and parse-verify a config edit; a failed parse restores
# the .bak so a bad edit can never leave a broken client config behind.
function Save-McpConfigText([string]$Path, [string]$NewText, [string]$OldText) {
    $null = ConvertFrom-JsoncText $NewText
    Save-ClientConfigText $Path $NewText $OldText
}

# Any client config edit (JSON or TOML): refuse when the file changed since it
# was read, keep <file>.bak, then write through the install transaction.
function Save-ClientConfigText([string]$Path, [string]$NewText, [string]$OldText) {
    Assert-SetupPlainPath $Path
    if ([IO.File]::ReadAllText($Path) -cne $OldText) { throw "Client config changed since it was read; no edit applied: $Path" }
    $bak = "$Path.bak"
    if (Test-Path -LiteralPath $bak) { $bak += '.' + [guid]::NewGuid().ToString('N') }
    Assert-SetupPlainPath $bak
    Register-InstallFile $Path
    Register-InstallFile $bak
    Copy-Item -LiteralPath $Path -Destination $bak
    Write-InstallText $Path $NewText
}

# True when the config's top-level <RootKey> object has a dwg-mcp member.
# Text scan only, so a file ConvertFrom-Json rejects is still inspected.
function Test-McpConfigHasEntry([string]$Path, [string]$RootKey) {
    $text = [IO.File]::ReadAllText($Path)
    $rootOpen = Skip-JsonSpace $text 0
    if ($rootOpen -ge $text.Length -or $text[$rootOpen] -ne '{') { return $false }
    $keySpan = Get-JsonMemberSpan $text $rootOpen $RootKey
    if ($null -eq $keySpan -or $text[$keySpan.ValueStart] -ne '{') { return $false }
    return $null -ne (Get-JsonMemberSpan $text $keySpan.ValueStart 'dwg-mcp')
}

# Minimal-edit add/remove of the dwg-mcp entry in a file config.
# Returns a status word: created|added|repointed|already|custom|removed|absent|previewed.
function Set-McpConfigEntry {
    [CmdletBinding(SupportsShouldProcess = $true)]
    param(
        [string]$Path, [string]$RootKey, [string]$EntryKind,
        [string]$Exe, [switch]$Remove
    )
    $full = [IO.Path]::GetFullPath($Path)
    $escapedExe = if ($Exe) { $Exe.Replace('\', '\\') } else { $null }
    $entryText = if ($Exe) { Get-McpEntryText $EntryKind $Exe } else { $null }
    # Spans the whole JSON string value (quote to quote), so a repoint replaces
    # the full path rather than splicing the new one after the old prefix.
    $legacyRx = '(?i)(?<=")(?:[^"]*?Bimwright(?:\\{2}|\\)+Dwg(?:\\{2}|\\)+server(?:\\{2}|\\)+[^"\\]+(?:\\{2}|\\)+dwg-mcp\.exe|[^"]*?dwg-mcp(?:\\{2}|\\)+server(?:\\{2}|\\)+(?!current(?:\\{2}|\\)+)[^"\\]+(?:\\{2}|\\)+dwg-mcp\.exe)(?=")'

    if (-not (Test-Path -LiteralPath $full)) {
        if ($Remove) { return 'absent' }
        $body = '{ "' + $RootKey + '": { "dwg-mcp": ' + $entryText + ' } }'
        if ($PSCmdlet.ShouldProcess($full, 'Wire dwg-mcp into client config')) {
            New-Item -ItemType Directory -Path (Split-Path -Parent $full) -Force | Out-Null
            Write-InstallText $full $body
            return 'created'
        }
        return 'previewed'
    }

    $text = [IO.File]::ReadAllText($full)
    if ($text -notmatch '\S') {
        # Empty file (windsurf ships one) - write the full skeleton.
        if ($Remove) { return 'absent' }
        $body = '{ "' + $RootKey + '": { "dwg-mcp": ' + $entryText + ' } }'
        if (-not $PSCmdlet.ShouldProcess($full, 'Wire dwg-mcp into client config')) { return 'previewed' }
        Save-McpConfigText $full $body $text
        return 'created'
    }
    $rootOpen = Skip-JsonSpace $text 0
    if ($rootOpen -ge $text.Length -or $text[$rootOpen] -ne '{') {
        Write-Warning "[client] $full is not a JSON object; left unchanged."
        return 'skipped'
    }
    # An unparseable existing file is reported and left alone - never
    # clobbered, never edited blind.
    try { $null = ConvertFrom-JsoncText $text } catch {
        Write-Warning "[client] $full is not valid JSON; left unchanged."
        return 'skipped'
    }
    $keySpan = Get-JsonMemberSpan $text $rootOpen $RootKey
    # Legacy pre-rename entries are reported, never removed silently.
    if ($null -ne $keySpan -and $text[$keySpan.ValueStart] -eq '{') {
        $legacy = @(Get-JsonObjectMemberNames $text $keySpan.ValueStart | Where-Object { $_ -like 'bimwright-dwg*' })
        if ($legacy.Count) {
            Write-Warning "[client] $full has legacy entries ($($legacy -join ', ')) - left in place; remove them in the client if unwanted."
        }
    }

    if ($Remove) {
        if ($null -eq $keySpan -or $text[$keySpan.ValueStart] -ne '{') { return 'absent' }
        $entrySpan = Get-JsonMemberSpan $text $keySpan.ValueStart 'dwg-mcp'
        if ($null -eq $entrySpan) { return 'absent' }
        # Cut the member plus one adjacent comma (trailing preferred).
        $after = Skip-JsonSpace $text $entrySpan.MemberEnd
        $from = $entrySpan.MemberStart; $to = $entrySpan.MemberEnd
        if ($after -lt $text.Length -and $text[$after] -eq ',') {
            $to = $after + 1
        } else {
            $before = Skip-JsonSpaceBack $text ($entrySpan.MemberStart - 1)
            if ($before -ge 0 -and $text[$before] -eq ',') { $from = $before }
        }
        if (-not $PSCmdlet.ShouldProcess($full, 'Remove dwg-mcp from client config')) { return 'previewed' }
        Save-McpConfigText $full ($text.Substring(0, $from) + $text.Substring($to)) $text
        return 'removed'
    }

    if ($null -eq $keySpan -or $text[$keySpan.ValueStart] -ne '{') {
        # Insert "<RootKey>": { "dwg-mcp": <entry> } as the first root member.
        $inner = '"' + $RootKey + '": { "dwg-mcp": ' + $entryText + ' }'
        $next = Skip-JsonSpace $text ($rootOpen + 1)
        if ($next -lt $text.Length -and $text[$next] -ne '}') { $inner += ',' }
        $newText = $text.Insert($rootOpen + 1, "`n    " + $inner + "`n")
        if (-not $PSCmdlet.ShouldProcess($full, 'Wire dwg-mcp into client config')) { return 'previewed' }
        Save-McpConfigText $full $newText $text
        return 'added'
    }

    $entrySpan = Get-JsonMemberSpan $text $keySpan.ValueStart 'dwg-mcp'
    if ($null -eq $entrySpan) {
        $next = Skip-JsonSpace $text ($keySpan.ValueStart + 1)
        $inner = '"dwg-mcp": ' + $entryText
        if ($next -lt $text.Length -and $text[$next] -ne '}') { $inner += ',' }
        $newText = $text.Insert($keySpan.ValueStart + 1, "`n        " + $inner + "`n    ")
        if (-not $PSCmdlet.ShouldProcess($full, 'Wire dwg-mcp into client config')) { return 'previewed' }
        Save-McpConfigText $full $newText $text
        return 'added'
    }

    # Entry exists: identical -> already; legacy versioned path -> repoint;
    # anything else is a custom launcher and is reported, never replaced.
    $memberText = $text.Substring($entrySpan.MemberStart, $entrySpan.MemberEnd - $entrySpan.MemberStart)
    $normalized = $memberText -replace '\\\\', '\'
    if ($normalized.Contains($Exe)) { return 'already' }
    if ($memberText -match $legacyRx) {
        # MatchEvaluator returns the escaped path literally - no regex
        # metachar reinterpretation of the replacement string.
        $newMember = [regex]::Replace($memberText, $legacyRx, { param($m) $escapedExe })
        $newText = $text.Substring(0, $entrySpan.MemberStart) + $newMember + $text.Substring($entrySpan.MemberEnd)
        if (-not $PSCmdlet.ShouldProcess($full, 'Repoint dwg-mcp to the current server')) { return 'previewed' }
        Save-McpConfigText $full $newText $text
        return 'repointed'
    }
    return 'custom'
}

# First existing candidate wins. When none exists: a globbed package dir that
# already contains the app's cache (MSIX) beats a stray literal dir - an MSIX
# app never reads the real %APPDATA%; else a literal path under a detected
# install dir; else the first literal path (create-if-absent).
function Resolve-McpConfigPath($spec) {
    # The folder decides, not the file: without a config in it the app has none.
    $moved = @(Get-McpMovedConfigPaths $spec)
    if ($moved.Count) { return $moved[0] }
    foreach ($p in $spec.Paths) {
        $hit = @(Resolve-Path $p -ErrorAction SilentlyContinue)
        if ($hit.Count) { return $hit[0].Path }
    }
    if ($spec.Paths[0] -match '\*') {
        # Rebuild inside any package dir that already holds the app's cache -
        # works regardless of the package family name (enterprise repackage).
        $tail = $spec.Paths[0].Substring($spec.Paths[0].IndexOf('*\') + 2)
        $innerDir = Split-Path -Parent $tail
        $baseDir = $spec.Paths[0].Substring(0, $spec.Paths[0].IndexOf('*\'))
        if (Test-Path -LiteralPath $baseDir) {
            $pkg = @(Get-ChildItem -LiteralPath $baseDir -Directory -ErrorAction SilentlyContinue |
                Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName $innerDir) } |
                Select-Object -First 1)
            if ($pkg.Count) { return Join-Path $pkg[0].FullName $tail }
        }
    }
    foreach ($p in $spec.Paths) {
        if ($p -match '\*') { continue }
        foreach ($d in @($spec.DetectPaths)) {
            if ($d -and $d -notmatch '\*' -and $p.StartsWith($d, [StringComparison]::OrdinalIgnoreCase) -and (Test-Path -LiteralPath $d)) { return $p }
        }
    }
    return @($spec.Paths | Where-Object { $_ -notmatch '\*' } | Select-Object -First 1)
}

# codex `mcp add` replaces the whole entry - pull args forward from the
# existing [mcp_servers.dwg-mcp] table so a repoint doesn't drop them.
function Read-CodexEntryArgs([string]$TomlPath) {
    if (-not (Test-Path -LiteralPath $TomlPath)) { return @() }
    $text = [IO.File]::ReadAllText($TomlPath)
    $m = [regex]::Match($text, '(?ms)^\[mcp_servers\.dwg-mcp\]\s*$(.*?)(?=^\[|\z)')
    if (-not $m.Success) { return @() }
    $a = [regex]::Match($m.Groups[1].Value, 'args\s*=\s*\[(.*?)\]')
    if (-not $a.Success) { return @() }
    return @([regex]::Matches($a.Groups[1].Value, '"((?:[^"\\]|\\.)*)"') | ForEach-Object { $_.Groups[1].Value -replace '\\(.)', '$1' })
}

function Set-CodexConfigCommand {
    [CmdletBinding(SupportsShouldProcess=$true)]
    param([string]$Path, [string]$Exe)
    if (-not [IO.File]::Exists($Path)) { return $null }
    $text = [IO.File]::ReadAllText($Path)
    $table = [regex]::Match($text, '(?ms)^\[mcp_servers\.dwg-mcp\][ \t]*\r?$\r?\n(?<body>.*?)(?=^\[|\z)')
    if (-not $table.Success) {
        # Quoted/inline TOML tables need a parser; never replace a possible
        # existing entry via `mcp add` just because this minimal edit cannot read it.
        if ($text -match 'dwg-mcp') { return 'custom' }
        return $null
    }
    $commands = [regex]::Matches($table.Groups['body'].Value, '(?m)^[ \t]*command[ \t]*=[ \t]*(?<value>"(?:[^"\\]|\\.)*"|''[^'']*'')[ \t]*(?:#.*)?\r?$')
    if ($commands.Count -ne 1) { return 'custom' }
    $value = $commands[0].Groups['value']
    $command = try { if ($value.Value.StartsWith('"')) { $value.Value | ConvertFrom-Json } else { $value.Value.Substring(1, $value.Value.Length - 2) } } catch { return 'custom' }
    if (Test-SamePath $command $Exe) { return 'already' }
    if ($command -notmatch '(?i)[\\/]Bimwright[\\/](?:Dwg|dwg-mcp)[\\/]server[\\/][^\\/]+[\\/]dwg-mcp\.exe$') { return 'custom' }
    if (-not $PSCmdlet.ShouldProcess($Path, 'Repoint only the Codex dwg-mcp command; keep args/env/other tables')) { return 'previewed' }
    $offset = $table.Groups['body'].Index + $value.Index
    Save-ClientConfigText $Path ($text.Remove($offset, $value.Length).Insert($offset, ($Exe | ConvertTo-Json -Compress))) $text
    return 'repointed'
}

# Cut the [mcp_servers.dwg-mcp] table and its sub-tables out of a TOML config
# (codex, grok) when the client CLI cannot remove it (IC-CLI-07). Comment lines
# right before the next table stay with that table.
function Remove-TomlMcpTable {
    [CmdletBinding(SupportsShouldProcess = $true)]
    param([string]$Path)
    if (-not [IO.File]::Exists($Path)) { return 'absent' }
    $text = [IO.File]::ReadAllText($Path)
    $tables = [regex]::Matches($text, '(?ms)^[ \t]*\[mcp_servers\.(?:"dwg-mcp"|dwg-mcp)(?:\.[^\]\r\n]+)?\][ \t]*(?:\r?\n|\z).*?(?=^(?:[ \t]*#[^\r\n]*\r?\n)*[ \t]*\[|\z)')
    if ($tables.Count -eq 0) { return 'absent' }
    if (-not $PSCmdlet.ShouldProcess($Path, 'Remove the dwg-mcp table from the client config')) { return 'previewed' }
    $newText = $text
    for ($i = $tables.Count - 1; $i -ge 0; $i--) { $newText = $newText.Remove($tables[$i].Index, $tables[$i].Length) }
    Save-ClientConfigText $Path $newText $text
    return 'removed'
}

# A client named in -Client must be usable before anything changes (IC-CLI-02):
# exit 2 when it is not detected, its CLI is missing or its config is not a
# JSON object. 'all' skips such clients instead (Invoke-McpClientWiring).
function Assert-NamedClientsUsable([string[]]$Clients) {
    $names = @($Clients | Where-Object { $_ -and $_ -notin @('none', 'auto', 'all') })
    $problems = @()
    foreach ($spec in @(Get-McpClientSpecs | Where-Object { $names -contains $_.Name })) {
        $reason = Get-ClientUnusableReason $spec
        if ($reason) { $problems += "$($spec.Name): $reason" }
    }
    if ($problems.Count) {
        throw (New-BwInstallError 'invalid_arguments' 'CLIENT_UNAVAILABLE' ("Cannot configure {0}. Nothing was changed; install or open the client first, or leave it out of -Client." -f ($problems -join '; ')))
    }
}

function Get-ClientUnusableReason($Spec) {
    switch ($Spec.Kind) {
        'cli' {
            if (Get-Command $Spec.Cli -ErrorAction SilentlyContinue) { return $null }
            # claude without its CLI is edited through ~/.claude.json.
            if ($Spec.Name -eq 'claude' -and $Spec.Paths -and [IO.File]::Exists($Spec.Paths[0])) { return Get-JsonConfigProblem $Spec.Paths[0] }
            return "$($Spec.Cli) CLI not on PATH"
        }
        'file' {
            if (-not (Test-McpClientDetected $Spec)) { return 'not detected' }
            $path = Resolve-McpConfigPath $Spec
            if (-not $path) { return 'no config file found' }
            if ([IO.File]::Exists($path)) { return Get-JsonConfigProblem $path }
        }
        'deeplink' { if (-not (Test-McpClientDetected $Spec)) { return 'not detected' } }
    }
    return $null
}

function Get-JsonConfigProblem([string]$Path) {
    $text = [IO.File]::ReadAllText($Path)
    if ($text -notmatch '\S') { return $null }
    $open = Skip-JsonSpace $text 0
    if ($open -ge $text.Length -or $text[$open] -ne '{') { return "$Path is not a JSON object" }
    try { $null = ConvertFrom-JsoncText $text } catch { return "$Path is not valid JSON" }
    return $null
}

# Fresh installs default the server to the full tool surface: seed
# dwgmcp.config.json with toolsets=["all"]. An existing toolsets key is the
# user's explicit choice and is kept; --toolsets/--read-only args and
# BIMWRIGHT_* env vars still outrank the file. The write rides the install
# transaction, so a failed install restores the previous config.
function Set-DefaultToolsetsConfig {
    [CmdletBinding(SupportsShouldProcess = $true)]
    param([string]$ConfigPath)
    $full = [IO.Path]::GetFullPath($ConfigPath)
    $existed = Test-Path -LiteralPath $full
    $root = $null
    if ($existed) {
        try { $root = Get-Content -LiteralPath $full -Raw | ConvertFrom-Json }
        catch {
            Write-Warning ("[config] {0} is not valid JSON; left unchanged." -f $full)
            return 'skipped'
        }
        if ($null -ne $root -and $root.PSObject.Properties.Match('toolsets').Count) { return 'kept' }
    }
    if (-not $PSCmdlet.ShouldProcess($full, 'Seed default toolsets=all in dwgmcp.config.json')) {
        Write-Host ("[config] preview seed toolsets=all -> {0}" -f $full)
        return 'previewed'
    }
    New-Item -ItemType Directory -Path (Split-Path -Parent $full) -Force | Out-Null
    if ($existed) { Move-ToRollback $full }
    else { $script:installChanges.Add([pscustomobject]@{Path=$full;Backup=$null}) }
    if ($null -eq $root) { $root = [pscustomobject]@{} }
    $root | Add-Member -NotePropertyName toolsets -NotePropertyValue @('all') -Force
    [IO.File]::WriteAllText($full, ($root | ConvertTo-Json -Depth 8))
    return $(if ($existed) { 'merged' } else { 'seeded' })
}

# The config path in each app folder under MovedPath, the one written last first.
# Only folders count: the app also keeps a README.txt next to them.
function Get-McpMovedConfigPaths($spec) {
    if (-not $spec.MovedPath) { return }
    Get-Item -Path (Split-Path -Parent $spec.MovedPath) -ErrorAction SilentlyContinue | Where-Object { $_.PSIsContainer } |
        ForEach-Object { Join-Path $_.FullName (Split-Path -Leaf $spec.MovedPath) } |
        Sort-Object @{ Expression = { [IO.File]::GetLastWriteTimeUtc($_) }; Descending = $true }, @{ Expression = { $_ } }
}

# A client counts as installed when its CLI is on PATH, its config file
# exists, or its config directory does.
function Test-McpClientDetected($spec) {
    if ($spec.Cli -and (Get-Command $spec.Cli -ErrorAction SilentlyContinue)) { return $true }
    if (@(Get-McpMovedConfigPaths $spec).Count) { return $true }
    foreach ($p in @($spec.Paths) + @($spec.DetectPaths)) {
        if ($p -and (Test-Path $p)) { return $true }
    }
    return $false
}

# Wire (Mode=Add) or unwire (Mode=Remove) the requested clients.
# $Clients entries: names, 'auto'/'all' (every detected client), 'none'.
# Client CLIs print notes such as "No MCP server named ..." to stderr. Under
# $ErrorActionPreference = 'Stop', Windows PowerShell 5.1 turns any native
# stderr line into a terminating error, so the best-effort remove on a fresh
# machine failed the whole wiring. Run them with Continue; lines come back as text.
function Invoke-ClientCli {
    param([string]$Cli, [string[]]$Arguments, [switch]$AllowFailure)
    $ErrorActionPreference = 'Continue'
    & $Cli @Arguments 2>&1 | ForEach-Object { "$_" }
    if ($LASTEXITCODE -ne 0 -and -not $AllowFailure -and $null -ne $script:installChanges) { throw "Client CLI $Cli failed (exit $LASTEXITCODE)." }
}

# Remove the user-scope dwg-mcp entry of a CLI client (IC-CLI-07). The CLI goes
# first; the config file is then read back, because a missing CLI or a failed
# `mcp remove` must not read as removed. An entry still there is cut out of
# the file directly (JSON for claude, TOML for codex/grok); if it survives
# that too, the client is reported failed and the run ends partial.
function Remove-CliClientEntry {
    [CmdletBinding(SupportsShouldProcess = $true)]
    param($Spec, $Cli, $Report)
    $before = Get-DwgClientEntry $Spec
    if ($before.HasEntry -eq $false) {
        $Report.Add("$($Spec.Name): no dwg-mcp entry")
        Add-BwClientResult $Spec.Name 'unchanged' $before.Path 'no dwg-mcp entry'
        return
    }
    $preview = -not $PSCmdlet.ShouldProcess($Spec.Name, 'remove dwg-mcp from the client')
    # A config that cannot be read fails the run below; a preview reports it the same way.
    if ($preview -and $null -ne $before.HasEntry) {
        $Report.Add("$($Spec.Name): previewed")
        Add-BwClientResult $Spec.Name 'skipped' $before.Path 'dry_run'
        return
    }
    if ($Cli -and -not $preview) {
        switch ($Spec.Name) {
            'claude' { $null = Invoke-ClientCli claude @('mcp', 'remove', 'dwg-mcp', '-s', 'user') -AllowFailure }
            'codex'  { $null = Invoke-ClientCli codex @('mcp', 'remove', 'dwg-mcp') -AllowFailure }
            'grok'   { $null = Invoke-ClientCli grok @('mcp', 'remove', '--scope', 'user', 'dwg-mcp') -AllowFailure }
        }
    }
    $after = Get-DwgClientEntry $Spec
    $fileStatus = $null
    if ($after.HasEntry -and $after.Path) {
        if ($after.Path -match '(?i)\.toml$') { $fileStatus = Remove-TomlMcpTable -Path $after.Path }
        else { $fileStatus = Set-McpConfigEntry -Path $after.Path -RootKey $Spec.RootKey -EntryKind $Spec.EntryKind -Remove }
        $after = Get-DwgClientEntry $Spec
    }
    if ($after.HasEntry -eq $false) {
        $Report.Add("$($Spec.Name): removed")
        Add-BwClientResult $Spec.Name 'removed' $after.Path $null
    } else {
        $reason = if ($null -eq $after.HasEntry -or $fileStatus -eq 'skipped') { 'config file could not be read; cannot confirm the dwg-mcp entry is removed' }
            elseif ($Cli) { "$($Spec.Cli) mcp remove left the dwg-mcp entry in place" } else { "$($Spec.Cli) CLI not on PATH and the entry could not be removed from the file" }
        $Report.Add("$($Spec.Name): failed - $reason")
        Add-BwClientResult $Spec.Name 'failed' $after.Path $reason
    }
}

# Caught client write/CLI errors participate in the same install recovery plan.
function Invoke-McpClientWiring {
    [CmdletBinding(SupportsShouldProcess = $true)]
    param([string[]]$Clients, [string]$Exe, [ValidateSet('Add', 'Remove')][string]$Mode)
    $report = New-Object System.Collections.Generic.List[string]
    $requested = @($Clients | Where-Object { $_ -and $_ -ne 'none' })
    if ($requested.Count -eq 0) { return $report }

    $specs = Get-McpClientSpecs
    if ($requested | Where-Object { $_ -in @('auto', 'all', 'Auto') }) {
        $requested = @($specs | Where-Object { Test-McpClientDetected $_ } | ForEach-Object { $_.Name })
        # Claude Desktop takes the .mcpb extension.
        if ($Mode -eq 'Add') { $requested = @($requested | Where-Object { $_ -ne 'claude-desktop' }) }
        if ($requested.Count -eq 0) { $report.Add('auto: no MCP clients detected'); return $report }
    }

    foreach ($name in $requested) {
        $spec = $specs | Where-Object { $_.Name -eq $name } | Select-Object -First 1
        if (-not $spec) { $report.Add("${name}: unknown client"); continue }
        try {
            switch ($spec.Kind) {
                'cli' {
                    $cli = Get-Command $spec.Cli -ErrorAction SilentlyContinue
                    if ($Mode -eq 'Remove') {
                        Remove-CliClientEntry $spec $cli $report
                        continue
                    }
                    if ($spec.Name -eq 'claude' -and $spec.Paths -and (Test-Path $spec.Paths[0]) -and
                        (-not $cli -or ($Mode -eq 'Add' -and (Test-McpConfigHasEntry $spec.Paths[0] $spec.RootKey)))) {
                        # ~/.claude.json carries the user-scope mcpServers key -
                        # same shape as file clients. Used without the CLI on
                        # PATH, and for an existing entry: `claude mcp add`
                        # refuses to replace one, so it could never be repointed.
                        $st = Set-McpConfigEntry -Path (Resolve-McpConfigPath $spec) -RootKey $spec.RootKey -EntryKind $spec.EntryKind -Exe $Exe -Remove:($Mode -eq 'Remove')
                        $report.Add("claude: $st (~/.claude.json)")
                        Add-BwClientResult 'claude' (ConvertTo-BwClientAction $st) $spec.Paths[0] $null
                        continue
                    }
                    if (-not $cli) {
                        $report.Add("$($spec.Name): $($spec.Cli) CLI not on PATH")
                        Add-BwClientResult $spec.Name 'skipped' $null "$($spec.Cli) CLI not on PATH"
                        continue
                    }
                    if ($Mode -eq 'Add') {
                        if ($spec.Name -eq 'codex') {
                            $status = Set-CodexConfigCommand -Path $spec.Paths[0] -Exe $Exe
                            if ($status) {
                                $report.Add("codex: $status -> $($spec.Paths[0])")
                                Add-BwClientResult 'codex' (ConvertTo-BwClientAction $status) $spec.Paths[0] $null
                                continue
                            }
                        }
                        if (-not $PSCmdlet.ShouldProcess($spec.Name, 'wire dwg-mcp via client CLI')) {
                            $report.Add("$($spec.Name): previewed")
                            Add-BwClientResult $spec.Name 'skipped' $spec.Paths[0] 'dry_run'
                            continue
                        }
                        if (-not $spec.Paths) { throw 'CLI client has no verified recovery path.' }
                        foreach ($path in $spec.Paths) { Register-InstallFile $path }
                        switch ($spec.Name) {
                            'claude' {
                                # User scope only. A project/local entry is the
                                # user's own and is reported below, never removed.
                                $out = Invoke-ClientCli claude @('mcp', 'add', '-s', 'user', 'dwg-mcp', '--', $Exe)
                                $verify = Invoke-ClientCli claude @('mcp', 'get', 'dwg-mcp')
                            }
                            'codex' {
                                $toml = Join-Path ($(if ($env:CODEX_HOME) { $env:CODEX_HOME } else { Join-Path $env:USERPROFILE '.codex' })) 'config.toml'
                                $oldArgs = Read-CodexEntryArgs $toml
                                $out = Invoke-ClientCli codex (@('mcp', 'add', 'dwg-mcp', '--', $Exe) + @($oldArgs))
                                $verify = Invoke-ClientCli codex @('mcp', 'get', 'dwg-mcp', '--json')
                            }
                            'grok' {
                                $out = Invoke-ClientCli grok @('mcp', 'add', '--scope', 'user', '--transport', 'stdio', 'dwg-mcp', $Exe)
                                $verify = Invoke-ClientCli grok @('mcp', 'list')
                            }
                        }
                        # A refused add leaves the old entry in place; `get`
                        # still finds dwg-mcp, so it must not read as wired.
                        if (($out | Out-String) -match 'already exists') {
                            $report.Add("$($spec.Name): existing dwg-mcp entry left unchanged - inspect it with $($spec.Cli) mcp list")
                            Add-BwClientResult $spec.Name 'unchanged' $spec.Paths[0] 'existing entry left unchanged'
                            continue
                        }
                        $verified = ($verify | Out-String) -match 'dwg-mcp'
                        $report.Add("$($spec.Name): " + $(if ($verified) { 'wired' } else { 'wired (verify inconclusive - check the client)' }))
                        Add-BwClientResult $spec.Name 'added' $spec.Paths[0] $(if ($verified) { $null } else { 'verify inconclusive' })
                        if (($spec.Name -eq 'grok' -and ($verify | Out-String) -match '\(project\)') -or
                            ($spec.Name -eq 'claude' -and ($verify | Out-String) -match '(?i)scope:\s*(local|project)')) {
                            $report.Add("$($spec.Name): a project-scope entry may shadow the user one - check $($spec.Cli) mcp list from the project folder")
                            Add-BwWarning 'PROJECT_ENTRY_SHADOWS' "$($spec.Name): a project or local dwg-mcp entry may shadow the user entry; it was left unchanged."
                        }
                    }
                }
                'file' {
                    if ($Mode -eq 'Add' -and -not (Test-McpClientDetected $spec)) {
                        $report.Add("$($spec.Name): not detected - skipping (checked: $($spec.DetectPaths -join '; '))")
                        Add-BwClientResult $spec.Name 'skipped' $null 'not detected'
                        continue
                    }
                    $path = Resolve-McpConfigPath $spec
                    if (-not $path) {
                        $report.Add("$($spec.Name): no config file found - wire it manually per the README")
                        Add-BwClientResult $spec.Name 'skipped' $null 'no config file found'
                        continue
                    }
                    $status = Set-McpConfigEntry -Path $path -RootKey $spec.RootKey -EntryKind $spec.EntryKind -Exe $Exe -Remove:($Mode -eq 'Remove')
                    $report.Add("$($spec.Name): $status -> $path")
                    if ($Mode -eq 'Remove' -and $status -eq 'skipped') {
                        # IC-CLI-07: an unreadable config cannot confirm the entry is gone; -WhatIf predicts the same.
                        Add-BwClientResult $spec.Name 'failed' $path 'config file could not be read; cannot confirm the dwg-mcp entry is removed'
                    } else {
                        Add-BwClientResult $spec.Name (ConvertTo-BwClientAction $status) $path $(if ($status -eq 'custom') { 'custom entry left unchanged' } elseif ($status -eq 'skipped') { 'config is not valid JSON' } else { $null })
                    }
                    # Some apps (Claude Desktop) persist their config from
                    # memory on quit - an edit made while the app runs can be
                    # overwritten. Surface it instead of silently losing the entry.
                    if ($spec.ProcName -and $status -in @('added', 'created', 'repointed', 'removed')) {
                        $running = @(Get-Process -Name $spec.ProcName -ErrorAction SilentlyContinue |
                            Where-Object { -not $spec.ProcPathLike -or $_.Path -like $spec.ProcPathLike })
                        if ($running.Count) {
                            $report.Add("$($spec.Name): app is running - fully quit it and verify the entry survives before trusting it")
                        }
                    }
                }
                'deeplink' {
                    if ($Mode -eq 'Remove') {
                        $report.Add('cherry-studio: remove dwg-mcp in Settings -> MCP Servers')
                        Add-BwClientResult 'cherry-studio' 'handoff' $null 'remove dwg-mcp in Settings -> MCP Servers'
                        continue
                    }
                    $json = '{"mcpServers":{"dwg-mcp":{"command":"' + $Exe.Replace('\', '\\') + '","args":[]}}}'
                    $url = 'cherrystudio://mcp/install?servers=' + [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($json))
                    $report.Add('cherry-studio: open this URL to install: ' + $url)
                    Add-BwClientResult 'cherry-studio' 'handoff' $null ('open this URL to install: ' + $url)
                }
            }
        } catch {
            if ($null -ne $script:installChanges) { throw (New-BwInstallError 'failed_rolled_back' 'CLIENT_FAILED' "Client $($spec.Name) failed: $($_.Exception.Message)") }
            $report.Add("$($spec.Name): failed - $($_.Exception.Message)")
            Add-BwClientResult $spec.Name 'failed' $null $_.Exception.Message
        }
    }
    return $report
}

function Get-InstallGuidePath([string]$ScriptRoot) {
    if ($ScriptRoot) {
        foreach ($candidate in @((Join-Path $ScriptRoot 'README.md'), (Join-Path (Split-Path -Parent $ScriptRoot) 'README.md'))) {
            if (Test-Path -LiteralPath $candidate -PathType Leaf) { return $candidate }
        }
    }
    return 'https://github.com/bimwright/dwg-mcp/blob/master/README.md'
}

# `powershell -File` passes "-Years 2024,2027" and "-Client cursor,claude" as one
# string, which [int[]] read as 20242027 and ValidateSet rejected. Split comma or
# space lists here so -File and in-session calls bind the same values.
function Split-ListArgument([object[]]$Values) {
    return @($Values | ForEach-Object { "$_" -split '[,\s]+' } | Where-Object { $_ })
}

function Resolve-YearsArgument([object[]]$Values) {
    return @(foreach ($year in (Split-ListArgument $Values)) {
        if ($year -notmatch '^\d{4}$' -or [int]$year -lt 2022 -or [int]$year -gt 2027) {
            throw (New-BwInstallError 'invalid_arguments' 'INVALID_ARGUMENT' "-Years accepts AutoCAD years 2022-2027; got '$year'.")
        }
        [int]$year
    })
}

function Resolve-ClientArgument([object[]]$Values) {
    $known = @('none', 'auto', 'all',
        'claude', 'claude-desktop', 'codex', 'grok',
        'cursor', 'cline', 'gemini', 'antigravity', 'devin', 'lmstudio',
        'kiro', 'qwen', 'windsurf', 'opencode', 'kilo', 'vscode', 'kun',
        'zed', 'cherry-studio')
    $names = @(Split-ListArgument $Values)
    $unknown = @($names | Where-Object { $known -notcontains $_ })
    if ($unknown.Count) { throw (New-BwInstallError 'invalid_arguments' 'INVALID_ARGUMENT' "Unknown -Client value(s): $($unknown -join ', '). Valid: $($known -join ', ').") }
    return $names
}

# --- installer contract (BW-INSTALL-001) ---------------------------------

# Every client record carries the full IC-OUT-05 shape: the state is read back
# after the change, so has_entry/points_to_current describe the result.
function Add-BwClientResult([string]$Id, [string]$Action, [string]$Path, [string]$Reason) {
    $spec = @(Get-McpClientSpecs | Where-Object { $_.Name -eq $Id }) | Select-Object -First 1
    $entry = if ($spec) { Get-DwgClientEntry $spec } else { $null }
    $exe = Join-Path $script:ServerInstallRoot 'dwg-mcp.exe'
    $hasEntry = if ($entry) { $entry.HasEntry } else { $null }
    $command = if ($entry) { $entry.Command } else { $null }
    Add-BwResultItem 'clients' ([ordered]@{ id = $Id; detected = $(if ($spec) { [bool](Test-McpClientDetected $spec) } else { $false })
        has_entry = $hasEntry; points_to_current = $(if ($hasEntry -and $command) { Test-SamePath $command $exe } elseif ($hasEntry) { $false } else { $null })
        command = $command; action = $Action; scope = 'user'; path = $(if ($Path) { $Path } elseif ($entry) { $entry.Path } else { $null }); reason = $Reason })
}

function ConvertTo-BwClientAction([string]$Status) {
    switch ($Status) {
        'created'   { return 'added' }
        'added'     { return 'added' }
        'repointed' { return 'repointed' }
        'already'   { return 'unchanged' }
        'removed'   { return 'removed' }
        'absent'    { return 'unchanged' }
        default     { return 'skipped' }
    }
}

# AutoCAD years this package ships (bundle\Contents\<year>).
function Get-PackageYears {
    if (-not $script:bundleSourceDir) { return @() }
    return @(Get-ChildItem -LiteralPath (Join-Path $script:bundleSourceDir 'Contents') -Directory -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -match '^\d{4}$' } | ForEach-Object { [int]$_.Name } | Sort-Object)
}

function Get-ManagedYears {
    if (-not (Test-DwgMcpBundle $script:bundleTargetRoot)) { return @() }
    return @(Get-BundleYears $script:bundleTargetRoot)
}

# One path normalizer used for every path comparison: accept / or \, resolve
# via GetFullPath, strip trailing \ (except roots), and reject non-rooted or
# malformed strings without throwing.
function ConvertTo-DwgNormalizedPath([string]$Path) {
    if ([string]::IsNullOrWhiteSpace($Path)) { return $null }
    $candidate = $Path.Trim()
    if ($candidate -notmatch '^(?:[A-Za-z]:[\\/]|[\\/]{2}[^\\/])') { return $null }
    try { $full = [IO.Path]::GetFullPath($candidate.Replace('/', '\')) } catch { return $null }
    $root = [IO.Path]::GetPathRoot($full)
    if ($root -and $full.Length -gt $root.Length) { $full = $full.TrimEnd('\') }
    return $full
}

function Test-SamePath([string]$A, [string]$B) {
    $na = ConvertTo-DwgNormalizedPath $A
    $nb = ConvertTo-DwgNormalizedPath $B
    if (-not $na -or -not $nb) { return $false }
    return [string]::Equals($na, $nb, [StringComparison]::OrdinalIgnoreCase)
}

# True when $Path is inside $Folder (by full path segment, case-insensitive).
# When -AllowEqual is set, $Path equal to $Folder also matches.
function Test-DwgPathInFolder([string]$Path, [string]$Folder, [switch]$AllowEqual) {
    $np = ConvertTo-DwgNormalizedPath $Path
    $nf = ConvertTo-DwgNormalizedPath $Folder
    if (-not $np -or -not $nf) { return $false }
    if ($AllowEqual -and [string]::Equals($np, $nf, [StringComparison]::OrdinalIgnoreCase)) { return $true }
    $prefix = $nf.TrimEnd('\') + '\'
    return $np.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)
}

function Test-DwgServerExeCommand([string]$Command) {
    if ([string]::IsNullOrWhiteSpace($Command)) { return $false }
    try { $leaf = [IO.Path]::GetFileName($Command.Trim().Replace('/', '\')) } catch { return $false }
    return ($leaf -in @('dwg-mcp.exe', 'Bimwright.Dwg.Server.exe'))
}

function Get-DwgCandidateArgPaths([string[]]$EntryArgs) {
    $paths = New-Object System.Collections.Generic.List[string]
    foreach ($arg in @($EntryArgs)) {
        if ([string]::IsNullOrWhiteSpace($arg)) { continue }
        $trimmed = $arg.Trim()
        $unquoted = $trimmed
        if ($unquoted.Length -ge 2 -and (($unquoted.StartsWith('"') -and $unquoted.EndsWith('"')) -or ($unquoted.StartsWith("'") -and $unquoted.EndsWith("'")))) {
            $unquoted = $unquoted.Substring(1, $unquoted.Length - 2)
        }
        $norm = ConvertTo-DwgNormalizedPath $unquoted
        if ($norm) { $paths.Add($norm); continue }
        $eq = $trimmed.IndexOf('=')
        if ($eq -gt 0 -and $eq + 1 -lt $trimmed.Length) {
            $rhs = $trimmed.Substring($eq + 1).Trim()
            if ($rhs.Length -ge 2 -and (($rhs.StartsWith('"') -and $rhs.EndsWith('"')) -or ($rhs.StartsWith("'") -and $rhs.EndsWith("'")))) {
                $rhs = $rhs.Substring(1, $rhs.Length - 2)
            }
            $norm = ConvertTo-DwgNormalizedPath $rhs
            if ($norm) { $paths.Add($norm) }
        }
    }
    return @($paths.ToArray())
}

function Test-JsonObject($Value) {
    if ($null -eq $Value) { return $false }
    if ($Value -is [System.Collections.IDictionary]) { return $true }
    if (($Value -is [string]) -or ($Value -is [ValueType]) -or ($Value -is [System.Collections.IEnumerable])) { return $false }
    return ($Value -is [psobject])
}

function Get-JsonProperty($Object, [string]$Name) {
    if ($null -eq $Object) { return [pscustomobject]@{ Found = $false; Value = $null } }
    if ($Object -is [System.Collections.IDictionary]) {
        foreach ($k in $Object.Keys) {
            if ($k -ceq $Name) { return [pscustomobject]@{ Found = $true; Value = $Object[$k] } }
        }
        return [pscustomobject]@{ Found = $false; Value = $null }
    }
    $prop = $Object.PSObject.Properties[$Name]
    if ($null -ne $prop -and $prop.Name -ceq $Name) { return [pscustomobject]@{ Found = $true; Value = $prop.Value } }
    return [pscustomobject]@{ Found = $false; Value = $null }
}

function ConvertTo-StringArray($Value) {
    if ($null -eq $Value) { return [pscustomobject]@{ Valid = $true; Items = @() } }
    if (($Value -is [string]) -or ($Value -is [System.Collections.IDictionary]) -or -not ($Value -is [System.Collections.IEnumerable])) {
        return [pscustomobject]@{ Valid = $false; Items = @() }
    }
    $items = New-Object System.Collections.Generic.List[string]
    foreach ($item in $Value) {
        if (-not ($item -is [string])) { return [pscustomobject]@{ Valid = $false; Items = @() } }
        $items.Add($item)
    }
    return [pscustomobject]@{ Valid = $true; Items = @($items.ToArray()) }
}

function Read-DwgJsonEntryObject($EntryObj, [string]$EntryKind) {
    if (-not (Test-JsonObject $EntryObj)) {
        return [pscustomobject]@{ Command = $null; Args = @(); UnreadableReason = 'dwg-mcp entry is not a JSON object' }
    }
    $cmdProp = Get-JsonProperty $EntryObj 'command'
    if (-not $cmdProp.Found) {
        return [pscustomobject]@{ Command = $null; Args = @(); UnreadableReason = 'dwg-mcp entry has no command' }
    }
    switch ($EntryKind) {
        'opencode' {
            $arr = ConvertTo-StringArray $cmdProp.Value
            if (-not $arr.Valid -or $arr.Items.Count -eq 0 -or [string]::IsNullOrWhiteSpace($arr.Items[0])) {
                return [pscustomobject]@{ Command = $null; Args = @(); UnreadableReason = 'dwg-mcp entry command is not a non-empty string array' }
            }
            $entryArgs = @()
            if ($arr.Items.Count -gt 1) { $entryArgs = @($arr.Items[1..($arr.Items.Count - 1)]) }
            return [pscustomobject]@{ Command = $arr.Items[0]; Args = $entryArgs; UnreadableReason = $null }
        }
        'zed' {
            if (Test-JsonObject $cmdProp.Value) {
                $pathProp = Get-JsonProperty $cmdProp.Value 'path'
                if (-not $pathProp.Found -or -not ($pathProp.Value -is [string]) -or [string]::IsNullOrWhiteSpace($pathProp.Value)) {
                    return [pscustomobject]@{ Command = $null; Args = @(); UnreadableReason = 'dwg-mcp entry command object has no string path' }
                }
                $argsProp = Get-JsonProperty $cmdProp.Value 'args'
                $entryArgs = @()
                if ($argsProp.Found -and $null -ne $argsProp.Value) {
                    $arr = ConvertTo-StringArray $argsProp.Value
                    if (-not $arr.Valid) {
                        return [pscustomobject]@{ Command = $null; Args = @(); UnreadableReason = 'dwg-mcp entry command.args is not a string array' }
                    }
                    $entryArgs = $arr.Items
                }
                return [pscustomobject]@{ Command = $pathProp.Value; Args = $entryArgs; UnreadableReason = $null }
            }
            if (($cmdProp.Value -is [string]) -and -not [string]::IsNullOrWhiteSpace($cmdProp.Value)) {
                $argsProp = Get-JsonProperty $EntryObj 'args'
                $entryArgs = @()
                if ($argsProp.Found -and $null -ne $argsProp.Value) {
                    $arr = ConvertTo-StringArray $argsProp.Value
                    if (-not $arr.Valid) {
                        return [pscustomobject]@{ Command = $null; Args = @(); UnreadableReason = 'dwg-mcp entry args is not a string array' }
                    }
                    $entryArgs = $arr.Items
                }
                return [pscustomobject]@{ Command = $cmdProp.Value; Args = $entryArgs; UnreadableReason = $null }
            }
            return [pscustomobject]@{ Command = $null; Args = @(); UnreadableReason = 'dwg-mcp entry command is not a string or path object' }
        }
        default {
            if (-not ($cmdProp.Value -is [string]) -or [string]::IsNullOrWhiteSpace($cmdProp.Value)) {
                return [pscustomobject]@{ Command = $null; Args = @(); UnreadableReason = 'dwg-mcp entry has no string command' }
            }
            $argsProp = Get-JsonProperty $EntryObj 'args'
            $entryArgs = @()
            if ($argsProp.Found -and $null -ne $argsProp.Value) {
                $arr = ConvertTo-StringArray $argsProp.Value
                if (-not $arr.Valid) {
                    return [pscustomobject]@{ Command = $null; Args = @(); UnreadableReason = 'dwg-mcp entry args is not a string array' }
                }
                $entryArgs = $arr.Items
            }
            return [pscustomobject]@{ Command = $cmdProp.Value; Args = $entryArgs; UnreadableReason = $null }
        }
    }
}

function Read-DwgJsonClientEntry([string]$Text, [string]$Path, $Spec) {
    $rootKey = if ($Spec.RootKey) { $Spec.RootKey } else { 'mcpServers' }
    $entryKind = if ($Spec.EntryKind) { $Spec.EntryKind } else { 'standard' }
    $rootOpen = Skip-JsonSpace $Text 0
    if ($rootOpen -ge $Text.Length) {
        try { $null = ConvertFrom-JsoncText $Text } catch {
            if ($_.Exception.Message -match 'Unterminated block comment') {
                return [pscustomobject]@{ Id = $Spec.Name; Path = $Path; HasEntry = $null; Command = $null; Args = @(); UnreadableReason = 'config file is not valid JSON' }
            }
        }
        return [pscustomobject]@{ Id = $Spec.Name; Path = $Path; HasEntry = $false; Command = $null; Args = @(); UnreadableReason = $null }
    }
    if ($Text[$rootOpen] -ne '{') {
        return [pscustomobject]@{ Id = $Spec.Name; Path = $Path; HasEntry = $null; Command = $null; Args = @(); UnreadableReason = 'config file is not a JSON object' }
    }
    # The whole file must be valid JSONC: syntax errors elsewhere could hide an
    # entry, and an entry read from a broken file is not known for sure.
    try { $doc = ConvertFrom-JsoncText $Text }
    catch {
        return [pscustomobject]@{ Id = $Spec.Name; Path = $Path; HasEntry = $null; Command = $null; Args = @(); UnreadableReason = 'config file is not valid JSON' }
    }
    $keySpan = Get-JsonMemberSpan $Text $rootOpen $rootKey
    if ($null -ne $keySpan -and $keySpan.ValueStart -lt $Text.Length -and $Text[$keySpan.ValueStart] -eq '{') {
        $entrySpan = Get-JsonMemberSpan $Text $keySpan.ValueStart 'dwg-mcp'
        if ($null -ne $entrySpan) {
            $member = $Text.Substring($entrySpan.ValueStart, $entrySpan.MemberEnd - $entrySpan.ValueStart)
            try { $parsed = ConvertFrom-JsoncText $member }
            catch {
                return [pscustomobject]@{ Id = $Spec.Name; Path = $Path; HasEntry = $true; Command = $null; Args = @(); UnreadableReason = 'could not parse dwg-mcp entry' }
            }
            $read = Read-DwgJsonEntryObject $parsed $entryKind
            return [pscustomobject]@{ Id = $Spec.Name; Path = $Path; HasEntry = $true; Command = $read.Command; Args = @($read.Args); UnreadableReason = $read.UnreadableReason }
        }
    }
    # Entry not found by span scan: still read escaped keys.
    if (-not (Test-JsonObject $doc)) {
        return [pscustomobject]@{ Id = $Spec.Name; Path = $Path; HasEntry = $null; Command = $null; Args = @(); UnreadableReason = 'config file is not a JSON object' }
    }
    $rootProp = Get-JsonProperty $doc $rootKey
    if ($rootProp.Found -and (Test-JsonObject $rootProp.Value)) {
        $entryProp = Get-JsonProperty $rootProp.Value 'dwg-mcp'
        if ($entryProp.Found) {
            $read = Read-DwgJsonEntryObject $entryProp.Value $entryKind
            return [pscustomobject]@{ Id = $Spec.Name; Path = $Path; HasEntry = $true; Command = $read.Command; Args = @($read.Args); UnreadableReason = $read.UnreadableReason }
        }
    }
    return [pscustomobject]@{ Id = $Spec.Name; Path = $Path; HasEntry = $false; Command = $null; Args = @(); UnreadableReason = $null }
}

function Read-TomlStringToken([string]$Text, [int]$Index) {
    if ($Index -lt 0 -or $Index -ge $Text.Length) { return $null }
    $quote = $Text[$Index]
    if ($quote -eq '"') {
        if ($Index + 2 -lt $Text.Length -and $Text.Substring($Index, 3) -eq '"""') { return $null }
        $i = $Index + 1
        while ($i -lt $Text.Length) {
            $c = $Text[$i]
            if ($c -eq "`r" -or $c -eq "`n") { return $null }
            if ($c -eq '\') { $i += 2; continue }
            if ($c -eq '"') {
                $raw = $Text.Substring($Index, $i - $Index + 1)
                try { $val = $raw | ConvertFrom-Json } catch { return $null }
                if (-not ($val -is [string])) { return $null }
                return [pscustomobject]@{ Value = $val; NextIndex = $i + 1 }
            }
            $i++
        }
        return $null
    }
    if ($quote -eq "'") {
        if ($Index + 2 -lt $Text.Length -and $Text.Substring($Index, 3) -eq "'''") { return $null }
        $i = $Index + 1
        while ($i -lt $Text.Length) {
            $c = $Text[$i]
            if ($c -eq "`r" -or $c -eq "`n") { return $null }
            if ($c -eq "'") {
                return [pscustomobject]@{ Value = $Text.Substring($Index + 1, $i - $Index - 1); NextIndex = $i + 1 }
            }
            $i++
        }
        return $null
    }
    return $null
}

function Skip-TomlArraySpace([string]$Text, [int]$Index) {
    while ($Index -lt $Text.Length) {
        $c = $Text[$Index]
        if ($c -eq ' ' -or $c -eq "`t" -or $c -eq "`r" -or $c -eq "`n") { $Index++; continue }
        if ($c -eq '#') {
            while ($Index -lt $Text.Length -and $Text[$Index] -ne "`n") { $Index++ }
            continue
        }
        break
    }
    return $Index
}

function Test-TomlLineEnd([string]$Text, [int]$Index) {
    while ($Index -lt $Text.Length) {
        $c = $Text[$Index]
        if ($c -eq ' ' -or $c -eq "`t") { $Index++; continue }
        if ($c -eq '#') { return $true }
        if ($c -eq "`r" -or $c -eq "`n") { return $true }
        return $false
    }
    return $true
}

function Read-DwgTomlClientEntry([string]$Text, [string]$Path, [string]$ClientId) {
    $tables = [regex]::Matches($Text, '(?ms)^[ \t]*\[mcp_servers\.(?:"dwg-mcp"|''dwg-mcp''|dwg-mcp)\][ \t]*(?:#[^\r\n]*)?\r?$(?<body>.*?)(?=^[ \t]*\[|\z)')
    if ($tables.Count -eq 0) {
        if ($Text -match '(?m)^[ \t]*(?:\[mcp_servers\.(?:"dwg-mcp"|''dwg-mcp''|dwg-mcp)(?![A-Za-z0-9_-])|(?:mcp_servers\.)?(?:"dwg-mcp"|''dwg-mcp''|dwg-mcp)(?:\.[A-Za-z0-9_-]+)*[ \t]*=)') {
            return [pscustomobject]@{ Id = $ClientId; Path = $Path; HasEntry = $true; Command = $null; Args = @(); UnreadableReason = 'could not parse TOML dwg-mcp entry' }
        }
        return [pscustomobject]@{ Id = $ClientId; Path = $Path; HasEntry = $false; Command = $null; Args = @(); UnreadableReason = $null }
    }
    if ($tables.Count -gt 1) {
        return [pscustomobject]@{ Id = $ClientId; Path = $Path; HasEntry = $true; Command = $null; Args = @(); UnreadableReason = 'multiple TOML dwg-mcp tables' }
    }
    $body = $tables[0].Groups['body'].Value
    $cmdMatches = [regex]::Matches($body, '(?m)^[ \t]*command[ \t]*=[ \t]*')
    if ($cmdMatches.Count -eq 0) {
        return [pscustomobject]@{ Id = $ClientId; Path = $Path; HasEntry = $true; Command = $null; Args = @(); UnreadableReason = 'TOML dwg-mcp entry has no command' }
    }
    if ($cmdMatches.Count -gt 1) {
        return [pscustomobject]@{ Id = $ClientId; Path = $Path; HasEntry = $true; Command = $null; Args = @(); UnreadableReason = 'TOML dwg-mcp entry has multiple command keys' }
    }
    $cmdTok = Read-TomlStringToken $body ($cmdMatches[0].Index + $cmdMatches[0].Length)
    if ($null -eq $cmdTok -or -not (Test-TomlLineEnd $body $cmdTok.NextIndex) -or [string]::IsNullOrWhiteSpace($cmdTok.Value)) {
        return [pscustomobject]@{ Id = $ClientId; Path = $Path; HasEntry = $true; Command = $null; Args = @(); UnreadableReason = 'TOML dwg-mcp entry has no valid string command' }
    }

    $entryArgs = New-Object System.Collections.Generic.List[string]
    $argsMatches = [regex]::Matches($body, '(?m)^[ \t]*args[ \t]*=[ \t]*')
    if ($argsMatches.Count -gt 1) {
        return [pscustomobject]@{ Id = $ClientId; Path = $Path; HasEntry = $true; Command = $null; Args = @(); UnreadableReason = 'TOML dwg-mcp entry has multiple args keys' }
    }
    if ($argsMatches.Count -eq 1) {
        $pos = $argsMatches[0].Index + $argsMatches[0].Length
        if ($pos -ge $body.Length -or $body[$pos] -ne '[') {
            return [pscustomobject]@{ Id = $ClientId; Path = $Path; HasEntry = $true; Command = $null; Args = @(); UnreadableReason = 'TOML dwg-mcp args is not an array' }
        }
        $pos++
        $closed = $false
        while ($pos -lt $body.Length) {
            $pos = Skip-TomlArraySpace $body $pos
            if ($pos -ge $body.Length) { break }
            if ($body[$pos] -eq ']') {
                $pos++
                if (-not (Test-TomlLineEnd $body $pos)) {
                    return [pscustomobject]@{ Id = $ClientId; Path = $Path; HasEntry = $true; Command = $null; Args = @(); UnreadableReason = 'TOML dwg-mcp args has unexpected trailing content' }
                }
                $closed = $true
                break
            }
            $argTok = Read-TomlStringToken $body $pos
            if ($null -eq $argTok) {
                return [pscustomobject]@{ Id = $ClientId; Path = $Path; HasEntry = $true; Command = $null; Args = @(); UnreadableReason = 'TOML dwg-mcp args contains an invalid element' }
            }
            $entryArgs.Add($argTok.Value)
            $pos = Skip-TomlArraySpace $body $argTok.NextIndex
            if ($pos -lt $body.Length -and $body[$pos] -eq ',') { $pos++; continue }
            if ($pos -lt $body.Length -and $body[$pos] -eq ']') { continue }
            return [pscustomobject]@{ Id = $ClientId; Path = $Path; HasEntry = $true; Command = $null; Args = @(); UnreadableReason = 'TOML dwg-mcp args array is malformed' }
        }
        if (-not $closed) {
            return [pscustomobject]@{ Id = $ClientId; Path = $Path; HasEntry = $true; Command = $null; Args = @(); UnreadableReason = 'TOML dwg-mcp args array is unterminated' }
        }
    }
    return [pscustomobject]@{ Id = $ClientId; Path = $Path; HasEntry = $true; Command = $cmdTok.Value; Args = @($entryArgs.ToArray()); UnreadableReason = $null }
}

# The dwg-mcp entry a client has now: config path, whether it exists, command
# and args read by the client's shape (never env or other members), and any
# reason the entry could not be read.
function Get-DwgClientEntry($Spec) {
    $path = $null
    if ($Spec.Kind -eq 'file') { $path = Resolve-McpConfigPath $Spec }
    elseif ($Spec.Kind -eq 'cli' -and $Spec.Paths) { $path = $Spec.Paths[0] }
    if ($Spec.Kind -eq 'deeplink') { return [pscustomobject]@{ Id = $Spec.Name; Path = $null; HasEntry = $null; Command = $null; Args = @(); UnreadableReason = $null } }
    if (-not $path -or -not [IO.File]::Exists($path)) { return [pscustomobject]@{ Id = $Spec.Name; Path = $path; HasEntry = $false; Command = $null; Args = @(); UnreadableReason = $null } }
    try { $text = [IO.File]::ReadAllText($path) }
    catch { return [pscustomobject]@{ Id = $Spec.Name; Path = $path; HasEntry = $null; Command = $null; Args = @(); UnreadableReason = 'config file could not be read' } }
    if ($text -notmatch '\S') { return [pscustomobject]@{ Id = $Spec.Name; Path = $path; HasEntry = $false; Command = $null; Args = @(); UnreadableReason = $null } }
    if ($path -match '(?i)\.toml$') { return Read-DwgTomlClientEntry $text $path $Spec.Name }
    return Read-DwgJsonClientEntry $text $path $Spec
}

function Add-DwgUnknownReferenceWarning([string]$ClientId, [string]$Reason) {
    if (-not $script:bwResult) { return }
    $prefix = "${ClientId}: "
    if (@($script:bwResult.warnings | Where-Object { $_.code -eq 'CLIENT_REFERENCE_UNKNOWN' -and $_.message -like ($prefix + '*') }).Count) { return }
    Add-BwWarning 'CLIENT_REFERENCE_UNKNOWN' ("{0}: {1}" -f $ClientId, $Reason)
}

# Shared reference decision used by both -Inspect (Get-DwgOldServerCopies) and
# prune (Remove-StaleServerVersions). Returns normalized copy path -> List[clientId].
# When a client's entry cannot be read or uses an unknown launcher with no path
# under the product's server\ folder, every old copy counts as referenced by it
# and one CLIENT_REFERENCE_UNKNOWN warning is recorded per client.
function Get-DwgOldServerReferences([string]$InstallRoot, [string[]]$CopyDirs, $ClientEntries = $null) {
    $refsByCopy = @{}
    $normalizedCopies = @()
    foreach ($dir in @($CopyDirs)) {
        $norm = ConvertTo-DwgNormalizedPath $dir
        if (-not $norm) { continue }
        if (-not $refsByCopy.ContainsKey($norm)) {
            $refsByCopy[$norm] = New-Object System.Collections.Generic.List[string]
            $normalizedCopies += $norm
        }
    }
    if ($normalizedCopies.Count -eq 0) { return $refsByCopy }

    $normInstall = ConvertTo-DwgNormalizedPath $InstallRoot
    $serverParent = if ($normInstall) { ConvertTo-DwgNormalizedPath (Split-Path -Parent $normInstall) } else { $null }
    if ($null -eq $ClientEntries) {
        $ClientEntries = @(foreach ($spec in @(Get-McpClientSpecs)) { Get-DwgClientEntry $spec })
    }

    foreach ($entry in @($ClientEntries)) {
        if ($null -eq $entry) { continue }
        $clientId = [string]$entry.Id

        if ($entry.UnreadableReason) {
            foreach ($copy in $normalizedCopies) {
                if (-not $refsByCopy[$copy].Contains($clientId)) { $refsByCopy[$copy].Add($clientId) }
            }
            Add-DwgUnknownReferenceWarning $clientId ("{0}; keeping all old server copies." -f $entry.UnreadableReason)
            continue
        }

        if (-not $entry.HasEntry) { continue }

        $allPaths = New-Object System.Collections.Generic.List[string]
        $cmdNorm = ConvertTo-DwgNormalizedPath $entry.Command
        if ($cmdNorm) { $allPaths.Add($cmdNorm) }
        foreach ($ap in @(Get-DwgCandidateArgPaths $entry.Args)) { $allPaths.Add($ap) }

        $isProductExe = Test-DwgServerExeCommand $entry.Command
        $underServerParent = $false
        if ($serverParent) {
            foreach ($p in $allPaths) {
                if (Test-DwgPathInFolder $p $serverParent) { $underServerParent = $true; break }
            }
        }
        if (-not $isProductExe -and -not $underServerParent) {
            foreach ($copy in $normalizedCopies) {
                if (-not $refsByCopy[$copy].Contains($clientId)) { $refsByCopy[$copy].Add($clientId) }
            }
            Add-DwgUnknownReferenceWarning $clientId ("unknown launcher '{0}' does not name a path under {1}; keeping all old server copies." -f $entry.Command, $serverParent)
            continue
        }

        foreach ($copy in $normalizedCopies) {
            foreach ($p in $allPaths) {
                if (Test-DwgPathInFolder $p $copy -AllowEqual) {
                    if (-not $refsByCopy[$copy].Contains($clientId)) { $refsByCopy[$copy].Add($clientId) }
                    break
                }
            }
        }
    }
    return $refsByCopy
}

# Detected clients and clients that already have a dwg-mcp entry.
function Get-DwgClientStates([string]$Exe) {
    foreach ($spec in @(Get-McpClientSpecs)) {
        $detected = [bool](Test-McpClientDetected $spec)
        $entry = Get-DwgClientEntry $spec
        if (-not $detected -and -not $entry.HasEntry) { continue }
        $points = if ($entry.HasEntry -and $entry.Command) { Test-SamePath $entry.Command $Exe } elseif ($entry.HasEntry) { $false } else { $null }
        # Why -Client would refuse this client, so a caller can say so before asking for it.
        $unusable = if ($entry.UnreadableReason) { $entry.UnreadableReason } elseif (-not $points) { Get-ClientUnusableReason $spec }
        [ordered]@{ id = $spec.Name; detected = $detected; has_entry = $entry.HasEntry; points_to_current = $points
            command = $entry.Command; action = 'skipped'; scope = 'user'; path = $entry.Path
            reason = $(if ($unusable) { $unusable } else { 'not requested' }) }
    }
}

# Server copies beside current\: running or still named by a client entry.
function Get-DwgOldServerCopies([string]$InstallRoot, $ClientStates) {
    $parent = Split-Path -Parent $InstallRoot
    if (-not $parent -or -not (Test-Path -LiteralPath $parent -PathType Container)) { return }
    $dirs = @(Get-ChildItem -LiteralPath $parent -Directory | Where-Object {
        -not (Test-SamePath $_.FullName $InstallRoot) -and (Test-ServerCopy $_.FullName)
    })
    if ($dirs.Count -eq 0) { return }
    $refsByCopy = Get-DwgOldServerReferences -InstallRoot $InstallRoot -CopyDirs @($dirs | ForEach-Object { $_.FullName })
    foreach ($dir in $dirs) {
        $normDir = ConvertTo-DwgNormalizedPath $dir.FullName
        $refs = @()
        if ($normDir -and $refsByCopy.ContainsKey($normDir)) { $refs = @($refsByCopy[$normDir].ToArray()) }
        $running = (Test-BwExecutableRunning (Join-Path $dir.FullName 'dwg-mcp.exe')) -or
            (Test-BwExecutableRunning (Join-Path $dir.FullName 'Bimwright.Dwg.Server.exe'))
        [ordered]@{ path = $dir.FullName; running = $running; referenced_by = $refs }
    }
}

function Get-DwgLegacyRootState {
    $old = Join-Path $env:LOCALAPPDATA 'Bimwright\Dwg'
    $new = Join-Path $env:LOCALAPPDATA 'Bimwright\dwg-mcp'
    $status = if (-not (Test-Path -LiteralPath $old)) { if (Test-LegacyMigrationMarker $old $new) { 'migrated' } else { 'absent' } }
        elseif (-not (Test-Path -LiteralPath $new)) { 'pending' }
        elseif (Test-LegacyMigrationMarker $old $new) { 'retained' }
        else { 'conflict' }
    return [ordered]@{ path = $old; status = $status }
}

# The one plan -Inspect, -WhatIf and install follow (IC-YRS-01..03). -Years is
# exactly what changes: another managed year is kept as it is. Without -Years
# every managed year follows the package, and one it lacks is dropped.
function Get-DwgYearPlan([int[]]$Requested, [int[]]$Packed, [int[]]$Detected, [int[]]$Managed) {
    $selected = @(if ($Requested.Count) { $Requested | Sort-Object -Unique } else { $Packed | Where-Object { $Detected -contains $_ } })
    $others = @($Managed | Where-Object { $selected -notcontains $_ })
    # Plug-ins from before the data folder moved keep using the old folder, which
    # this install moves away: the new server could not find them, so none is kept.
    $keep = @(if ($Requested.Count -and (Get-DwgLegacyRootState).status -ne 'pending') { $others })
    $rest = @($others | Where-Object { $keep -notcontains $_ })
    return [pscustomobject]@{
        Selected  = $selected
        Keep      = $keep
        Refresh   = @($rest | Where-Object { $Packed -contains $_ })
        Drop      = @($rest | Where-Object { $Packed -notcontains $_ })
        NotPacked = @($selected | Where-Object { $Packed -notcontains $_ })
    }
}

# Version of an installed plug-in, for example 2.5.3+bf47ce05...; empty when unreadable.
function Get-DwgPluginVersion([int]$Year) {
    $dll = Join-Path $script:bundleTargetRoot ('Contents\{0}\Bimwright.Dwg.Plugin.Acad{1:00}.dll' -f $Year, ($Year - 2000))
    if (-not [IO.File]::Exists($dll)) { return '' }
    return ([string][Diagnostics.FileVersionInfo]::GetVersionInfo($dll).ProductVersion).Trim()
}

# State shared by -Inspect and install: package, host, what is installed now.
function Set-DwgResultState([int[]]$Packed, [int[]]$Selected, [int[]]$Managed) {
    if (-not $script:bwResult) { return }
    $receipt = Read-BwInstallReceipt $script:ServerInstallRoot
    Set-BwResultField 'package' ([ordered]@{ version = $script:setupVersion; commit = $(if ($script:manifest) { [string]$script:manifest.commit } else { $null }); packed_years = @($Packed) })
    Set-BwResultField 'host' ([ordered]@{ app = 'AutoCAD'; process = 'acad'; running = [bool]@(Get-Process -Name acad -ErrorAction SilentlyContinue).Count
        years_detected = @(Get-InstalledAutoCadYears); years_selected = @($Selected) })
    Set-BwResultField 'installed_before' ([ordered]@{ version = $(if ($receipt) { [string]$receipt.version } else { $null }); source = $(if ($receipt) { 'receipt' } else { 'unknown' }); plugin_years = @($Managed) })
    Set-BwResultField 'mcp_entry' ([ordered]@{ command = (Join-Path $script:ServerInstallRoot 'dwg-mcp.exe'); args = @() })
    Set-BwResultField 'data' ([ordered]@{ root = (Join-Path $env:LOCALAPPDATA 'Bimwright\dwg-mcp'); action = 'kept'; remaining = @() })
    Add-BwResultItem 'legacy_roots' (Get-DwgLegacyRootState)
    if ($script:bwResult.host.running) { Add-BwNextStep 'CLOSE_HOST' 'Close every AutoCAD window, then run the installer again.' }
}

function Add-DwgPluginResults([int[]]$Selected, [int[]]$Refresh, [int[]]$Drop, [int[]]$Managed, [int[]]$Packed, [int[]]$Keep = @()) {
    foreach ($year in $Selected) {
        $missing = $Packed.Count -and $Packed -notcontains $year
        Add-BwResultItem 'plugins' ([ordered]@{ year = $year; path = (Join-Path $script:bundleTargetRoot "Contents\$year")
            action = $(if ($missing) { 'blocked' } elseif ($Managed -contains $year) { 'updated' } else { 'installed' })
            reason = $(if ($missing) { 'not in this package' } else { $null }) })
    }
    foreach ($year in $Refresh) {
        Add-BwResultItem 'plugins' ([ordered]@{ year = $year; path = (Join-Path $script:bundleTargetRoot "Contents\$year"); action = 'refreshed'; reason = 'already installed; replaced from this package' })
    }
    foreach ($year in $Drop) {
        Add-BwResultItem 'plugins' ([ordered]@{ year = $year; path = (Join-Path $script:bundleTargetRoot "Contents\$year"); action = 'dropped'; reason = 'not in this package' })
        Add-BwWarning 'MANAGED_YEAR_DROPPED' "AutoCAD ${year}: this package has no plug-in for it, so the installed one is removed. Keep an older release for that year or use another AutoCAD year."
    }
    foreach ($year in $Keep) {
        Add-BwResultItem 'plugins' ([ordered]@{ year = $year; path = (Join-Path $script:bundleTargetRoot "Contents\$year"); action = 'unchanged'; reason = 'not selected' })
        $version = Get-DwgPluginVersion $year
        $release = $setupVersion.TrimStart('v')
        if ($version -eq ('{0}+{1}' -f $release, $(if ($manifest) { $manifest.commit }))) { continue }
        Add-BwWarning 'MANAGED_YEAR_KEPT' ("AutoCAD {0} was not selected, so it keeps its dwg-mcp plug-in ({1}) while the server becomes {2}. Some tools may not work in that AutoCAD until you run the installer again and select it." -f $year, $(if ($version) { $version.Split('+')[0] } else { 'unknown version' }), $release)
    }
}

function Add-DwgClientNextSteps($States, [string]$Exe) {
    $stale = @($States | Where-Object { $_.has_entry -and $_.points_to_current -eq $false -and (Test-DwgServerExeCommand $_.command) })
    if ($stale.Count) {
        $detail = "{0} still start an older dwg-mcp server; point them at {1}" -f (($stale | ForEach-Object { $_.id }) -join ', '), $Exe
        if (@($stale | Where-Object { $_.id -ne 'claude-desktop' }).Count) { $detail += ' (or run install.ps1 -Client <name>)' }
        if (@($stale | Where-Object { $_.id -eq 'claude-desktop' }).Count) { $detail += '; for Claude Desktop install the dwg-mcp .mcpb from the release again' }
        Add-BwNextStep 'REPOINT_CLIENT' ($detail + '.')
    }
    if (-not @($States | Where-Object { $_.has_entry -and $_.points_to_current }).Count) {
        Add-BwNextStep 'CONFIGURE_CLIENT' "Add an MCP server named dwg-mcp with command $Exe to your MCP client, or run install.ps1 -Client <name>."
    }
}

# Installed apps entries that the Windows Setup (.exe) registered for this folder.
# Matched by folder, so an entry of another profile or product is never touched.
function Get-WindowsSetupEntries([string]$SetupDir) {
    $want = [IO.Path]::GetFullPath($SetupDir).TrimEnd('\')
    foreach ($key in @(Get-ChildItem -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall' -ErrorAction SilentlyContinue)) {
        $location = [string]$key.GetValue('InstallLocation')
        if ($location -and $location.TrimEnd('\') -eq $want) { $key.PSPath }
    }
}

# A machine installed with the Windows Setup (.exe) keeps its uninstaller under
# setup\. When this script updates dwg-mcp, the removal scripts there and the
# version that Installed apps shows move to this release as well.
function Update-WindowsSetup {
    $setupDir = Join-Path $env:LOCALAPPDATA 'Bimwright\dwg-mcp\setup'
    $entries = @(Get-WindowsSetupEntries $setupDir)
    if (-not $entries.Count -or -not (Test-Path -LiteralPath $setupDir -PathType Container)) { return }
    try {
        foreach ($name in 'install.ps1', 'install-contract.ps1', 'plugin-payload.ps1', 'setup-validation.ps1', 'uninstall-all.ps1') {
            Copy-Item -LiteralPath (Join-Path $PSScriptRoot $name) -Destination (Join-Path $setupDir $name) -Force
        }
        foreach ($entry in $entries) { Set-ItemProperty -LiteralPath $entry -Name 'DisplayVersion' -Value $setupVersion.TrimStart('v') }
    } catch {
        Write-Warning ("Installed apps still shows the previous dwg-mcp version: {0}" -f $_.Exception.Message)
    }
}

# --- main ------------------------------------------------------------------

$Years = @(Resolve-YearsArgument $Years)
$Client = @(Resolve-ClientArgument $Client)
if (-not $Uninstall -and $Client -contains 'claude-desktop') {
    throw (New-BwInstallError 'invalid_arguments' 'CLIENT_USE_MCPB' 'Claude Desktop is configured with the dwg-mcp .mcpb extension from the GitHub release, not by install.ps1. Remove claude-desktop from -Client.')
}

if ($Inspect) {
    $packed = @(Get-PackageYears)
    $managed = @(Get-ManagedYears)
    $detectedYears = @(Get-InstalledAutoCadYears)
    # Without a package (repo build) other years stay as they are: nothing is
    # refreshed or dropped (IC-INS-04).
    $selected = @(if ($Years.Count) { $Years } else { $detectedYears })
    $refresh = @(); $drop = @(); $notPacked = @(); $keep = @()
    if ($bundleSourceDir) {
        $plan = Get-DwgYearPlan $Years $packed $detectedYears $managed
        $selected = $plan.Selected; $refresh = $plan.Refresh; $drop = $plan.Drop; $notPacked = $plan.NotPacked; $keep = $plan.Keep
    }
    if ($notPacked.Count) { Add-BwWarning 'YEAR_NOT_IN_PACKAGE' ("This package does not ship AutoCAD {0}; an install with these -Years would stop with exit code 30." -f ($notPacked -join ', ')) }
    Set-DwgResultState $packed $selected $managed
    $legacy = Get-DwgLegacyRootState
    if ($legacy.status -eq 'pending' -and @(Get-ServerProcessPathsUnder $legacy.path).Count) {
        Add-BwWarning 'LEGACY_ROOT_IN_USE' ("A dwg-mcp server is running from {0}; an install would stop with exit code 11 until the MCP clients that use it are closed." -f $legacy.path)
        Add-BwNextStep 'RESTART_CLIENT' "Close the MCP clients that run dwg-mcp from $($legacy.path), then run the installer again."
    }
    Add-DwgPluginResults $selected $refresh $drop $managed $packed $keep
    $exe = Join-Path $ServerInstallRoot 'dwg-mcp.exe'
    $states = @(Get-DwgClientStates $exe)
    Set-BwResultField 'server' ([ordered]@{ path = $exe
        action = $(if (-not $serverSourceDir) { 'skipped' } elseif (Test-Path -LiteralPath $exe) { 'updated' } else { 'installed' })
        smoke_test = 'not_run'; running = (Test-BwExecutableRunning $exe); old_copies = @(Get-DwgOldServerCopies $ServerInstallRoot $states) })
    foreach ($state in $states) { Add-BwResultItem 'clients' $state }
    Add-DwgClientNextSteps $states $exe
    if (($selected.Count + $refresh.Count) -eq 0) { Add-BwWarning 'NO_COMPATIBLE_HOST' 'No AutoCAD year this package ships is installed; an install would stop with exit code 30.' }
    Complete-BwInstall 'ok' $ResultPath
    return
}

# Years the caller named; only these change (IC-YRS-02).
$requestedYears = @(if ($Years.Count) { $Years } elseif ($Version) { [int]$Version })
if (-not $Years -or $Years.Count -eq 0) {
    if ($Version) {
        $Years = @([int]$Version)
    } elseif ($Uninstall) {
        # Removal must not depend on AutoCAD still being installed.
        $Years = 2022..2027
    } elseif ($hasSetupLayout) {
        # Setup ZIP: install every packed year that has an AutoCAD present.
        $packed = @(Get-PackageYears)
        $installed = @(Get-InstalledAutoCadYears)
        $Years = @($packed | Where-Object { $installed -contains $_ })
        if ($Years.Count -eq 0) {
            Write-Warning "No packed AutoCAD year is installed on this machine (packed: $($packed -join ', '); detected: $(if ($installed.Count) { $installed -join ', ' } else { 'none' }))."
        } else {
            Write-Host ("Detected AutoCAD years to install: {0}" -f ($Years -join ', '))
        }
    } else {
        $Years = @(Get-InstalledAutoCadYears)
        if ($Years.Count -eq 0) {
            throw (New-BwInstallError 'no_compatible_host' 'NO_COMPATIBLE_HOST' 'No installed AutoCAD 2022-2027 found (no acad.exe). Use -Years to force an explicit list. Nothing was changed.')
        }
        Write-Host ("Detected AutoCAD years: {0}" -f ($Years -join ', '))
    }
}

$installGuide = Get-InstallGuidePath $PSScriptRoot
# No -Client: no client config changes (BW-INSTALL-001). Install reports the
# detected clients and the server path; uninstall keeps the server, so their
# entries still work.
$clientRequested = @($Client | Where-Object { $_ -ne 'none' }).Count -gt 0
$script:managedBefore = @(Get-ManagedYears)
$script:serverExistedBefore = Test-ServerCopy $ServerInstallRoot
# -Uninstall -Years removes only those years while other years stay installed.
$uninstallYearsOnly = $Uninstall -and $PSBoundParameters.ContainsKey('Years') -and
    @($script:managedBefore | Where-Object { $Years -notcontains $_ }).Count -gt 0
if ($script:bwResult -and -not $Uninstall) { Set-DwgResultState @(Get-PackageYears) $Years $script:managedBefore }

$handled = @()
$skipped = @()
$previewed = @()
$removedDuplicates = @()
$verified = @()
$inUse = @()
$legacyServers = @()
$serverCommand = $null
$serverCheck = 'not run'
$configDefault = $null
$wiredClients = @()
# A caller-supplied -ServerInstallRoot's parent is not ours to prune or sweep.
$ownServerRoot = -not $PSBoundParameters.ContainsKey('ServerInstallRoot')
$Years = @($Years | Sort-Object -Unique)
$script:installChanges = New-Object System.Collections.Generic.List[object]
if ($Uninstall) { $script:installChanges = $null }
$script:installStage = $null
$script:legacyRootRelocated = $false
# Years already in the bundle but not selected: kept as they are when the caller
# named other years ($keepYears); otherwise replaced from the package
# ($refreshYears) or removed because the package lacks them ($dropYears).
$refreshYears = @()
$dropYears = @()
$keepYears = @()

try {
    # Validate every selected payload before replacing any installed file.
    if (-not $WhatIfPreference) { Assert-AutoCadClosed }
    if (-not $Uninstall) {
        Write-Host ("[scope] years={0}; clients={1}; server={2}; bundle={3}" -f ($Years -join ','), ($Client -join ','), $ServerInstallRoot, $bundleTargetRoot)
        Assert-InstallOwnership
        Assert-NamedClientsUsable $Client
        try {
            if ($SetupZip) { Assert-SetupArchive -ZipPath $SetupZip -ReleaseTag $ReleaseTag -Root $SourceDir }
            elseif ($hasSetupLayout) { Assert-SetupManifest -Root $SourceDir -Manifest $manifest }
        } catch { throw (New-BwInstallError 'package_invalid' 'PACKAGE_INVALID' $_.Exception.Message) }
        if ($bundleSourceDir) {
            $packedYears = @(Get-PackageYears)
            $plan = Get-DwgYearPlan $requestedYears $packedYears $Years $script:managedBefore
            $refreshYears = $plan.Refresh; $dropYears = $plan.Drop; $keepYears = $plan.Keep; $notPacked = $plan.NotPacked
            foreach ($year in $dropYears) {
                Write-Warning ("AutoCAD {0}: the installed bundle has a plug-in for it but this package does not; {1} its folder and manifest entry so no plug-in from another release remains." -f $year, $(if ($WhatIfPreference) { 'would remove' } else { 'removing' }))
            }
            if ($notPacked.Count) {
                throw (New-BwInstallError 'no_compatible_host' 'YEAR_NOT_IN_PACKAGE' ("This package does not ship AutoCAD {0} (packed: {1}). Nothing was changed." -f ($notPacked -join ', '), $(if ($packedYears.Count) { $packedYears -join ', ' } else { 'none' })))
            }
            if ((@($Years) + $refreshYears).Count -eq 0) {
                throw (New-BwInstallError 'no_compatible_host' 'NO_COMPATIBLE_HOST' ("No AutoCAD year to install: packed {0}; detected {1}. Nothing was changed." -f $(if ($packedYears.Count) { $packedYears -join ', ' } else { 'none' }), $(if (@(Get-InstalledAutoCadYears).Count) { @(Get-InstalledAutoCadYears) -join ', ' } else { 'none' })))
            }
            Assert-BundlePackage -BundleDir $bundleSourceDir -InstallYears (@($Years) + $refreshYears)
        } else {
            $repoRoot = Split-Path -Parent $PSScriptRoot
            foreach ($year in $Years) { $null = Assert-RepoPayload -RepoRoot $repoRoot -Year $year -Configuration $Config }
        }
        if ($serverSourceDir -and -not (Find-ServerSourceExe $serverSourceDir)) { throw (New-BwInstallError 'package_invalid' 'PACKAGE_INVALID' 'Setup server executable is missing.') }
    }
    # A machine-wide bundle with the same ProductCode would shadow or be
    # shadowed by the per-user one, and a per-user installer cannot remove it.
    $machineDupes = @(Find-MachineWideDuplicates)
    if ($machineDupes.Count) {
        $message = "A machine-wide dwg-mcp bundle exists at $($machineDupes -join ', ') (same ProductCode). Remove it with administrator rights"
        if ($Uninstall) { Write-Warning "$message; it was left in place." }
        else { throw (New-BwInstallError 'blocked' 'MACHINE_WIDE_COPY' "$message, then run the installer again. Nothing was changed.") }
    }
    if (-not $Uninstall) {
        if (-not $WhatIfPreference) {
            $script:installStage = [IO.Path]::GetFullPath((Join-Path ([IO.Path]::GetTempPath()) ('dwgmcp-install-' + [guid]::NewGuid().ToString('N'))))
            New-Item -ItemType Directory -Path $script:installStage | Out-Null
            $stageContents = Join-Path $script:installStage 'Contents'
            New-Item -ItemType Directory -Path $stageContents -Force | Out-Null
            foreach ($year in (@($Years) + $refreshYears)) {
                if ($bundleSourceDir) {
                    # Copy into the staged Contents\ root: copying a directory
                    # onto an existing directory would nest it (2024\2024).
                    Copy-Item -LiteralPath (Join-Path $bundleSourceDir "Contents\$year") -Destination $stageContents -Recurse -Force
                } else {
                    $stageYear = Join-Path $script:installStage "Contents\$year"
                    New-Item -ItemType Directory -Path $stageYear -Force | Out-Null
                    $binDir = Assert-RepoPayload -RepoRoot (Split-Path -Parent $PSScriptRoot) -Year $year -Configuration $Config
                    # Ship every file except the AutoCAD interop DLLs the host
                    # already provides.
                    Get-ChildItem -LiteralPath $binDir -File | Where-Object {
                        $_.Name -notmatch '^(accoremgd|acdbmgd|acmgd)\.dll$'
                    } | Copy-Item -Destination $stageYear -Force
                    if (Test-Path -LiteralPath (Join-Path $binDir 'Fonts')) {
                        Copy-Item -LiteralPath (Join-Path $binDir 'Fonts') -Destination (Join-Path $stageYear 'Fonts') -Recurse -Force
                    }
                }
            }
            if ($serverSourceDir) {
                Copy-Item -LiteralPath $serverSourceDir -Destination (Join-Path $script:installStage 'server') -Recurse
                $serverSourceDir = Join-Path $script:installStage 'server'
                # Receipt: the next install reads the installed version from it.
                if ($manifest) { Copy-Item -LiteralPath (Join-Path $SourceDir 'manifest.json') -Destination (Join-Path $serverSourceDir 'manifest.json') }
            }
            # A browser-downloaded ZIP extracted by Explorer marks every file as
            # coming from the Internet; Copy-Item/Move-Item keep that mark, and .NET
            # Framework hosts refuse to load a marked plug-in (0x80131515).
            Get-ChildItem -LiteralPath $script:installStage -Recurse -File | Unblock-File
            # Recheck after staging; a user may have launched AutoCAD meanwhile.
            Assert-AutoCadClosed
        }
        # Relocate the pre-rename %LOCALAPPDATA%\Bimwright\Dwg\ tree before the
        # first write under the new product root (server deploy, config seeding).
        Move-LegacyProductRoot -LocalAppData $env:LOCALAPPDATA
        Assert-InstallOwnership
    }

    $duplicates = @(Get-DuplicateBundleItems -KeepBundle $bundleTargetRoot)
    if ($uninstallYearsOnly) {
        $keepYears = @($script:managedBefore | Where-Object { $Years -notcontains $_ })
        foreach ($year in @($script:managedBefore | Where-Object { $Years -contains $_ })) {
            $yearDir = Join-Path $bundleTargetRoot "Contents\$year"
            if ($PSCmdlet.ShouldProcess($yearDir, 'Remove dwg-mcp plug-in for one AutoCAD year')) { Remove-UninstallPath $yearDir }
        }
        $bundleManifest = Join-Path $bundleTargetRoot 'PackageContents.xml'
        if ($PSCmdlet.ShouldProcess($bundleManifest, 'Rewrite PackageContents.xml for the remaining years')) {
            $rewritten = $bundleManifest + '.tmp-' + [guid]::NewGuid().ToString('N')
            Save-BundleManifest -OutPath $rewritten -CoverYears $keepYears -TemplatePath $bundleManifest
            Move-Item -LiteralPath $rewritten -Destination $bundleManifest -Force
        }
        Write-Host ("[bundle] {0}removed AutoCAD {1}; kept {2}" -f $(if ($WhatIfPreference) { 'preview ' } else { '' }), (@($script:managedBefore | Where-Object { $Years -contains $_ }) -join ', '), ($keepYears -join ', '))
        $handled += 'bundle-years'
    } elseif ($Uninstall) {
        $targets = @($bundleTargetRoot) + $duplicates | Where-Object { Test-Path -LiteralPath $_ }
        foreach ($item in $targets) {
            if ($PSCmdlet.ShouldProcess($item, 'Remove dwg-mcp plugin bundle')) { Remove-UninstallPath $item }
        }
        foreach ($item in $duplicates) { $removedDuplicates += (Split-Path -Leaf $item) }
        if ($targets.Count) {
            if ($WhatIfPreference) {
                Write-Host ("[bundle] preview uninstall from {0}" -f (Split-Path -Parent $bundleTargetRoot))
                $previewed += 'bundle'
            } else {
                Write-Host ("[bundle] uninstalled from {0}" -f (Split-Path -Parent $bundleTargetRoot))
                $handled += 'bundle'
            }
        } else {
            Write-Host ("[bundle] nothing to remove at {0}" -f $bundleTargetRoot)
            $skipped += 'bundle'
        }
    } else {
        foreach ($item in $duplicates) {
            if ($PSCmdlet.ShouldProcess($item, 'Remove duplicate dwg-mcp bundle (same ProductCode)')) { Move-ToRollback $item }
            $removedDuplicates += (Split-Path -Leaf $item)
        }

        if ($PSCmdlet.ShouldProcess($bundleTargetRoot, 'Install plugin bundle with rollback')) {
            foreach ($year in (@($Years) + $refreshYears)) {
                Set-InstallPath -Source (Join-Path $script:installStage "Contents\$year") -Destination (Join-Path $bundleTargetRoot "Contents\$year")
            }
            foreach ($year in $dropYears) {
                $dropDir = Join-Path $bundleTargetRoot "Contents\$year"
                if (Test-Path -LiteralPath $dropDir) { Move-ToRollback $dropDir }
            }
            # Regenerate PackageContents.xml. A package install covers the years it
            # installed from the package and the kept ones; a repo build keeps every
            # other year dir already present (union of already-present and new).
            $coverYears = @($Years) + $refreshYears + $keepYears
            $existingManifest = if ($keepYears.Count) { Join-Path $bundleTargetRoot 'PackageContents.xml' } else { $null }
            if (-not $bundleSourceDir) {
                foreach ($dir in @(Get-ChildItem -LiteralPath (Join-Path $bundleTargetRoot 'Contents') -Directory -ErrorAction SilentlyContinue)) {
                    if ($dir.Name -match '^\d{4}$' -and $coverYears -notcontains [int]$dir.Name) { $coverYears += [int]$dir.Name }
                }
                $existingManifest = Join-Path $bundleTargetRoot 'PackageContents.xml'
            }
            $template = if ($bundleSourceDir) { Join-Path $bundleSourceDir 'PackageContents.xml' } else { Join-Path $PSScriptRoot 'PackageContents.xml' }
            $manifestDir = Join-Path $script:installStage 'manifest-out'
            New-Item -ItemType Directory -Path $manifestDir -Force | Out-Null
            Save-BundleManifest -OutPath (Join-Path $manifestDir 'PackageContents.xml') -CoverYears $coverYears -TemplatePath $template -ExistingPath $existingManifest -KeepYears $keepYears
            Set-InstallPath -Source (Join-Path $manifestDir 'PackageContents.xml') -Destination (Join-Path $bundleTargetRoot 'PackageContents.xml')
        }

        $verb = if ($WhatIfPreference) { 'preview ' } else { '' }
        foreach ($year in $refreshYears) { Write-Host ("[bundle] {0}replace AutoCAD {1} (already in the bundle, not selected) with this package's plug-in" -f $verb, $year) }
        foreach ($year in $dropYears) { Write-Host ("[bundle] {0}remove AutoCAD {1} (not in this package)" -f $verb, $year) }
        if ($WhatIfPreference) {
            Write-Host ("[bundle] preview install -> {0} (years: {1})" -f $bundleTargetRoot, ($Years -join ', '))
            $previewed += 'bundle'
        } else {
            Write-Host ("[bundle] installed -> {0} (years: {1})" -f $bundleTargetRoot, ($Years -join ', '))
            $handled += 'bundle'
        }

        # A server moved over from the legacy root counts as an update.
        if ($script:legacyRootRelocated) { $script:serverExistedBefore = Test-ServerCopy $ServerInstallRoot }
        $serverCommand = Install-DwgMcpServer -ServerDir $serverSourceDir -InstallRoot $ServerInstallRoot
        if ($serverCommand -and -not $WhatIfPreference) {
            if ($manifest) { Assert-InstalledPayload -Prefix 'server/' -Destination $ServerInstallRoot }
            Test-ServerExecutable -Path $serverCommand
            $serverCheck = 'OK'
        } elseif ($serverCommand) {
            $serverCheck = 'skipped (WhatIf)'
        }
        $configDefault = Set-DefaultToolsetsConfig -ConfigPath (Join-Path $env:LOCALAPPDATA 'Bimwright\dwg-mcp\dwgmcp.config.json')
        if (@($Client | Where-Object { $_ -ne 'none' }).Count) {
            if ($serverCommand) {
                $wiredClients = @(Invoke-McpClientWiring -Clients $Client -Exe $serverCommand -Mode Add)
            } elseif ($clientRequested) {
                $wiredClients = @('-Client requested but this package has no server to point at')
            }
        } else {
            $detected = @(Get-McpClientSpecs | Where-Object { Test-McpClientDetected $_ } | ForEach-Object { $_.Name })
            if ($detected.Count) {
                $wiredClients = @("detected: $($detected -join ', ') - not changed; configure with -Client <names> or -Client all")
            }
        }
        # After client wiring: a client just repointed no longer holds an old copy.
        if ($serverCommand -and $ownServerRoot) {
            if ($PruneOldServers) {
                Remove-StaleServerVersions -InstallRoot $ServerInstallRoot
            } else {
                $legacyServers = @(Get-OtherServerVersions -InstallRoot $ServerInstallRoot)
            }
        }
        if (-not $WhatIfPreference) {
            $verifyYears = @($Years)
            if ($bundleSourceDir) {
                # Verify every year left in the bundle, read back from disk.
                $expectedYears = @(@($Years) + $refreshYears + $keepYears | Sort-Object -Unique)
                $verifyYears = @(Get-BundleYears $bundleTargetRoot)
                if (($verifyYears -join ',') -ne ($expectedYears -join ',')) {
                    throw ("Add-in verification failed: bundle carries AutoCAD {0}; expected only {1}." -f ($verifyYears -join ', '), ($expectedYears -join ', '))
                }
                # A kept year is not from this package, so it is not compared with it.
                $verifyYears = @($verifyYears | Where-Object { $keepYears -notcontains $_ })
            }
            Assert-InstalledPlugin -InstallYears $verifyYears -BundleDir $bundleTargetRoot
            $verified += ($verifyYears | ForEach-Object { "Acad$_" })
            Complete-LegacyMigration
        }
    }
    if ($Uninstall -and @($Client | Where-Object { $_ -ne 'none' }).Count) {
        $wiredClients = @(Invoke-McpClientWiring -Clients $Client -Mode Remove)
    }
} catch {
    $installFailure = $_
    try { Undo-InstallChanges }
    catch {
        # Keep the cause next to the rollback failure in errors[].
        $cause = $installFailure.Exception
        Add-BwResultItem 'errors' ([ordered]@{ code = $(if ($cause.Data -and $cause.Data['BwCode']) { [string]$cause.Data['BwCode'] } else { 'INSTALL_FAILED' }); message = $cause.Message })
        $_.Exception.Data['BwOutcome'] = 'failed_needs_repair'
        $_.Exception.Data['BwCode'] = 'ROLLBACK_INCOMPLETE'
        throw
    }
    if (-not $Uninstall -and (Get-BwErrorOutcome $installFailure.Exception) -eq 'error') {
        $installFailure.Exception.Data['BwOutcome'] = 'failed_rolled_back'
        $installFailure.Exception.Data['BwCode'] = 'INSTALL_FAILED'
    }
    throw $installFailure
} finally {
    if ($script:installStage) {
        try { Remove-InstallPath $script:installStage } catch { Write-Warning "Staging cleanup failed: $_" }
    }
}
# Keep backups until every bundle and server change has succeeded.
foreach ($change in $script:installChanges) {
    if (-not $change.Backup -or -not (Test-Path -LiteralPath $change.Backup)) { continue }
    if (Test-ServerCopy $change.Backup) {
        if (-not (Remove-ServerCopy $change.Backup)) { $inUse += $change.Backup }
    } else {
        try { Remove-InstallPath $change.Backup } catch { Write-Warning "Backup retained at $($change.Backup): $_" }
    }
}
# Previous runs may have left copies that a client was still running.
if (-not $Uninstall -and -not $WhatIfPreference -and $serverCommand -and $ownServerRoot) {
    foreach ($dir in Get-LeftoverServerCopies (Split-Path -Parent ([IO.Path]::GetFullPath($ServerInstallRoot)))) {
        if ($inUse -contains $dir.FullName) { continue }
        if (-not (Remove-ServerCopy $dir.FullName)) { $inUse += $dir.FullName }
    }
}
$script:installChanges = $null
if (-not $Uninstall -and -not $WhatIfPreference -and $ownServerRoot) { Update-WindowsSetup }

Write-Host ""
Write-Host "=== install.ps1 summary ==="
Write-Host ("Mode    : {0}" -f $(if ($Uninstall) { 'Uninstall' } else { 'Install' }))
if (-not $Uninstall) { Write-Host ("Version : {0}" -f $setupVersion) }
Write-Host ("Source  : {0}" -f $(if ($SourceDir) { $SourceDir } else { 'repo bin\' + $Config }))
Write-Host ("Years   : {0}" -f ($Years -join ', '))
Write-Host ("Handled : {0}" -f $(if ($handled.Count) { $handled -join ', ' } else { 'none' }))
if ($previewed.Count) { Write-Host ("Previewed: {0}" -f ($previewed -join ', ')) }
if ($skipped.Count) { Write-Host ("Skipped : {0}" -f ($skipped -join ', ')) }
if ($removedDuplicates.Count) { Write-Host ("Removed : {0}{1}" -f ($removedDuplicates -join ', '), $(if ($WhatIfPreference) { ' (preview)' } else { '' })) }
if ($refreshYears.Count) { Write-Host ("Replaced: {0} - already in the bundle, now from this package{1}" -f ($refreshYears -join ', '), $(if ($WhatIfPreference) { ' (preview)' } else { '' })) }
if ($dropYears.Count) { Write-Host ("Dropped : {0} - not in this package, removed from the bundle{1}" -f ($dropYears -join ', '), $(if ($WhatIfPreference) { ' (preview)' } else { '' })) }
if (-not $Uninstall -and $keepYears.Count) { Write-Host ("Kept    : {0} - not selected, plug-in unchanged" -f ($keepYears -join ', ')) }
if ($verified.Count) { Write-Host ("Verified: {0} match the package" -f ($verified -join ', ')) }
if (-not $Uninstall) {
    if ($serverCommand) { Write-Host ("Server  : {0} (check: {1})" -f $serverCommand, $serverCheck) }
    else { Write-Host 'Server  : not in this package' }
    switch ($configDefault) {
        'seeded'    { Write-Host ("Config  : seeded toolsets=all -> {0}\Bimwright\dwg-mcp\dwgmcp.config.json" -f $env:LOCALAPPDATA) }
        'merged'    { Write-Host ("Config  : added toolsets=all to {0}\Bimwright\dwg-mcp\dwgmcp.config.json" -f $env:LOCALAPPDATA) }
        'kept'      { Write-Host 'Config  : kept existing toolsets setting' }
        'skipped'   { Write-Host 'Config  : unreadable config - unchanged' }
        'previewed' { Write-Host ("Config  : preview seed toolsets=all -> {0}\Bimwright\dwg-mcp\dwgmcp.config.json" -f $env:LOCALAPPDATA) }
    }
}
foreach ($w in $wiredClients) { Write-Host ("Client  : {0}" -f $w) }
if ($Uninstall -and -not @($Client | Where-Object { $_ -ne 'none' }).Count) {
    Write-Host 'Client  : entries left in place - re-run with -Client <names> to unwire'
}
if ($inUse.Count) { Write-Host ("In use  : {0} - restart MCP clients; removed at next install" -f ($inUse -join ', ')) }
if ($legacyServers.Count) { Write-Host ("Legacy  : {0} - repoint clients to the Server path, then run install.ps1 -PruneOldServers" -f (($legacyServers | ForEach-Object { $_.Name }) -join ', ')) }
if (-not $Uninstall) { Write-Host ("Next    : restart wired MCP clients to load dwg-mcp; manual wiring: {0}" -f $installGuide) }

$outcome = 'ok'
if ($script:bwResult) {
    $exe = Join-Path $ServerInstallRoot 'dwg-mcp.exe'
    $states = @(Get-DwgClientStates $exe)
    if ($Uninstall) {
        foreach ($year in $script:managedBefore) {
            $removed = -not $uninstallYearsOnly -or $Years -contains $year
            # A year folder still there after the removal is partly removed (IC-UNI-03).
            $left = $removed -and -not $WhatIfPreference -and (Test-Path -LiteralPath (Join-Path $bundleTargetRoot "Contents\$year"))
            Add-BwResultItem 'plugins' ([ordered]@{ year = $year; path = (Join-Path $bundleTargetRoot "Contents\$year")
                action = $(if ($left) { 'failed' } elseif ($removed) { 'removed' } else { 'unchanged' })
                reason = $(if ($left) { 'some files could not be removed; close the programs using them and run again' } else { $null }) })
        }
        Set-BwResultField 'server' ([ordered]@{ path = $exe; action = 'unchanged'; smoke_test = 'not_run'; running = (Test-BwExecutableRunning $exe); old_copies = @() })
        Set-BwResultField 'data' ([ordered]@{ root = (Join-Path $env:LOCALAPPDATA 'Bimwright\dwg-mcp'); action = 'kept'; remaining = @() })
        Set-BwResultField 'mcp_entry' ([ordered]@{ command = $exe; args = @() })
        if (-not $WhatIfPreference -and $script:managedBefore.Count) { Add-BwNextStep 'RESTART_HOST' 'Restart AutoCAD so it stops loading dwg-mcp.' }
    } else {
        Add-DwgPluginResults $Years $refreshYears $dropYears $script:managedBefore @() $keepYears
        Set-BwResultField 'server' ([ordered]@{ path = $exe
            action = $(if (-not $serverCommand) { 'skipped' } elseif ($script:serverExistedBefore) { 'updated' } else { 'installed' })
            smoke_test = $(if ($serverCheck -eq 'OK') { 'pass' } else { 'not_run' }); running = (Test-BwExecutableRunning $exe)
            old_copies = @(Get-DwgOldServerCopies $ServerInstallRoot $states) })
        if (-not $WhatIfPreference) { Add-BwNextStep 'RESTART_HOST' 'Restart AutoCAD to load the new dwg-mcp plug-in.' }
        if ($inUse.Count) { Add-BwNextStep 'RESTART_CLIENT' ("Restart the MCP clients that still run an older dwg-mcp server: {0}" -f ($inUse -join ', ')) }
        elseif (@($states | Where-Object { $_.points_to_current }).Count) { Add-BwNextStep 'RESTART_CLIENT' 'Restart the MCP clients that use dwg-mcp to load the new server.' }
        Add-DwgClientNextSteps $states $exe
        Add-BwNextStep 'RUN_HEALTH_CHECK' 'After AutoCAD and the MCP client restart, call dwg_health.'
    }
    if (-not $clientRequested) { foreach ($state in $states) { Add-BwResultItem 'clients' $state } }
    elseif ($Uninstall) {
        # IC-CLI-07: a failed client (for example one whose config could not be read) may still have its entry.
        $left = @(@($states | Where-Object { $_.has_entry } | ForEach-Object { $_.id }) +
            @($script:bwResult.clients | Where-Object { $_.action -eq 'failed' } | ForEach-Object { $_.id }) | Select-Object -Unique)
        if ($left.Count) { Add-BwNextStep 'UNCONFIGURE_CLIENT' ("These clients still have a dwg-mcp entry, or their config could not be read: {0}" -f ($left -join ', ')) }
    }
    # IC-OUT-04: -WhatIf changes nothing, so clients it predicts to fail do not make it partial.
    if ((-not $WhatIfPreference -and @($script:bwResult.clients | Where-Object { $_.action -eq 'failed' }).Count) -or
        @($script:bwResult.plugins | Where-Object { $_.action -eq 'failed' }).Count -or
        @($script:bwResult.errors | Where-Object { $_.code -eq 'REMOVE_FAILED' }).Count) { $outcome = 'partial' }
}
Complete-BwInstall $outcome $ResultPath
