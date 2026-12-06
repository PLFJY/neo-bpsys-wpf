#Requires -Version 7.0
param(
    [Parameter(Mandatory)] [string] $BuildRoot,
    [Parameter(Mandatory)] [ValidatePattern('^[0-9a-fA-F]{40}$')] [string] $ExpectedCommit,
    [Parameter()] [switch] $AllowLocalEndToEnd
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$RepositoryRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$BuildRoot = [System.IO.Path]::GetFullPath($BuildRoot)

function Get-Sha256([string] $Path) {
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Start-ProcessWithTimeout([string] $FilePath, [string] $Arguments, [int] $TimeoutSeconds, [hashtable] $Environment) {
    $process = Start-Process -FilePath $FilePath -ArgumentList $Arguments -PassThru -Environment $Environment
    if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
        try { $process.Kill($true) } catch { }
        try { $null = $process.WaitForExit(10000) } catch { }
        throw "Process '$FilePath' exceeded its $TimeoutSeconds second verification timeout (PID $($process.Id))."
    }
    $process.Refresh()
    return $process
}

function Assert-SignedBytes([byte[]] $Bytes, [string] $SignaturePath, [string] $Description) {
    $publicKeyPath = Join-Path $RepositoryRoot 'SmartBpReleaseSigningPublicKey.pem'
    $verifier = [System.Security.Cryptography.ECDsa]::Create()
    try {
        $verifier.ImportFromPem([System.IO.File]::ReadAllText($publicKeyPath))
        $signature = [Convert]::FromBase64String([System.IO.File]::ReadAllText($SignaturePath).Trim())
        if (-not $verifier.VerifyData($Bytes, $signature, [System.Security.Cryptography.HashAlgorithmName]::SHA256)) {
            throw "$Description signature does not match the pinned publisher public key."
        }
    }
    finally { $verifier.Dispose() }
}

function Get-ArchiveFilePaths([string] $SevenZip, [string] $ArchivePath) {
    $listing = & $SevenZip l $ArchivePath -slt -sccUTF-8
    if ($LASTEXITCODE -ne 0) { throw "Could not list archive: $ArchivePath" }
    $files = [System.Collections.Generic.List[string]]::new()
    foreach ($block in (($listing -join "`n") -split "(?:`r?`n){2,}")) {
        $pathMatch = [regex]::Match($block, '(?m)^Path\s*=\s*(.+)$')
        if (-not $pathMatch.Success) { continue }
        if ($block -match '(?m)^Folder\s*=\s*\+$') { continue }
        $path = $pathMatch.Groups[1].Value.Trim().Replace('\', '/')
        if ($path -ne $ArchivePath -and $path -notmatch '^[A-Za-z]:/') { $files.Add($path) }
    }
    return @($files | Sort-Object -Unique)
}

$requiredAssetNames = @(
    'neo-bpsys-wpf_Installer.exe',
    'neo-bpsys-wpf_Installer.exe.sha256',
    'neo-bpsys-wpf_Installer_full.exe',
    'neo-bpsys-wpf_Installer_full.exe.sha256',
    'SmartBpModule.7z',
    'SmartBpModuleManifest.json',
    'SmartBpModuleManifest.json.sig'
)
foreach ($name in $requiredAssetNames + @('ReleaseAssets.json', 'ReleaseAssets.json.sig')) {
    $path = Join-Path $BuildRoot $name
    if (-not (Test-Path -LiteralPath $path -PathType Leaf) -or (Get-Item -LiteralPath $path).Length -le 0) {
        throw "Required release artifact is missing or empty: $name"
    }
}

$commit = (& git -C $RepositoryRoot rev-parse HEAD).Trim()
if ($LASTEXITCODE -ne 0 -or $commit -ne $ExpectedCommit) { throw "Build checkout '$commit' does not match prepared commit '$ExpectedCommit'." }
$installerPath = Join-Path $BuildRoot 'neo-bpsys-wpf_Installer.exe'
$tag = (Get-Item -LiteralPath $installerPath).VersionInfo.ProductVersion.Trim()
$moduleRoot = Join-Path $BuildRoot 'SmartBpModule'
$componentPath = Join-Path $moduleRoot 'component.json'
$externalModuleManifestPath = Join-Path $BuildRoot 'SmartBpModuleManifest.json'
$moduleManifestBytes = [System.IO.File]::ReadAllBytes($externalModuleManifestPath)
Assert-SignedBytes $moduleManifestBytes (Join-Path $BuildRoot 'SmartBpModuleManifest.json.sig') 'SmartBP module manifest'
$component = Get-Content -LiteralPath $componentPath -Raw | ConvertFrom-Json
$moduleManifest = [System.Text.Encoding]::UTF8.GetString($moduleManifestBytes) | ConvertFrom-Json
$expectedModuleUrl = 'https://github.com/PLFJY/neo-bpsys-wpf/releases/download/' + [Uri]::EscapeDataString($tag) + '/SmartBpModule.7z'
if ($moduleManifest.Asset.Url -ne $expectedModuleUrl) { throw 'SmartBP module manifest asset URL does not match the installer ProductVersion tag.' }
if ($component.ModuleVersion -ne $moduleManifest.ModuleVersion -or
    $component.RuntimeAbiVersion -ne $moduleManifest.RuntimeAbiVersion -or
    $component.ComponentId -ne $moduleManifest.ComponentId -or
    $component.EntryAssembly -ne $moduleManifest.EntryAssembly -or
    $component.EntryType -ne $moduleManifest.EntryType) {
    throw 'External SmartBP module manifest and internal component.json do not agree.'
}

$releaseManifestPath = Join-Path $BuildRoot 'ReleaseAssets.json'
$releaseManifestBytes = [System.IO.File]::ReadAllBytes($releaseManifestPath)
Assert-SignedBytes $releaseManifestBytes (Join-Path $BuildRoot 'ReleaseAssets.json.sig') 'Release asset manifest'
$releaseManifest = [System.Text.Encoding]::UTF8.GetString($releaseManifestBytes) | ConvertFrom-Json
if ($releaseManifest.SchemaVersion -ne 1 -or $releaseManifest.Tag -ne $tag -or $releaseManifest.ProductVersion -ne $tag) {
    throw 'Release tag and host ProductVersion do not match the signed release asset manifest.'
}
if ($releaseManifest.SourceCommit -ne $commit -or $releaseManifest.BuildMeta -ne $commit.Substring(0, 7)) {
    throw 'Build metadata does not match the exact checked-out Git commit.'
}
if ($releaseManifest.ModuleVersion -ne $component.ModuleVersion -or $releaseManifest.RuntimeAbiVersion -ne $component.RuntimeAbiVersion) {
    throw 'Signed release metadata does not match the final SmartBP component version and ABI.'
}
$fingerprint = & (Join-Path $RepositoryRoot 'tools\Get-SmartBpInputFingerprint.ps1') -RepositoryRoot $RepositoryRoot -Commit $commit
if ($LASTEXITCODE -ne 0 -or $releaseManifest.SmartBpInputSha256 -ne $fingerprint) {
    throw 'Signed SmartBP input fingerprint does not match the checked-out source tree.'
}

$actualAssetNames = @($releaseManifest.Assets | ForEach-Object { [string]$_.Name } | Sort-Object)
if (@(Compare-Object ($requiredAssetNames | Sort-Object) $actualAssetNames).Count -ne 0) {
    throw 'Signed release manifest asset inventory differs from the required Release assets.'
}
foreach ($asset in $releaseManifest.Assets) {
    $path = Join-Path $BuildRoot $asset.Name
    if ((Get-Item -LiteralPath $path).Length -ne [long]$asset.Size -or (Get-Sha256 $path) -ne [string]$asset.Sha256) {
        throw "Signed size or SHA-256 mismatch for release asset: $($asset.Name)"
    }
}

$sevenZip = Join-Path $RepositoryRoot 'third_party\7zip\win-x64\7z.exe'
$moduleArchive = Join-Path $BuildRoot 'SmartBpModule.7z'
& $sevenZip t $moduleArchive -bso0 -bse2 -bsp0
if ($LASTEXITCODE -ne 0) { throw 'SmartBpModule.7z failed the 7-Zip integrity test.' }
$archivePaths = Get-ArchiveFilePaths $sevenZip $moduleArchive
if ($archivePaths -notcontains 'component.json' -or $archivePaths -notcontains 'SmartBpModuleOwnership.txt' -or
    $archivePaths -notcontains 'neo-bpsys-wpf.SmartBp.Module.deps.json' -or
    $archivePaths -notcontains 'neo-bpsys-wpf.SmartBp.Module.dll') {
    throw 'SmartBP archive is missing a required root manifest, ownership inventory, dependency manifest, or entry assembly.'
}
foreach ($privateDependency in @('OpenCvSharp.dll', 'RapidOcrNet.dll', 'Sdcb.PaddleInference.dll', 'Sdcb.PaddleOCR.dll', 'Tesseract.dll', 'System.Drawing.Common.dll')) {
    if ($archivePaths -notcontains $privateDependency) { throw "SmartBP archive is missing its module-owned private dependency: $privateDependency" }
}
if (-not ($archivePaths | Where-Object { $_ -match '^Runtime/Paddle/cpu/[^/]+/native/paddle_inference_c\.dll$' })) {
    throw 'SmartBP archive is missing the CPU Paddle native runtime in its owned Runtime/Paddle layout.'
}
if ($archivePaths | Where-Object { $_ -match '^SmartBpModule/' }) { throw 'SmartBP archive has an unexpected wrapper directory.' }

$ownershipPath = Join-Path $moduleRoot 'SmartBpModuleOwnership.txt'
$ownershipLines = [System.IO.File]::ReadAllLines($ownershipPath)
$filesIndex = [Array]::IndexOf($ownershipLines, 'Files:')
if ($filesIndex -lt 0) { throw 'SmartBpModuleOwnership.txt has no Files inventory.' }
$ownedPaths = @($ownershipLines[($filesIndex + 1)..($ownershipLines.Length - 1)] | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
$expectedArchivePaths = @($ownedPaths + 'SmartBpModuleOwnership.txt' | Sort-Object -Unique)
if (@(Compare-Object $expectedArchivePaths $archivePaths).Count -ne 0) {
    throw 'SmartBpModuleOwnership.txt does not match the actual SmartBP archive file inventory.'
}
foreach ($file in $component.Integrity.Files) {
    if ($archivePaths -notcontains ([string]$file.Path).Replace('\', '/')) {
        throw "SmartBP archive is missing an Integrity.Files entry: $($file.Path)"
    }
}

$metadataFiles = Get-ChildItem -LiteralPath $moduleRoot -Recurse -File | Where-Object { $_.Name -in @('component.json', 'neo-bpsys-wpf.SmartBp.Module.deps.json', 'SmartBpModuleOwnership.txt') }
foreach ($file in $metadataFiles) {
    $text = [System.IO.File]::ReadAllText($file.FullName)
    if ($text -match '(?i)([A-Z]:\\Users\\|[A-Z]:\\_PersonalStuff\\|\\\.codex\\worktrees\\)') {
        throw "SmartBP publish metadata contains a development-machine path: $($file.Name)"
    }
}

# Execute installers only on disposable GitHub-hosted runners; local validation uses the published host.
$isGitHubActionsRunner = $env:GITHUB_ACTIONS -eq 'true' -and $env:RUNNER_ENVIRONMENT -eq 'github-hosted'
if ($AllowLocalEndToEnd -and -not $isGitHubActionsRunner) { Write-Warning 'Local installer execution is disabled; validating artifacts and runtime only.' }
$verificationId = [Guid]::NewGuid().ToString('N')
$verificationTemp = Join-Path ([System.IO.Path]::GetTempPath()) "neo-bpsys-release-verify-$verificationId"
$diagnosticsRoot = Join-Path $BuildRoot 'release-verification-diagnostics'
$appInstallRoot = Join-Path $verificationTemp 'app'
$moduleInstallRoot = if ($isGitHubActionsRunner) {
    Join-Path $env:USERPROFILE "SmartBpModuleVerify-$verificationId"
} else {
    Join-Path (Join-Path $env:LOCALAPPDATA "neo-bpsys-release-verify-$verificationId") 'module'
}
$moduleIsolationRoot = if ($isGitHubActionsRunner) { $moduleInstallRoot } else { Split-Path -Parent $moduleInstallRoot }
$appDataRoot = Join-Path $verificationTemp 'appdata'
$localAppDataRoot = Join-Path $verificationTemp 'localappdata'
$installLog = Join-Path $verificationTemp 'full-installer.log'
$extractedArchiveRoot = Join-Path $verificationTemp 'archive'
$verificationEnvironment = @{ APPDATA = $appDataRoot; LOCALAPPDATA = $localAppDataRoot; NEO_BPSYS_APPDATA_ROOT = $appDataRoot; TEMP = $verificationTemp; TMP = $verificationTemp }
if (Test-Path -LiteralPath $diagnosticsRoot) {
    throw "Release verification diagnostics directory already exists; refusing to overwrite it: $diagnosticsRoot"
}
New-Item -ItemType Directory -Path $verificationTemp, $appInstallRoot, $moduleIsolationRoot, $moduleInstallRoot, $extractedArchiveRoot, $appDataRoot, $localAppDataRoot, $diagnosticsRoot | Out-Null
$verificationSucceeded = $false
try {
    if ($isGitHubActionsRunner) {
        $fullInstaller = Join-Path $BuildRoot 'neo-bpsys-wpf_Installer_full.exe'
        $arguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /NOICONS /DIR=`"$appInstallRoot`" /SMARTBPMODULEDIR=`"$moduleInstallRoot`" /LOG=`"$installLog`""
        $process = Start-ProcessWithTimeout $fullInstaller $arguments 1800 $verificationEnvironment
        if ($process.ExitCode -ne 0) { throw "Full Installer exited with code $($process.ExitCode). See $installLog" }

    }
    & $sevenZip x $moduleArchive "-o$extractedArchiveRoot" -y -bso0 -bse2 -bsp0
    if ($LASTEXITCODE -ne 0) { throw 'Could not extract the independent SmartBP archive for Full Installer comparison.' }
    $archiveFiles = @(Get-ChildItem -LiteralPath $extractedArchiveRoot -Recurse -File | ForEach-Object {
        [PSCustomObject]@{ Path = [System.IO.Path]::GetRelativePath($extractedArchiveRoot, $_.FullName).Replace('\', '/'); Hash = Get-Sha256 $_.FullName }
    } | Sort-Object Path)
    if ($isGitHubActionsRunner) {
        $installedFiles = @(Get-ChildItem -LiteralPath $moduleInstallRoot -Recurse -File | ForEach-Object {
            [PSCustomObject]@{ Path = [System.IO.Path]::GetRelativePath($moduleInstallRoot, $_.FullName).Replace('\', '/'); Hash = Get-Sha256 $_.FullName }
        } | Sort-Object Path)
        if ($archiveFiles.Count -ne $installedFiles.Count) { throw "Full Installer module file count differs from SmartBpModule.7z. See $installLog" }
        for ($index = 0; $index -lt $archiveFiles.Count; $index++) {
            if ($archiveFiles[$index].Path -ne $installedFiles[$index].Path -or $archiveFiles[$index].Hash -ne $installedFiles[$index].Hash) {
                throw "Full Installer module differs from the standalone archive at '$($archiveFiles[$index].Path)'. See $installLog"
            }
        }

    }

    # Load through the installed production host, SmartBpModuleManager and SmartBpModuleLoadContext.
    # This verifies the real shared-contract/DI bridge without running an OCR inference workload.
    $runtimeHost = if ($isGitHubActionsRunner) { Join-Path $appInstallRoot 'neo-bpsys-wpf.exe' } else { Join-Path $BuildRoot 'neo-bpsys-wpf/neo-bpsys-wpf.exe' }
    if (-not $isGitHubActionsRunner) { $moduleInstallRoot = $extractedArchiveRoot }
    $runtimeProbeArguments = "--verify-smartbp-runtime `"$moduleInstallRoot`""
    $runtimeProbe = Start-ProcessWithTimeout $runtimeHost $runtimeProbeArguments 120 $verificationEnvironment
    if ($runtimeProbe.ExitCode -ne 0) { throw "Production SmartBP load/DI probe exited with code $($runtimeProbe.ExitCode). See the runner app log and $installLog" }

    $verificationSucceeded = $true
}
catch {
    try {
        if (Test-Path -LiteralPath $installLog) {
            Copy-Item -LiteralPath $installLog -Destination (Join-Path $diagnosticsRoot 'full-installer.log') -Force
        }
        $appLogRoot = Join-Path $appDataRoot 'neo-bpsys-wpf'
        if (Test-Path -LiteralPath $appLogRoot) {
            Copy-Item -LiteralPath $appLogRoot -Destination (Join-Path $diagnosticsRoot 'appdata') -Recurse -Force
        }
        $failure = @(
            "Verification failed for tag $tag ($commit).",
            "Temporary verification directory: $verificationTemp",
            "Installed module directory: $moduleInstallRoot",
            "Failure: $($_.Exception.ToString())"
        ) -join [Environment]::NewLine
        Set-Content -LiteralPath (Join-Path $diagnosticsRoot 'failure.txt') -Value $failure -Encoding UTF8
    }
    catch {
        Write-Warning "Could not copy all verification diagnostics: $($_.Exception.Message)"
    }
    throw
}
finally {
    if ($verificationSucceeded) {
        $safeModuleRoot = [System.IO.Path]::GetFullPath($moduleIsolationRoot)
        $expectedPrefix = if ($isGitHubActionsRunner) {
            [System.IO.Path]::GetFullPath((Join-Path $env:USERPROFILE 'SmartBpModuleVerify-'))
        } else {
            [System.IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA 'neo-bpsys-release-verify-'))
        }
        if ($safeModuleRoot.StartsWith($expectedPrefix, [StringComparison]::OrdinalIgnoreCase) -and (Test-Path -LiteralPath $safeModuleRoot)) {
            Remove-Item -LiteralPath $safeModuleRoot -Recurse -Force -ErrorAction Continue
        }
        if (Test-Path -LiteralPath $verificationTemp) { Remove-Item -LiteralPath $verificationTemp -Recurse -Force -ErrorAction Continue }
        if (Test-Path -LiteralPath $diagnosticsRoot) { Remove-Item -LiteralPath $diagnosticsRoot -Force -ErrorAction Continue }
    }
    else {
        Write-Warning "Full Installer verification failed; installer log and isolated app data are preserved under '$diagnosticsRoot', and temporary files remain under '$verificationTemp'."
    }
}

Write-Host "Verified signed release assets and production SmartBP load/DI path (installer transaction only on disposable Actions runners) for $tag ($commit)." -ForegroundColor Green
