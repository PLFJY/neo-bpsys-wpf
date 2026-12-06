#Requires -Version 5.1
param(
    [Parameter()] [string] $RepositoryRoot = (Split-Path -Parent $PSScriptRoot),
    [Parameter()] [string] $Commit = 'HEAD'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$RepositoryRoot = [System.IO.Path]::GetFullPath($RepositoryRoot)
$prefixes = @(
    'neo-bpsys-wpf.SmartBp.Module/',
    'neo-bpsys-wpf.ProductTour/',
    'neo-bpsys-wpf.Core/Abstractions/',
    'neo-bpsys-wpf.Core/Models/',
    'neo-bpsys-wpf.Core/Enums/',
    'neo-bpsys-wpf.Core/Helpers/'
)
$exactPaths = @(
    'neo-bpsys-wpf.Core/neo-bpsys-wpf.Core.csproj',
    'Directory.Build.props',
    'Directory.Build.targets',
    'Directory.Packages.props',
    'SmartBpModuleAssemblyOwnership.json',
    'neo-bpsys-wpf/Resources/SmartBpManagedAssets.json',
    'build.ps1'
)

function Get-Sha256Hex([byte[]] $Bytes) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { return ([System.BitConverter]::ToString($sha.ComputeHash($Bytes))).Replace('-', '').ToLowerInvariant() }
    finally { $sha.Dispose() }
}

function Get-GitText([string] $Path) {
    $lines = & git -C $RepositoryRoot show "${Commit}:$Path"
    if ($LASTEXITCODE -ne 0) { throw "Unable to read SmartBP input '$Path' at '$Commit'." }
    return ($lines -join "`n")
}

function Get-Section([string] $Source, [string] $Start, [string] $End) {
    $startIndex = $Source.IndexOf($Start, [StringComparison]::Ordinal)
    if ($startIndex -lt 0) { throw "Could not locate SmartBP release input section '$Start'." }
    $endIndex = $Source.IndexOf($End, $startIndex + $Start.Length, [StringComparison]::Ordinal)
    if ($endIndex -lt 0) { throw "Could not locate the end of SmartBP release input section '$Start'." }
    return $Source.Substring($startIndex, $endIndex - $startIndex)
}

function Get-SelectedPackageVersions {
    $projectPaths = @(
        'neo-bpsys-wpf.SmartBp.Module/neo-bpsys-wpf.SmartBp.Module.csproj',
        'neo-bpsys-wpf.Core/neo-bpsys-wpf.Core.csproj',
        'neo-bpsys-wpf.ProductTour/neo-bpsys-wpf.ProductTour.csproj'
    )
    $packageNames = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($projectPath in $projectPaths) {
        [xml]$project = Get-GitText $projectPath
        foreach ($reference in $project.SelectNodes("//*[local-name()='PackageReference']")) {
            $name = if ($reference.Include) { [string]$reference.Include } else { [string]$reference.Update }
            if (-not [string]::IsNullOrWhiteSpace($name)) { $null = $packageNames.Add($name) }
        }
    }

    [xml]$packages = Get-GitText 'Directory.Packages.props'
    $versions = [System.Collections.Generic.List[string]]::new()
    foreach ($entry in $packages.SelectNodes("//*[local-name()='PackageVersion']")) {
        $name = if ($entry.Include) { [string]$entry.Include } else { [string]$entry.Update }
        if (-not $packageNames.Contains($name)) { continue }
        $version = if ($entry.Version) { [string]$entry.Version } else {
            $versionNode = $entry.SelectSingleNode("./*[local-name()='Version']")
            if ($null -eq $versionNode) { '' } else { [string]$versionNode.InnerText }
        }
        if ([string]::IsNullOrWhiteSpace($version)) { throw "Missing central package version for '$name' at '$Commit'." }
        $versions.Add("$($name.ToLowerInvariant())=$($version.Trim())")
    }
    if ($versions.Count -eq 0) { throw "Could not resolve central package versions for SmartBP projects at '$Commit'." }
    return @($versions | Sort-Object -CaseSensitive) -join "`n"
}

function Get-SmartBpBuildInputText {
    $buildScript = Get-GitText 'build.ps1'
    $selectedSections = [System.Collections.Generic.List[string]]::new()
    $selectedSections.Add((Get-Section $buildScript 'function Get-Sha256Hash {' 'function Write-SmartBpReleaseSignature {'))
    $selectedSections.Add((Get-Section $buildScript 'function Write-SmartBpModuleIntegrity {' 'function Get-ManagedAssemblyIdentity {'))
    $selectedSections.Add((Get-Section $buildScript 'function Sync-SmartBpManagedAssetCatalog {' '# Switch to the script''s directory'))
    foreach ($assignment in @(
        '$ModuleBuildPath = Join-Path $RepoRoot "build\SmartBpModule"',
        '$ModuleProjPath = Join-Path $RepoRoot "neo-bpsys-wpf.SmartBp.Module\neo-bpsys-wpf.SmartBp.Module.csproj"',
        '$RuntimeIdentifier = "win-x64"',
        '$SelfContained = "false"',
        'Sync-SmartBpManagedAssetCatalog -RepositoryRoot $RepoRoot'
    )) {
        if (-not $buildScript.Contains($assignment)) { throw "Missing SmartBP release build input '$assignment'." }
        $selectedSections.Add($assignment)
    }
    $selectedSections.Add((Get-Section $buildScript '"restore", $ModuleProjPath,' '$FullInstallerIss = Join-Path $RepoRoot "Installer\build_Installer_full.iss"'))
    return $selectedSections -join "`n"
}

