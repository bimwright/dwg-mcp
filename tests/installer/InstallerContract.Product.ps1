#Requires -Version 5.1
# dwg-mcp values and setup fixture for InstallerContract.Tests.ps1 (BW-INSTALL-001).
# Each gateway has its own copy of this file; the test file itself is shared.

$Product = @{
    Id               = 'dwg-mcp'
    HostProcess      = 'acad'
    ServerExe        = 'dwg-mcp.exe'
    PackedYears      = @(2024)
    NotPackedYear    = 2023
    ExtraManagedYear = 2026
    # Pre-rename data root under %LOCALAPPDATA%; $null when the product has none.
    LegacyRoot       = 'Bimwright\Dwg'
    # Server executable name of releases before the rename; old copies may still run it.
    LegacyServerExe  = 'Bimwright.Dwg.Server.exe'
}

$productRepo = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$productTokens = $null; $productErrors = $null
$productAst = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $productRepo 'scripts/install.ps1'), [ref]$productTokens, [ref]$productErrors)
$saveBundleManifest = $productAst.Find({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq 'Save-BundleManifest' }, $true)
. ([scriptblock]::Create($saveBundleManifest.Extent.Text))

function Get-ProductBundleRoot { Join-Path $env:APPDATA 'Autodesk\ApplicationPlugins\Bimwright.Dwg.bundle' }

# Where the plug-in for one host year lands.
function Get-ProductPluginPath([int]$Year) { Join-Path (Get-ProductBundleRoot) "Contents\$Year" }

# A complete synthetic setup root: scripts from this repo, a fake plug-in
# payload, the stub server and a manifest with every file's checksum.
function New-ProductSetup([string]$Root, [string]$ServerStub) {
    # Windows PowerShell finds LocalApplicationData under USERPROFILE. Without this folder it gets an empty path and
    # writes its module cache (Microsoft\Windows\PowerShell\) into the current folder, which is the repository.
    New-Item -ItemType Directory -Path "$env:USERPROFILE\AppData\Local" -Force | Out-Null
    foreach ($name in 'install.ps1', 'install-contract.ps1', 'plugin-payload.ps1', 'setup-validation.ps1', 'uninstall-all.ps1') {
        New-Item -ItemType Directory -Path $Root -Force | Out-Null
        Copy-Item -LiteralPath (Join-Path $productRepo "scripts/$name") -Destination (Join-Path $Root $name)
    }
    $bundle = Join-Path $Root 'bundle'
    New-Item -ItemType Directory -Path (Join-Path $bundle 'Contents/2024') -Force | Out-Null
    Save-BundleManifest -OutPath (Join-Path $bundle 'PackageContents.xml') -CoverYears @(2024) -TemplatePath (Join-Path $productRepo 'scripts/PackageContents.xml')
    foreach ($dll in 'Bimwright.Dwg.Plugin.Acad24.dll', 'Bimwright.Dwg.Scripting.dll', 'Microsoft.CodeAnalysis.dll', 'Microsoft.CodeAnalysis.CSharp.dll',
        'Microsoft.CodeAnalysis.Scripting.dll', 'Microsoft.CodeAnalysis.CSharp.Scripting.dll', 'Newtonsoft.Json.dll',
        'System.Buffers.dll', 'System.Collections.Immutable.dll', 'System.Memory.dll', 'System.Numerics.Vectors.dll',
        'System.Reflection.Metadata.dll', 'System.Runtime.CompilerServices.Unsafe.dll', 'System.Text.Encoding.CodePages.dll', 'System.Threading.Tasks.Extensions.dll') {
        [IO.File]::WriteAllText((Join-Path $bundle "Contents/2024/$dll"), "fixture $dll")
    }
    New-Item -ItemType Directory -Path (Join-Path $Root 'server') -Force | Out-Null
    Copy-Item -LiteralPath $ServerStub -Destination (Join-Path $Root 'server/dwg-mcp.exe')
    Write-ProductManifest $Root
}

function Write-ProductManifest([string]$Root) {
    $prefix = [IO.Path]::GetFullPath($Root).TrimEnd('\') + '\'
    $files = @(Get-ChildItem -LiteralPath $Root -Recurse -File | Where-Object { $_.Name -ne 'manifest.json' } | Sort-Object FullName | ForEach-Object {
        [ordered]@{ path = $_.FullName.Substring($prefix.Length).Replace('\', '/'); sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash; bytes = $_.Length }
    })
    $manifest = [ordered]@{ name = 'DwgMcp.Setup'; version = '99.0.0'; commit = 'fixture'; dirty = $false; platform = 'win-x64'
        packedYears = @(2024); supportedYears = @(2024); packedAutocadYears = @(2024); supportedAutocadYears = @(2024)
        server = [ordered]@{ command = 'server/dwg-mcp.exe'; selfContained = $true; requiresDotnet = $false }; files = $files }
    [IO.File]::WriteAllText((Join-Path $Root 'manifest.json'), ($manifest | ConvertTo-Json -Depth 10))
}

# A plug-in for another year that an older release installed.
function Add-ProductManagedYear([int]$Year) {
    $dir = Get-ProductPluginPath $Year
    New-Item -ItemType Directory -Path $dir -Force | Out-Null
    [IO.File]::WriteAllText((Join-Path $dir ('Bimwright.Dwg.Plugin.Acad{0}.dll' -f ($Year - 2000))), 'older release')
}

# A file inside the setup payload, to tamper with.
function Get-ProductPayloadFile([string]$Root) { Join-Path $Root 'bundle/Contents/2024/Bimwright.Dwg.Plugin.Acad24.dll' }
