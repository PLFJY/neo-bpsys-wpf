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
    'NuGet.config',
    'SmartBpModuleAssemblyOwnership.json',
    'neo-bpsys-wpf/Resources/SmartBpManagedAssets.json',
    'build.ps1'
)

function Get-Sha256Hex([byte[]] $Bytes) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { return ([System.BitConverter]::ToString($sha.ComputeHash($Bytes))).Replace('-', '').ToLowerInvariant() }
    finally { $sha.Dispose() }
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

$fingerprintLines = [System.Collections.Generic.List[string]]::new()
foreach ($item in $selected) {
    $path = $item.Path
    if ($path -eq 'neo-bpsys-wpf.SmartBp.Module/component.json.template') {
        $contentLines = & git -C $RepositoryRoot show "${Commit}:$path"
        if ($LASTEXITCODE -ne 0) { throw "Unable to read SmartBP component template at '$Commit'." }
        $content = ($contentLines -join "`n") -replace '("ModuleVersion"\s*:\s*")[^"]+(")', '$1__MODULE_VERSION__$2'
        $bytes = [System.Text.Encoding]::UTF8.GetBytes($content)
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