$treeEntries = & git -C $RepositoryRoot ls-tree -r --full-tree $Commit
if ($LASTEXITCODE -ne 0) { throw "Unable to read SmartBP input tree for commit '$Commit'." }
$selected = @($treeEntries | ForEach-Object {
    $line = [string]$_
    $separator = $line.IndexOf("`t")
    if ($separator -lt 0) { return }
    $metadata = $line.Substring(0, $separator).Split(' ', [StringSplitOptions]::RemoveEmptyEntries)
    if ($metadata.Length -ne 3 -or $metadata[1] -ne 'blob') { return }
    $path = $line.Substring($separator + 1)
    $included = (
    @($prefixes | Where-Object { $path.StartsWith($_, [StringComparison]::OrdinalIgnoreCase) }).Count -gt 0 -or
    $exactPaths -contains $path -or
    $path -eq 'neo-bpsys-wpf.SmartBp.Module/component.json.template'
    )
    if ($included) { [PSCustomObject]@{ Path = $path; Blob = $metadata[2] } }
}) | Sort-Object Path -CaseSensitive

# Pre-template releases use a conservative, versioned historical fingerprint.
# Never apply this compatibility policy to a malformed modern template release.
$legacyComponent = @($selected | Where-Object { $_.Path -eq 'neo-bpsys-wpf.SmartBp.Module/component.json' }).Count -eq 1 -and
    @($selected | Where-Object { $_.Path -eq 'neo-bpsys-wpf.SmartBp.Module/component.json.template' }).Count -eq 0
$fingerprintLines = [System.Collections.Generic.List[string]]::new()
foreach ($item in $selected) {
    $path = $item.Path
    if ($path -in @('neo-bpsys-wpf.SmartBp.Module/component.json.template', 'neo-bpsys-wpf.SmartBp.Module/component.json')) {
        $content = Get-GitText $path
        $moduleVersion = & python (Join-Path $RepositoryRoot 'tools/read_smartbp_module_version.py') $Commit
        if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace(($moduleVersion | Out-String))) {
            throw "The SmartBP component template has an invalid ModuleVersion at '$Commit'."
        }
        $versionPattern = '("ModuleVersion"\s*:\s*")[^"\\]*(?:\\.[^"\\]*)*(")'
        $versionMatches = [System.Text.RegularExpressions.Regex]::Matches($content, $versionPattern)
        if ($versionMatches.Count -ne 1) { throw "Expected one ModuleVersion string in component template at '$Commit'." }
        $content = [System.Text.RegularExpressions.Regex]::Replace($content, $versionPattern, '$1__MODULE_VERSION__$2', 1)
        $bytes = [System.Text.Encoding]::UTF8.GetBytes($content)
        $contentHash = Get-Sha256Hex $bytes
    }
    elseif ($legacyComponent -and $path -in @('Directory.Build.props', 'build.ps1')) {
        $contentHash = 'legacy-v1:' + $item.Blob
    }
    elseif ($path -eq 'Directory.Build.props') {
        [xml]$props = Get-GitText $path
        $abiNodes = @($props.SelectNodes("//*[local-name()='SmartBpRuntimeAbiVersion']"))
        if ($abiNodes.Count -ne 1 -or [string]::IsNullOrWhiteSpace($abiNodes[0].InnerText)) {
            throw "Expected one SmartBpRuntimeAbiVersion property in Directory.Build.props at '$Commit'."
        }
        $bytes = [System.Text.Encoding]::UTF8.GetBytes("SmartBpRuntimeAbiVersion=$($abiNodes[0].InnerText.Trim())")
        $contentHash = Get-Sha256Hex $bytes
    }
    elseif ($path -eq 'Directory.Packages.props') {
        $bytes = [System.Text.Encoding]::UTF8.GetBytes((Get-SelectedPackageVersions))
        $contentHash = Get-Sha256Hex $bytes
    }
    elseif ($path -eq 'build.ps1') {
        $bytes = [System.Text.Encoding]::UTF8.GetBytes((Get-SmartBpBuildInputText))
        $contentHash = Get-Sha256Hex $bytes
    }
    else {
        $contentHash = $item.Blob
        if ($contentHash -notmatch '^[0-9a-fA-F]{40}$') { throw "Unable to resolve tracked SmartBP input '$path' at '$Commit'." }
    }
    $fingerprintLines.Add("$path`0$contentHash")
}

$fingerprintBytes = [System.Text.Encoding]::UTF8.GetBytes(($fingerprintLines -join "`n"))
Get-Sha256Hex $fingerprintBytes
