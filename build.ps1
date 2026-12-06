#Requires -Version 5.1
param(
    [Parameter()]
    [ValidateSet("Release", "Beta", "Preview")]
    [string] $Configuration = "Release"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Get-ScriptDirectory {
    # Works in Windows PowerShell 5.1 and PowerShell 7+
    if ($PSScriptRoot) { return $PSScriptRoot }

    # Fallback when $PSScriptRoot is empty (e.g., pasted into console)
    $path = $MyInvocation.MyCommand.Path
    if ($path) { return (Split-Path -Parent $path) }

    throw "Cannot determine script directory. Please run this as a .ps1 file."
}

function Invoke-External {
    param(
        [Parameter(Mandatory)] [string] $FilePath,
        [Parameter()] [string[]] $Arguments = @(),
        [Parameter()] [string] $WorkingDirectory,
        [Parameter()] [string] $ErrorMessage = "External command failed."
    )

    $oldLocation = $null
    if ($WorkingDirectory) {
        $oldLocation = Get-Location
        Set-Location -LiteralPath $WorkingDirectory
    }
    try {
        & $FilePath @Arguments
        if ($LASTEXITCODE -ne 0) {
            throw "$ErrorMessage (ExitCode=$LASTEXITCODE): $FilePath $($Arguments -join ' ')"
        }
    }
    finally {
        if ($null -ne $oldLocation) {
            Set-Location -LiteralPath $oldLocation
        }
    }
}

function Get-Sha256Hash {
    param(
        [Parameter(Mandatory)] [string] $LiteralPath
    )

    $stream = [System.IO.File]::OpenRead($LiteralPath)
    try {
        $sha256 = [System.Security.Cryptography.SHA256]::Create()
        try {
            $hashBytes = $sha256.ComputeHash($stream)
            return ([System.BitConverter]::ToString($hashBytes) -replace '-', '').ToLowerInvariant()
        }
        finally {
            $sha256.Dispose()
        }
    }
    finally {
        $stream.Dispose()
    }
}

function Write-SmartBpReleaseSignature {
    param([Parameter(Mandatory)] [string] $LiteralPath)
    $privateKeyPem = $env:SMARTBP_RELEASE_SIGNING_PRIVATE_KEY_PEM
    if ([string]::IsNullOrWhiteSpace($privateKeyPem)) {
        throw 'SMARTBP_RELEASE_SIGNING_PRIVATE_KEY_PEM is required to create trusted release assets. Configure the GitHub Actions secret or provide the local key explicitly.'
    }

    $signer = [System.Security.Cryptography.ECDsa]::Create()
    try {
        $signer.ImportFromPem($privateKeyPem)
        $signature = $signer.SignData([System.IO.File]::ReadAllBytes($LiteralPath), [System.Security.Cryptography.HashAlgorithmName]::SHA256)
        $signaturePath = $LiteralPath + '.sig'
        [System.IO.File]::WriteAllText($signaturePath, [Convert]::ToBase64String($signature), (New-Object System.Text.UTF8Encoding($false)))
        return $signaturePath
    }
    finally { $signer.Dispose() }
}

function Write-SmartBpModuleIntegrity {
    param(
        [Parameter(Mandatory)] [string] $ModuleRoot
    )

    $manifestPath = Join-Path $ModuleRoot 'component.json'
    $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
    # 清单不哈希自身；可变数据分类来自共享资产清单。
    $mutableRoots = @($script:SmartBpManagedAssetRoots | ForEach-Object { "$_/" })
    $records = @(
        Get-ChildItem -LiteralPath $ModuleRoot -Recurse -File | Sort-Object FullName | ForEach-Object {
            $relative = (Get-RelativePathCompat -BasePath $ModuleRoot -TargetPath $_.FullName) -replace '\\', '/'
            $mutable = $false
            foreach ($root in $mutableRoots) {
                if ($relative.StartsWith($root, [StringComparison]::OrdinalIgnoreCase)) { $mutable = $true; break }
            }
            if ($relative -ne 'component.json' -and -not $mutable) {
                [ordered]@{ Path = $relative; Size = $_.Length; Sha256 = (Get-Sha256Hash -LiteralPath $_.FullName) }
            }
        }
    )
    if (-not ($records | Where-Object { $_.Path -eq 'neo-bpsys-wpf.SmartBp.Module.dll' })) {
        throw 'SmartBP integrity inventory is missing the module entry assembly.'
    }
    $integrity = [ordered]@{ Version = 1; Files = $records }
    $manifest | Add-Member -NotePropertyName Integrity -NotePropertyValue $integrity -Force
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    $manifestJson = $manifest | ConvertTo-Json -Depth 8
    if ($utf8NoBom.GetByteCount($manifestJson) -gt 8MB) { throw 'SmartBP component manifest exceeds the 8 MiB runtime limit.' }
    [System.IO.File]::WriteAllText($manifestPath, $manifestJson, $utf8NoBom)
    return $integrity
}

function Get-RelativePathCompat {
    param(
        [Parameter(Mandatory)] [string] $BasePath,
        [Parameter(Mandatory)] [string] $TargetPath
    )

    $baseFullPath = [System.IO.Path]::GetFullPath($BasePath)
    if (-not $baseFullPath.EndsWith([System.IO.Path]::DirectorySeparatorChar.ToString()) -and
        -not $baseFullPath.EndsWith([System.IO.Path]::AltDirectorySeparatorChar.ToString())) {
        $baseFullPath += [System.IO.Path]::DirectorySeparatorChar
    }

    $targetFullPath = [System.IO.Path]::GetFullPath($TargetPath)
    $baseUri = New-Object System.Uri($baseFullPath)
    $targetUri = New-Object System.Uri($targetFullPath)
    $relativeUri = $baseUri.MakeRelativeUri($targetUri)
    $relativePath = [System.Uri]::UnescapeDataString($relativeUri.ToString())
    return $relativePath -replace '/', [System.IO.Path]::DirectorySeparatorChar
}

function Get-ManagedAssemblyIdentity {
    param([Parameter(Mandatory)] [string] $Path)
    try { return [System.Reflection.AssemblyName]::GetAssemblyName($Path) }
    catch [System.BadImageFormatException] { return $null }
    catch [System.IO.FileLoadException] { return $null }
}

function Test-SharedAssemblyIdentityCompatible {
    param(
        [Parameter(Mandatory)] [System.Reflection.AssemblyName] $ModuleIdentity,
        [Parameter(Mandatory)] [System.Reflection.AssemblyName] $HostIdentity
    )

    $moduleTokenBytes = $ModuleIdentity.GetPublicKeyToken()
    $hostTokenBytes = $HostIdentity.GetPublicKeyToken()
    if ($null -eq $moduleTokenBytes) { $moduleTokenBytes = [byte[]]@() }
    if ($null -eq $hostTokenBytes) { $hostTokenBytes = [byte[]]@() }
    $moduleToken = [System.BitConverter]::ToString($moduleTokenBytes) -replace '-', ''
    $hostToken = [System.BitConverter]::ToString($hostTokenBytes) -replace '-', ''
    $moduleCulture = if ($null -ne $ModuleIdentity.CultureName) { $ModuleIdentity.CultureName } else { '' }
    $hostCulture = if ($null -ne $HostIdentity.CultureName) { $HostIdentity.CultureName } else { '' }
    return [string]::Equals($ModuleIdentity.Name, $HostIdentity.Name, [StringComparison]::OrdinalIgnoreCase) -and
        [string]::Equals($moduleCulture, $hostCulture, [StringComparison]::OrdinalIgnoreCase) -and
        [string]::Equals($moduleToken, $hostToken, [StringComparison]::OrdinalIgnoreCase) -and
        ($null -eq $ModuleIdentity.Version -or $null -eq $HostIdentity.Version -or $HostIdentity.Version -ge $ModuleIdentity.Version)
}

function Sync-SmartBpManagedAssetCatalog {
    param([Parameter(Mandatory)] [string] $RepositoryRoot)

    $catalogPath = Join-Path $RepositoryRoot 'neo-bpsys-wpf\Resources\SmartBpManagedAssets.json'
    $catalog = Get-Content -LiteralPath $catalogPath -Raw | ConvertFrom-Json
    if ($catalog.schemaVersion -ne 1 -or $null -eq $catalog.managedAssetRoots) {
        throw "Unsupported or incomplete SmartBP managed asset catalog: $catalogPath"
    }

    $roots = @($catalog.managedAssetRoots | ForEach-Object { [string]$_.path })
    if ($roots.Count -eq 0 -or $roots.Count -ne @($roots | Select-Object -Unique).Count) {
        throw 'SmartBP managed asset catalog has no roots or contains duplicates.'
    }
    foreach ($root in $roots) {
        if ([string]::IsNullOrWhiteSpace($root) -or $root.StartsWith('/') -or $root.Contains([char]92) -or
            $root.Contains(':') -or @($root.Split('/') | Where-Object { $_ -in @('', '.', '..') }).Count -gt 0) {
            throw "SmartBP managed asset catalog contains an unsafe relative path: $root"
        }
    }

    $script:SmartBpManagedAssetRoots = $roots
    $innoExcludes = ($roots | ForEach-Object { $_.Replace('/', [char]92) }) -join ','
    $innoConditions = @($roots | ForEach-Object {
        $pascalRoot = $_.Replace("'", "''")
        "    (CompareText(RelativePath, '$pascalRoot') = 0) or (Pos('$pascalRoot/', RelativePath) = 1)"
    }) -join " or`r`n"
    $innoCode = @(
        'function SmartBpIsManagedAssetPath(RelativePath: string): Boolean;'
        'begin'
        '  Result :='
        $innoConditions + ';'
        'end;'
        ''
    ) -join "`r`n"
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    $definesPath = Join-Path $RepositoryRoot 'Installer\SmartBpManagedAssetDefines.generated.issinc'
    $codePath = Join-Path $RepositoryRoot 'Installer\SmartBpManagedAssetCode.generated.issinc'
    [System.IO.File]::WriteAllText($definesPath, "#define SmartBpManagedAssetExcludes `"$innoExcludes`"`r`n", $utf8NoBom)
    [System.IO.File]::WriteAllText($codePath, $innoCode, $utf8NoBom)
}

# Switch to the script's directory
$ScriptDir = Get-ScriptDirectory
Set-Location -Path $ScriptDir

# Paths
$RepoRoot = $ScriptDir
$BuildRoot = Join-Path $RepoRoot "build"
$BuildPath = Join-Path $RepoRoot "build\neo-bpsys-wpf"
$ModuleBuildPath = Join-Path $RepoRoot "build\SmartBpModule"
$ProjPath  = Join-Path $RepoRoot "neo-bpsys-wpf\neo-bpsys-wpf.csproj"
$ModuleProjPath = Join-Path $RepoRoot "neo-bpsys-wpf.SmartBp.Module\neo-bpsys-wpf.SmartBp.Module.csproj"
$TeamJsonMakerProjPath = Join-Path $RepoRoot "Built-inPlugins\neo-bpsys-wpf.TeamJsonMaker\neo-bpsys-wpf.TeamJsonMaker.csproj"
$WebRendererProjPath = Join-Path $RepoRoot "Built-inPlugins\neo-bpsys-wpf.WebRenderer\neo-bpsys-wpf.WebRenderer.csproj"
$RuntimeIdentifier = "win-x64"
$SelfContained = "false"

Sync-SmartBpManagedAssetCatalog -RepositoryRoot $RepoRoot

# Clean build output before packaging.
$repoFullPath = [System.IO.Path]::GetFullPath($RepoRoot)
$buildRootFullPath = [System.IO.Path]::GetFullPath($BuildRoot)
$expectedBuildRoot = [System.IO.Path]::GetFullPath((Join-Path $repoFullPath "build"))
if (-not [string]::Equals($buildRootFullPath, $expectedBuildRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "Refusing to clean unexpected build directory: $buildRootFullPath"
}
if (Test-Path -LiteralPath $buildRootFullPath) {
    Remove-Item -LiteralPath $buildRootFullPath -Recurse -Force
}
New-Item -ItemType Directory -Path $BuildPath | Out-Null

# Get git hash (fail fast if git not available / not a repo)
$gitHashRaw = & git rev-parse --short=7 HEAD
if ($LASTEXITCODE -ne 0 -or -not $gitHashRaw) {
    throw "Failed to get git hash. Ensure git is installed and this is a git repository."
}
$GitHash = $gitHashRaw.Trim()

# Build (dotnet publish)
Invoke-External -FilePath "dotnet" -Arguments @(
    "restore", $ProjPath,
    "-r", $RuntimeIdentifier,
    "/p:SelfContained=$SelfContained"
) -ErrorMessage "dotnet restore failed"

Invoke-External -FilePath "dotnet" -Arguments @(
    "restore", $TeamJsonMakerProjPath,
    "-r", $RuntimeIdentifier,
    "/p:SelfContained=$SelfContained"
) -ErrorMessage "TeamJsonMaker plugin restore failed"

Invoke-External -FilePath "dotnet" -Arguments @(
    "restore", $WebRendererProjPath,
    "-r", $RuntimeIdentifier,
    "/p:SelfContained=$SelfContained"
) -ErrorMessage "Web Renderer plugin restore failed"

Invoke-External -FilePath "dotnet" -Arguments @(
    "publish", $ProjPath,
    "-c", $Configuration,
    "-o", $BuildPath,
    "-r", $RuntimeIdentifier,
    "--self-contained", $SelfContained,
    "/p:BuildMeta=$GitHash",
    "/p:RequireWebRenderer=true",
    "/p:WebRendererSkipWebBuild=false"
) -ErrorMessage "dotnet publish failed"

# Validate build artifact exists (required by Inno Setup script)
$MainExe = Join-Path $BuildPath "neo-bpsys-wpf.exe"
if (-not (Test-Path -LiteralPath $MainExe)) {
    Write-Host "Build output missing: $MainExe" -ForegroundColor Red
    Write-Host "Contents of {$BuildPath}:" -ForegroundColor Yellow
    Get-ChildItem -Path $BuildPath -Recurse | Format-Table -AutoSize
    throw "dotnet publish finished but main executable was not produced."
}

# Official installers always include the complete Web Renderer plugin.
$WebRendererOutput = Join-Path $BuildPath "Plugins\top.plfjy.bpsys.WebRenderer"
foreach ($requiredFile in @("neo-bpsys-wpf.WebRenderer.dll", "manifest.yml", "Host\neo-bpsys-wpf.WebRenderer.Host.exe", "Host\wwwroot\index.html", "Host\wwwroot\.web-renderer-build.stamp")) {
    if (-not (Test-Path -LiteralPath (Join-Path $WebRendererOutput $requiredFile) -PathType Leaf)) {
        throw "Required Web Renderer artifact missing: $requiredFile"
    }
}
if (-not (Get-ChildItem -LiteralPath (Join-Path $WebRendererOutput "Host\wwwroot\assets") -Filter *.js -Recurse -File -ErrorAction SilentlyContinue)) {
    throw "Required Web Renderer JavaScript assets are missing."
}
$ReleaseTag = (Get-Item -LiteralPath $MainExe).VersionInfo.ProductVersion.Trim()
if ([string]::IsNullOrWhiteSpace($ReleaseTag)) {
    throw "Failed to read release tag from ProductVersion: $MainExe"
}
$VersionPropsText = Get-Content -LiteralPath (Join-Path $RepoRoot 'Directory.Build.props') -Raw
$versionPrefixMatch = [regex]::Match($VersionPropsText, '<VersionPrefix(?:\s+Condition="[^"]+")?>([^<]+)</VersionPrefix>')
if (-not $versionPrefixMatch.Success -or $versionPrefixMatch.Groups[1].Value -notmatch '^\d+\.\d+\.\d+(?:\.\d+)?$') {
    throw 'Could not resolve a numeric application VersionPrefix for the SmartBP compatibility contract.'
}
$RequiredAppVersion = '>=' + $versionPrefixMatch.Groups[1].Value

# Pack installer
$IsccPath      = Join-Path $RepoRoot "Installer\Inno Setup 6\ISCC.exe"
$InstallerIss  = Join-Path $RepoRoot "Installer\build_Installer.iss"

if (-not (Test-Path -LiteralPath $IsccPath)) {
    throw "ISCC.exe not found at: $IsccPath"
}
if (-not (Test-Path -LiteralPath $InstallerIss)) {
    throw ".iss script not found at: $InstallerIss"
}

Invoke-External -FilePath $IsccPath -Arguments @($InstallerIss) -ErrorMessage "Inno Setup packaging failed"

$LiteInstaller = Join-Path $RepoRoot "build\neo-bpsys-wpf_Installer.exe"
$LiteHash = Join-Path $RepoRoot "build\neo-bpsys-wpf_Installer.exe.sha256"
if (-not (Test-Path -LiteralPath $LiteInstaller)) {
    throw "Lite installer missing: $LiteInstaller"
}
Get-Sha256Hash -LiteralPath $LiteInstaller | Set-Content -LiteralPath $LiteHash -NoNewline

if (Test-Path -LiteralPath $ModuleBuildPath) {
    Remove-Item -LiteralPath $ModuleBuildPath -Recurse -Force
}
New-Item -ItemType Directory -Path $ModuleBuildPath | Out-Null

Invoke-External -FilePath "dotnet" -Arguments @(
    "restore", $ModuleProjPath,
    "-r", $RuntimeIdentifier,
    "/p:SelfContained=$SelfContained"
) -ErrorMessage "SmartBP module restore failed"

Invoke-External -FilePath "dotnet" -Arguments @(
    "publish", $ModuleProjPath,
    "-c", $Configuration,
    "-o", $ModuleBuildPath,
    "-r", $RuntimeIdentifier,
    "--self-contained", $SelfContained
) -ErrorMessage "SmartBP module publish failed"

$AssemblyOwnershipPath = Join-Path $RepoRoot 'SmartBpModuleAssemblyOwnership.json'
$AssemblyOwnership = Get-Content -LiteralPath $AssemblyOwnershipPath -Raw | ConvertFrom-Json
if ($AssemblyOwnership.schemaVersion -ne 1 -or $null -eq $AssemblyOwnership.sharedHostAssemblies) {
    throw "Unsupported SmartBP assembly ownership manifest: $AssemblyOwnershipPath"
}
$SharedAssemblyNames = @{}
foreach ($sharedName in $AssemblyOwnership.sharedHostAssemblies) {
    $name = [string]$sharedName
    if ([string]::IsNullOrWhiteSpace($name) -or $SharedAssemblyNames.ContainsKey($name)) {
        throw "SmartBP assembly ownership manifest contains an empty or duplicate name: '$name'"
    }
    $SharedAssemblyNames[$name] = $true
}

$HostAssemblyIdentities = @{}
$hostManagedFiles = [System.Collections.Generic.List[System.IO.FileInfo]]::new()
Get-ChildItem -LiteralPath $BuildPath -File -Filter '*.dll' | ForEach-Object { $hostManagedFiles.Add($_) }
# Host resource satellites live one level below the publish root; plugin-private DLLs deeper in Plugins must not prove a host shared dependency exists.
Get-ChildItem -LiteralPath $BuildPath -Directory | ForEach-Object {
    Get-ChildItem -LiteralPath $_.FullName -File -Filter '*.resources.dll' | ForEach-Object { $hostManagedFiles.Add($_) }
}
$hostManagedFiles | ForEach-Object {
    $identity = Get-ManagedAssemblyIdentity -Path $_.FullName
    if ($null -ne $identity) {
        if (-not $HostAssemblyIdentities.ContainsKey($identity.Name)) { $HostAssemblyIdentities[$identity.Name] = [System.Collections.Generic.List[object]]::new() }
        $HostAssemblyIdentities[$identity.Name].Add($identity)
    }
}

Get-ChildItem -LiteralPath $ModuleBuildPath -Recurse -File -Filter '*.dll' | ForEach-Object {
    $moduleIdentity = Get-ManagedAssemblyIdentity -Path $_.FullName
    if ($null -eq $moduleIdentity) { return }
    $sharedName = $moduleIdentity.Name
    $isSatellite = $sharedName.EndsWith('.resources', [StringComparison]::OrdinalIgnoreCase)
    if ($isSatellite) { $sharedName = $sharedName.Substring(0, $sharedName.Length - '.resources'.Length) }
    if (-not $SharedAssemblyNames.ContainsKey($sharedName)) { return }

    $hostCandidates = if ($HostAssemblyIdentities.ContainsKey($moduleIdentity.Name)) { $HostAssemblyIdentities[$moduleIdentity.Name] } else { @() }
    $compatibleHost = @($hostCandidates | Where-Object { Test-SharedAssemblyIdentityCompatible -ModuleIdentity $moduleIdentity -HostIdentity $_ }) | Select-Object -First 1
    if ($null -eq $compatibleHost) {
        if ($isSatellite) { return }
        $available = @($hostCandidates | ForEach-Object FullName) -join ', '
        throw "Shared SmartBP assembly '$($moduleIdentity.FullName)' is not supplied compatibly by the host. Host candidates: $available"
    }

    Remove-Item -LiteralPath $_.FullName -Force
    Write-Host "Removed explicitly shared managed assembly: $($moduleIdentity.FullName)"
}

$ComponentManifestPath = Join-Path $ModuleBuildPath "component.json"
if (-not (Test-Path -LiteralPath $ComponentManifestPath)) {
    throw "SmartBP module component manifest missing: $ComponentManifestPath"
}
$ComponentManifest = Get-Content -LiteralPath $ComponentManifestPath -Raw | ConvertFrom-Json
$ModuleVersion = [string]$ComponentManifest.ModuleVersion
if ([string]::IsNullOrWhiteSpace($ModuleVersion)) {
    throw "SmartBP module component manifest has empty ModuleVersion: $ComponentManifestPath"
}
$null = [Version]::Parse($ModuleVersion)
$RuntimeAbiValue = $ComponentManifest.RuntimeAbiVersion
if (($RuntimeAbiValue -isnot [int]) -and ($RuntimeAbiValue -isnot [long])) {
    throw "SmartBP component manifest RuntimeAbiVersion must be a positive JSON integer: $ComponentManifestPath"
}
if ($RuntimeAbiValue -le 0 -or $RuntimeAbiValue -gt [int]::MaxValue) {
    throw "SmartBP component manifest has an invalid RuntimeAbiVersion: $ComponentManifestPath"
}
$ModuleRuntimeAbiVersion = [int]$RuntimeAbiValue
if ($ComponentManifest.ComponentId -ne 'SmartBpModule' -or
    $ComponentManifest.Rid -ne 'win-x64' -or
    $ComponentManifest.EntryAssembly -ne 'neo-bpsys-wpf.SmartBp.Module.dll' -or
    $ComponentManifest.EntryType -ne 'neo_bpsys_wpf.SmartBp.Module.SmartBpModuleEntryPoint') {
    throw "SmartBP component manifest metadata does not match the supported module contract: $ComponentManifestPath"
}
Write-Host "SmartBP module version: $ModuleVersion" -ForegroundColor Cyan

$OwnershipManifestPath = Join-Path $ModuleBuildPath 'SmartBpModuleOwnership.txt'
$OwnershipFilePaths = @(
    Get-ChildItem -LiteralPath $ModuleBuildPath -Recurse -File |
        Where-Object { $_.FullName -ne $OwnershipManifestPath } |
        ForEach-Object {
            (Get-RelativePathCompat -BasePath $ModuleBuildPath -TargetPath $_.FullName) -replace '\\', '/'
        }
)
$ownershipLines = @(
    'SmartBpModuleOwnership=1'
    'ComponentId=SmartBpModule'
    "ModuleVersion=$ModuleVersion"
    "RuntimeAbiVersion=$ModuleRuntimeAbiVersion"
    'EntryAssembly=neo-bpsys-wpf.SmartBp.Module.dll'
    'EntryType=neo_bpsys_wpf.SmartBp.Module.SmartBpModuleEntryPoint'
    'Files:'
) + $OwnershipFilePaths
[System.IO.File]::WriteAllLines($OwnershipManifestPath, $ownershipLines, (New-Object System.Text.UTF8Encoding($false)))
$ModuleIntegrity = Write-SmartBpModuleIntegrity -ModuleRoot $ModuleBuildPath

$ModuleArchive = Join-Path $RepoRoot "build\SmartBpModule.7z"
if (Test-Path -LiteralPath $ModuleArchive) {
    Remove-Item -LiteralPath $ModuleArchive -Force
}

$SevenZipExe = Join-Path $RepoRoot "third_party\7zip\win-x64\7z.exe"
if (-not (Test-Path -LiteralPath $SevenZipExe)) {
    throw "Official 7-Zip x64 binary missing. Run tools\Fetch-SevenZip.ps1 -Update first. Expected: $SevenZipExe"
}

$ListFile = Join-Path $RepoRoot "build\smartbp-module-filelist.txt"
try {
    # 枚举 staging 内全部文件，生成排序后的 UTF-8 无 BOM list file（相对路径，/ 分隔）
    # 使用 StringComparer.Ordinal 做序号排序，保证跨环境排序一致。
    # 注:Sort-Object -Ordinal 仅 PowerShell 7.4+ 支持，这里改用 [Array]::Sort 以兼容 PS 5.1+。
    $moduleFiles = @(
        Get-ChildItem -LiteralPath $ModuleBuildPath -Recurse -File |
            ForEach-Object {
                $relativePath = Get-RelativePathCompat -BasePath $ModuleBuildPath -TargetPath $_.FullName
                $relativePath -replace '\\', '/'
            }
    )
    if ($moduleFiles.Count -eq 0) {
        throw "SmartBP module staging directory is empty: $ModuleBuildPath"
    }
    $moduleFilesArray = [string[]]$moduleFiles
    [Array]::Sort($moduleFilesArray, [System.StringComparer]::Ordinal)
    $moduleFiles = $moduleFilesArray
    $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
    [System.IO.File]::WriteAllLines($ListFile, $moduleFiles, $utf8NoBom)

    Invoke-External -FilePath $SevenZipExe `
        -Arguments @(
            "a",
            "-t7z",
            $ModuleArchive,
            "@$ListFile",
            "-m0=lzma2",
            "-mx=9",
            "-mmt=on",
            "-y",
            "-bso1",
            "-bse2",
            "-bsp1",
            "-bb1",
            "-scsUTF-8"
        ) `
        -WorkingDirectory $ModuleBuildPath `
        -ErrorMessage "SmartBP module 7z packaging failed"
}
catch {
    if (Test-Path -LiteralPath $ModuleArchive) {
        Remove-Item -LiteralPath $ModuleArchive -Force
    }
    throw
}
finally {
    if (Test-Path -LiteralPath $ListFile) {
        Remove-Item -LiteralPath $ListFile -Force
    }
}

# 打包后验证：7z t 完整性测试
Invoke-External -FilePath $SevenZipExe `
    -Arguments @("t", $ModuleArchive, "-bso0", "-bse2", "-bsp0") `
    -ErrorMessage "SmartBP module archive integrity test (7z t) failed"

# 列表内容校验
# 使用 -slt -ba:输出结构化的条目块(每个条目含 Path = 字段),-ba 抑制归档级头部。
# 相比默认表格输出,结构化字段更稳定,正则匹配 Path = 不受列宽/对齐影响。
# 注:PowerShell 捕获外部命令输出得到的是字符串数组(每行一个元素),-notmatch 对数组
# 操作会返回"不匹配的元素列表"(非空即真),语义错误。这里先 join 成单个字符串,
# 再用 (?m) 多行模式匹配,确保 -notmatch 在单字符串上正确返回布尔值。
$listOutput = & $SevenZipExe l $ModuleArchive -slt -ba -sccUTF-8
if ($LASTEXITCODE -ne 0) {
    throw "SmartBP module archive list verification failed (exit code $LASTEXITCODE)"
}
$listText = ($listOutput -join "`n")
if ($listText -notmatch '(?m)^Path\s*=\s*component\.json\s*$') {
    throw "SmartBP module archive missing component.json"
}
if ($listText -match '(?m)^Path\s*=\s*SmartBpModule[/\\]') {
    throw "SmartBP module archive has unexpected SmartBpModule/ top-level directory"
}
if ($listText -match '(?m)^Path\s*=\s*SmartBpModule\.7z') {
    throw "SmartBP module archive contains its own output archive"
}
if ($listText -match '(?m)^Path\s*=\s*smartbp-module-filelist\.txt') {
    throw "SmartBP module archive contains the list file"
}

$ModuleArchiveHash = Get-Sha256Hash -LiteralPath $ModuleArchive
$ModuleArchiveSize = (Get-Item -LiteralPath $ModuleArchive).Length
$ModuleManifestPath = Join-Path $RepoRoot "build\SmartBpModuleManifest.json"
$escapedReleaseTag = [Uri]::EscapeDataString($ReleaseTag)
$moduleProjectXml = [System.Xml.XmlDocument]::new()
$moduleProjectXml.Load($ModuleProjPath)
$packageVersions = [ordered]@{}
foreach ($packageId in @(
    'OpenCvSharp4.Windows.Slim',
    'OpenCvSharp4.WpfExtensions',
    'Sdcb.PaddleInference.runtime.win64.mkl',
    'Sdcb.PaddleOCR',
    'Sdcb.PaddleOCR.Models.Online'
)) {
    $packageReferences = @($moduleProjectXml.SelectNodes('//PackageReference') | Where-Object { $_.GetAttribute('Include') -eq $packageId })
    if ($packageReferences.Count -ne 1) {
        throw "Expected exactly one SmartBP PackageReference for '$packageId'."
    }

    $packageVersion = $packageReferences[0].GetAttribute('Version')
    if ([string]::IsNullOrWhiteSpace($packageVersion)) {
        $packageVersionNode = $packageReferences[0].SelectSingleNode('Version')
        if ($null -ne $packageVersionNode) { $packageVersion = $packageVersionNode.InnerText.Trim() }
    }

    $propertyMatch = [regex]::Match($packageVersion, '^\$\(([^)]+)\)$')
    if ($propertyMatch.Success) {
        $propertyName = $propertyMatch.Groups[1].Value
        $propertyValues = @($moduleProjectXml.SelectNodes("/Project/PropertyGroup/$propertyName") | ForEach-Object { $_.InnerText.Trim() } | Select-Object -Unique)
        if ($propertyValues.Count -ne 1) {
            throw "Could not resolve one project value for SmartBP package property '$propertyName'."
        }
        $packageVersion = $propertyValues[0]
    }

    if ($packageVersion -notmatch '^\d+(?:\.\d+){1,3}(?:[-+][0-9A-Za-z.-]+)?$') {
        throw "SmartBP package '$packageId' has an invalid or unresolved version '$packageVersion'."
    }
    $packageVersions[$packageId] = $packageVersion
}
$ModuleManifest = [ordered]@{
    ComponentId = [string]$ComponentManifest.ComponentId
    ModuleVersion = $ModuleVersion
    RuntimeAbiVersion = $ModuleRuntimeAbiVersion
    Rid = [string]$ComponentManifest.Rid
    EntryAssembly = [string]$ComponentManifest.EntryAssembly
    EntryType = [string]$ComponentManifest.EntryType
    RequiredAppVersion = $RequiredAppVersion
    Integrity = $ModuleIntegrity
    PackageVersions = $packageVersions
    Asset = [ordered]@{
        Name = "SmartBpModule.7z"
        Url = "https://github.com/PLFJY/neo-bpsys-wpf/releases/download/$escapedReleaseTag/SmartBpModule.7z"
        Size = $ModuleArchiveSize
        Sha256 = $ModuleArchiveHash
    }
}
$ModuleManifestJson = $ModuleManifest | ConvertTo-Json -Depth 8
if ([System.Text.Encoding]::UTF8.GetByteCount($ModuleManifestJson) -gt 8MB) {
    throw 'SmartBP release manifest exceeds the 8 MiB runtime limit.'
}
[System.IO.File]::WriteAllText($ModuleManifestPath, $ModuleManifestJson, (New-Object System.Text.UTF8Encoding($false)))
Write-SmartBpReleaseSignature -LiteralPath $ModuleManifestPath | Out-Null

$FullInstallerIss = Join-Path $RepoRoot "Installer\build_Installer_full.iss"
Invoke-External -FilePath $IsccPath -Arguments @(
    $FullInstallerIss,
    "/DSmartBpModuleVersion=$ModuleVersion",
    "/DSmartBpRuntimeAbiVersion=$ModuleRuntimeAbiVersion",
    "/DSmartBpModuleArchiveSize=$ModuleArchiveSize"
) -ErrorMessage "Full Inno Setup packaging failed"
$FullInstaller = Join-Path $RepoRoot "build\neo-bpsys-wpf_Installer_full.exe"
$FullHash = Join-Path $RepoRoot "build\neo-bpsys-wpf_Installer_full.exe.sha256"
if (-not (Test-Path -LiteralPath $FullInstaller)) {
    throw "Full installer missing: $FullInstaller"
}
Get-Sha256Hash -LiteralPath $FullInstaller | Set-Content -LiteralPath $FullHash -NoNewline

$ReleaseAssetsPath = Join-Path $RepoRoot 'build\ReleaseAssets.json'
$ReleaseAssetNames = @(
    'neo-bpsys-wpf_Installer.exe',
    'neo-bpsys-wpf_Installer.exe.sha256',
    'neo-bpsys-wpf_Installer_full.exe',
    'neo-bpsys-wpf_Installer_full.exe.sha256',
    'SmartBpModule.7z',
    'SmartBpModuleManifest.json',
    'SmartBpModuleManifest.json.sig'
)
$ReleaseAssetDigests = @(
    foreach ($assetName in $ReleaseAssetNames) {
        $assetPath = Join-Path $BuildRoot $assetName
        if (-not (Test-Path -LiteralPath $assetPath -PathType Leaf)) { throw "Required signed release asset missing: $assetName" }
        [ordered]@{ Name = $assetName; Size = (Get-Item -LiteralPath $assetPath).Length; Sha256 = Get-Sha256Hash -LiteralPath $assetPath }
    }
)
$SourceCommit = (& git rev-parse HEAD).Trim()
if ($LASTEXITCODE -ne 0 -or $SourceCommit -notmatch '^[0-9a-fA-F]{40}$') { throw 'Cannot resolve the full source commit for the release manifest.' }
$SmartBpInputFingerprint = & (Join-Path $RepoRoot 'tools\Get-SmartBpInputFingerprint.ps1') -RepositoryRoot $RepoRoot
if ($LASTEXITCODE -ne 0 -or $SmartBpInputFingerprint -notmatch '^[0-9a-fA-F]{64}$') { throw 'Cannot compute the SmartBP release input fingerprint.' }
$ReleaseAssetsManifest = [ordered]@{
    SchemaVersion = 1
    Tag = $ReleaseTag
    ProductVersion = $ReleaseTag
    SourceCommit = $SourceCommit.ToLowerInvariant()
    BuildMeta = $GitHash.ToLowerInvariant()
    ModuleVersion = $ModuleVersion
    RuntimeAbiVersion = $ModuleRuntimeAbiVersion
    SmartBpInputSha256 = $SmartBpInputFingerprint.ToLowerInvariant()
    Assets = $ReleaseAssetDigests
}
$ReleaseAssetsJson = $ReleaseAssetsManifest | ConvertTo-Json -Depth 8
if ([System.Text.Encoding]::UTF8.GetByteCount($ReleaseAssetsJson) -gt 8MB) { throw 'Signed release asset manifest exceeds the 8 MiB runtime limit.' }
[System.IO.File]::WriteAllText($ReleaseAssetsPath, $ReleaseAssetsJson, (New-Object System.Text.UTF8Encoding($false)))
Write-SmartBpReleaseSignature -LiteralPath $ReleaseAssetsPath | Out-Null
