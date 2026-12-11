[CmdletBinding()]
param(
    [ValidateSet('all', 'win-x64', 'linux-x64', 'osx-arm64')]
    [string] $RuntimeIdentifier = 'all',
    [string[]] $PrivateRoots = @(),
    [string] $OutputRoot,
    [string] $BuildEvidenceRoot,
    [switch] $SkipArchive
)

$ErrorActionPreference = 'Stop'

if ($SkipArchive -and ($RuntimeIdentifier -ne 'linux-x64' -or -not $PSBoundParameters.ContainsKey('OutputRoot'))) {
    throw 'SkipArchive requires linux-x64 and an explicit isolated OutputRoot.'
}

if ($RuntimeIdentifier -eq 'all') {
    foreach ($target in @('win-x64', 'linux-x64', 'osx-arm64')) {
        $arguments = @{} + $PSBoundParameters
        $arguments.RuntimeIdentifier = $target
        & $PSCommandPath @arguments
        if ($LASTEXITCODE -ne 0) {
            throw "Portable release build failed for $target with exit code $LASTEXITCODE."
        }
    }

    return
}

$repositoryRoot = Split-Path -Parent $PSScriptRoot
$projectDirectory = Join-Path (Join-Path $repositoryRoot 'Silksong Rando Logic Manager') 'Silksong Rando Logic Manager'
$projectFile = Join-Path $projectDirectory 'Silksong Rando Logic Manager.csproj'
$backupProject = Join-Path (Join-Path (Join-Path $repositoryRoot 'tools') 'DatabaseBackup') 'DatabaseBackup.csproj'
$tarballBuilderProject = Join-Path (Join-Path (Join-Path $repositoryRoot 'tools') 'LinuxTarballBuilder') 'LinuxTarballBuilder.csproj'
$sourceData = Join-Path $projectDirectory 'Storage'
$sourceScenes = Join-Path $sourceData 'scenes'
$sourceSceneSource = Join-Path $sourceData 'scene-source'
$sourceSceneOriginals = Join-Path $sourceData 'scene-originals'
$safePortableConfig = '{"Authentication":{"Mode":"bypass"},"Storage":{"DataRoot":"Storage"},"DocumentationPublishing":{"Enabled":false},"HttpHosting":{"ForwardingEnabled":false}}'
$resolvedPrivateRoots = @(
    foreach ($root in @((Join-Path $projectDirectory 'Config'), (Join-Path $projectDirectory 'Storage')) + $PrivateRoots) {
        if ([string]::IsNullOrWhiteSpace($root) -or $root.IndexOfAny([char[]]'*?;') -ge 0) {
            throw 'PrivateRoots requires literal directory paths, not empty entries, globs or semicolon lists.'
        }
        $candidate = if ([IO.Path]::IsPathRooted($root)) { $root } else { Join-Path $repositoryRoot $root }
        if (Test-Path -LiteralPath $candidate -PathType Leaf) { throw 'PrivateRoots entries must be directories, not files.' }
        [IO.Path]::GetFullPath($candidate).TrimEnd('\', '/')
    }
)
# Default Storage exclusion has explicit public scene asset reconstruction below.
# Operator-declared roots must never be reintroduced through that exception.
foreach ($declaredRoot in $PrivateRoots) {
    $root = [IO.Path]::GetFullPath($(if ([IO.Path]::IsPathRooted($declaredRoot)) { $declaredRoot } else { Join-Path $repositoryRoot $declaredRoot })).TrimEnd('\', '/')
    foreach ($asset in @($sourceScenes, $sourceSceneSource, $sourceSceneOriginals)) {
        $asset = [IO.Path]::GetFullPath($asset).TrimEnd('\', '/')
        if ($root.Equals($asset, [StringComparison]::OrdinalIgnoreCase) -or
            $asset.StartsWith($root + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or
            $root.StartsWith($asset + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
            throw 'PrivateRoots overlaps deliberately public Storage scene inputs; runtime settings are not changed.'
        }
    }
}
$privatePublishPaths = @(
    $projectRoots = @($repositoryRoot, $projectDirectory) + @(Get-ChildItem -LiteralPath $repositoryRoot -Directory -Filter 'SilksongRandoLogicManager.*' | ForEach-Object FullName)
    foreach ($root in $resolvedPrivateRoots) {
        foreach ($projectRoot in $projectRoots) {
            if ($root.StartsWith($projectRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
                $root.Substring($projectRoot.Length + 1)
            }
        }
    }
)
$sourceReadmeDirectory = Join-Path $repositoryRoot 'readme'
$sourceReadme = Join-Path $sourceReadmeDirectory 'README.md'
$sourceLogicGuide = Join-Path $sourceReadmeDirectory 'LOGIC.md'
$repositoryLicense = Join-Path $repositoryRoot 'LICENSE'
$developmentLicense = Join-Path (Split-Path -Parent $repositoryRoot) 'LICENSE'
$sourceLicense = if (Test-Path -LiteralPath $repositoryLicense -PathType Leaf) {
    $repositoryLicense
}
elseif (Test-Path -LiteralPath $developmentLicense -PathType Leaf) {
    $developmentLicense
}
else {
    throw "Required MIT license was not found. Expected either release-root '$repositoryLicense' or development-parent '$developmentLicense'."
}
function Resolve-IsolatedOutputRoot([string] $Path) {
    if ([string]::IsNullOrWhiteSpace($Path)) { throw 'Custom output/evidence roots must not be empty.' }
    $full = [IO.Path]::GetFullPath($(if ([IO.Path]::IsPathRooted($Path)) { $Path } else { Join-Path $repositoryRoot $Path })).TrimEnd('\', '/')
    # In development, documentation and policy alongside project/ are source too.
    # In the curated release checkout, repositoryRoot already is the source root.
    $sourceRoot = if ((Split-Path -Leaf $repositoryRoot) -eq 'project' -and (Test-Path -LiteralPath (Join-Path (Split-Path -Parent $repositoryRoot) 'AGENTS.md'))) { Split-Path -Parent $repositoryRoot } else { $repositoryRoot }
    foreach ($protected in @($sourceRoot) + $resolvedPrivateRoots) {
        $protected = [IO.Path]::GetFullPath($protected).TrimEnd('\', '/')
        if ($full.Equals($protected, [StringComparison]::OrdinalIgnoreCase) -or
            $full.StartsWith($protected + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or
            $protected.StartsWith($full + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
            throw 'Custom output/evidence roots must not overlap source or private state, including their ancestors.'
        }
    }
    for ($parent = $full; $parent; $parent = [IO.Path]::GetDirectoryName($parent)) {
        if (Test-Path -LiteralPath $parent) {
            $item = Get-Item -LiteralPath $parent -Force
            if (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw 'Custom output/evidence roots must use real directories, not files or reparse points.'
            }
        }
    }
    return $full
}
$releaseDirectory = if ($PSBoundParameters.ContainsKey('OutputRoot')) { Resolve-IsolatedOutputRoot $OutputRoot } else { Join-Path $repositoryRoot 'releases' }
# Both standalone packages and the container carry this self-contained runtime.
$publishProperties = @('-p:RuntimeFrameworkVersion=10.0.16') # CVE-2026-136568
if ($PSBoundParameters.ContainsKey('BuildEvidenceRoot')) {
    $evidenceDirectory = Resolve-IsolatedOutputRoot $BuildEvidenceRoot
    if ($evidenceDirectory.Equals($releaseDirectory, [StringComparison]::OrdinalIgnoreCase) -or
        $evidenceDirectory.StartsWith($releaseDirectory + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or
        $releaseDirectory.StartsWith($evidenceDirectory + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Output and build-evidence roots must be separate nonoverlapping directories.'
    }
    $runtimeEvidenceDirectory = Resolve-IsolatedOutputRoot (Join-Path $evidenceDirectory $RuntimeIdentifier)
    $publishProperties += "-p:LogicBuildEvidenceRoot=$runtimeEvidenceDirectory"
}
$packageRoot = Join-Path $releaseDirectory $RuntimeIdentifier
$applicationRoot = Join-Path $packageRoot 'Silksong Rando Logic Manager'
$archiveExtension = if ($RuntimeIdentifier -eq 'win-x64') { 'zip' } else { 'tar.gz' }
$releaseArchive = Join-Path $releaseDirectory "silksong-rando-logic-manager-$RuntimeIdentifier.$archiveExtension"
$temporaryArchiveDirectory = Join-Path ([System.IO.Path]::GetTempPath()) ("silksong-rando-portable-" + [Guid]::NewGuid().ToString('N'))
$temporaryArchive = Join-Path $temporaryArchiveDirectory "silksong-rando-logic-manager-$RuntimeIdentifier.$archiveExtension"

foreach ($requiredPath in @($projectFile, $backupProject, $tarballBuilderProject, $sourceScenes, $sourceSceneSource, $sourceReadme, $sourceLogicGuide, $sourceLicense)) {
    if (-not (Test-Path -LiteralPath $requiredPath)) {
        throw "Required portable-release source path was not found: $requiredPath"
    }
}

function Assert-PublishedClientHtml {
    param([Parameter(Mandatory = $true)][string] $ApplicationRoot)

    # Inspect the SDK's final document and native routes, not guessed physical
    # fingerprint names: aliases and negotiated compressed files are legitimate.
    $webRoot = [IO.Path]::GetFullPath((Join-Path $ApplicationRoot 'wwwroot')) + [IO.Path]::DirectorySeparatorChar
    $html = [IO.File]::ReadAllText((Join-Path $webRoot 'index.html'))
    if ($html -match '#\[' -or $html -match '\{fingerprint\}') {
        throw 'Published client index.html contains unresolved SDK asset placeholders.'
    }
    $manifest = Get-Content -LiteralPath (Join-Path $ApplicationRoot 'Silksong_Rando_Logic_Manager.staticwebassets.endpoints.json') -Raw | ConvertFrom-Json
    if ($manifest.ManifestType -cne 'Publish') { throw 'Expected the native Publish static asset endpoint manifest.' }
    $routes = @{}
    foreach ($endpoint in $manifest.Endpoints) {
        if (-not $routes.ContainsKey($endpoint.Route)) { $routes[$endpoint.Route] = @() }
        $routes[$endpoint.Route] += $endpoint
    }
    function Assert-StartupAsset([string] $Url, [string] $Integrity = '') {
        $url = [Net.WebUtility]::HtmlDecode($Url)
        if ([string]::IsNullOrWhiteSpace($url) -or $url -match '[#?\\]' -or $url.StartsWith('//') -or $url -match '^[a-zA-Z][a-zA-Z0-9+.-]*:') {
            throw "Invalid published startup asset URL: $url"
        }
        $route = $url -replace '^\./', '' -replace '^/', ''
        if (-not $routes.ContainsKey($route)) { throw "Published startup asset has no native endpoint: $url" }
        $endpoints = @($routes[$route])
        foreach ($endpoint in $endpoints) {
            $file = [IO.Path]::GetFullPath((Join-Path $webRoot $endpoint.AssetFile))
            if (-not $file.StartsWith($webRoot, [StringComparison]::OrdinalIgnoreCase) -or -not [IO.File]::Exists($file)) {
                throw "Published startup endpoint has no shipped asset: $url"
            }
            if ($Integrity) {
                $nativeIntegrity = @($endpoint.EndpointProperties | Where-Object Name -CEQ 'integrity' | ForEach-Object Value)
                if ($nativeIntegrity -cnotcontains $Integrity) { throw "Published startup integrity differs from native endpoint: $url" }
            }
        }
    }
    $scripts = @([regex]::Matches($html, '<script\b[^>]*\bsrc="([^"]+)"') | ForEach-Object { $_.Groups[1].Value })
    foreach ($entry in @('_framework/blazor.webassembly', 'logic-code/map-support', 'logic-code/editor', 'logic-code/requirement-catalogue', 'logic-code/map-navigation', 'logic-code/archipelago')) {
        if (@($scripts | Where-Object { $_ -cmatch ('^' + [regex]::Escape($entry) + '\.[^./#]+\.js$') }).Count -ne 1) {
            throw "Published startup entry is missing or not fingerprinted: $entry"
        }
    }
    foreach ($url in $scripts) { Assert-StartupAsset $url }
    $preloads = @([regex]::Matches($html, '<link\b[^>]*\brel="(?:preload|modulepreload)"[^>]*>'))
    if ($preloads.Count -eq 0) { throw 'Published startup preload metadata is missing.' }
    foreach ($link in $preloads) {
        $href = [regex]::Match($link.Value, '\bhref="([^"]+)"')
        if (-not $href.Success) { throw 'Published startup preload has no resolved href.' }
        Assert-StartupAsset $href.Groups[1].Value
    }
    $maps = [regex]::Matches($html, '<script\b[^>]*\btype="importmap"[^>]*>([\s\S]*?)</script>')
    if ($maps.Count -ne 1) { throw 'Published startup must have one generated import map.' }
    $map = $maps[0].Groups[1].Value | ConvertFrom-Json
    if (@($map.imports.PSObject.Properties).Count -eq 0 -or @($map.integrity.PSObject.Properties).Count -eq 0) {
        throw 'Published startup import map or integrity metadata is empty.'
    }
    foreach ($import in $map.imports.PSObject.Properties) { Assert-StartupAsset $import.Value }
    foreach ($integrity in $map.integrity.PSObject.Properties) { Assert-StartupAsset $integrity.Name $integrity.Value }
    Write-Host "Published client HTML validated: $($scripts.Count) scripts, $($preloads.Count) preloads, $(@($map.imports.PSObject.Properties).Count) imports."
}

function Test-SqliteDatabaseHeader {
    param([System.IO.FileInfo] $File)
    if ($File.Length -lt 16) { return $false }
    $stream = $File.OpenRead()
    try {
        $reader = [IO.BinaryReader]::new($stream)
        return [Text.Encoding]::ASCII.GetString($reader.ReadBytes(16)) -ceq "SQLite format 3`0"
    }
    finally { $stream.Dispose() }
}

function Assert-StagedPortableOutputSafe {
    param(
        [Parameter(Mandatory = $true)]
        [string] $StagedRoot,

        [Parameter(Mandatory = $true)]
        [string[]] $BuilderPathMarkers
    )

    Assert-PublishedClientHtml -ApplicationRoot (Join-Path $StagedRoot 'Silksong Rando Logic Manager')
    $expectedAuthenticationConfig = Join-Path $StagedRoot 'Silksong Rando Logic Manager/Config/appsettings.json'
    $configFiles = @(Get-ChildItem -LiteralPath (Split-Path $expectedAuthenticationConfig) -Recurse -File -Force)
    if ($configFiles.Count -ne 1 -or $configFiles[0].FullName -ine $expectedAuthenticationConfig -or
        [System.IO.File]::ReadAllText($configFiles[0].FullName) -cne $safePortableConfig) {
        throw 'Portable output must contain only the generated safe bypass configuration.'
    }
    foreach ($entry in Get-ChildItem -LiteralPath $StagedRoot -Recurse -Force) {
        if (($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw 'Portable output must not contain symbolic links or junctions.'
        }
        if ($entry.Name -ieq 'authentication.json' -or $entry.Name -ilike 'accounts.db*' -or
            ($entry.PSIsContainer -and $entry.Name -in @('authentication', 'history', 'logs', 'backups', 'scene-image-staging'))) {
            throw "Private authentication state must never enter a portable artifact: $($entry.FullName)"
        }
        if (-not $entry.PSIsContainer -and ($entry.Name -ilike 'silksong-rando-logic.db*' -or
            $entry.Name -match '(?i)\.(db|sqlite3?)(?:-(wal|shm|journal))?$' -or (Test-SqliteDatabaseHeader $entry))) {
            throw 'SQLite databases and sidecars must never enter a portable artifact.'
        }
    }
    $pdbFiles = @(
        Get-ChildItem -LiteralPath $StagedRoot -Recurse -File -Force |
            Where-Object { $_.Extension.Equals('.pdb', [System.StringComparison]::OrdinalIgnoreCase) }
    )
    if ($pdbFiles.Count -ne 0) {
        throw "Staged portable output contains a prohibited PDB: $($pdbFiles[0].FullName)"
    }

    $pathVariants = @(
        $BuilderPathMarkers |
            Where-Object { -not [string]::IsNullOrWhiteSpace($_) } |
            ForEach-Object {
                $_
                $_.Replace('\', '/')
                $_.Replace('/', '\')
            } |
            Select-Object -Unique
    )
    $decodings = @(
        [pscustomobject]@{ Encoding = [System.Text.Encoding]::UTF8; Offset = 0 },
        [pscustomobject]@{ Encoding = [System.Text.Encoding]::ASCII; Offset = 0 },
        [pscustomobject]@{ Encoding = [System.Text.Encoding]::Unicode; Offset = 0 },
        [pscustomobject]@{ Encoding = [System.Text.Encoding]::Unicode; Offset = 1 },
        [pscustomobject]@{ Encoding = [System.Text.Encoding]::BigEndianUnicode; Offset = 0 },
        [pscustomobject]@{ Encoding = [System.Text.Encoding]::BigEndianUnicode; Offset = 1 }
    )
    $managedFiles = @(
        Get-ChildItem -LiteralPath $StagedRoot -Recurse -File -Force |
            Where-Object {
                $_.Extension.Equals('.dll', [System.StringComparison]::OrdinalIgnoreCase) -or
                $_.Extension.Equals('.exe', [System.StringComparison]::OrdinalIgnoreCase)
            }
    )

    foreach ($managedFile in $managedFiles) {
        $bytes = [System.IO.File]::ReadAllBytes($managedFile.FullName)
        foreach ($decoding in $decodings) {
            $encoding = $decoding.Encoding
            $offset = $decoding.Offset
            if ($bytes.Length -le $offset) {
                continue
            }

            $decoded = $encoding.GetString($bytes, $offset, $bytes.Length - $offset)
            foreach ($pathVariant in $pathVariants) {
                if ($decoded.IndexOf($pathVariant, [System.StringComparison]::OrdinalIgnoreCase) -ge 0) {
                    throw "Staged managed executable contains a builder-specific path in '$($managedFile.FullName)'."
                }
            }
        }
    }
}

try {
    if (Test-Path -LiteralPath $packageRoot) {
        if ($PSBoundParameters.ContainsKey('OutputRoot')) {
            # Never traverse an existing redirected stage while replacing isolated
            # output. Check children before descent; Get-ChildItem -Recurse alone
            # must not decide whether following a junction is safe on this host.
            $pending = [Collections.Generic.Stack[string]]::new()
            $pending.Push($packageRoot)
            while ($pending.Count) {
                $entry = Get-Item -LiteralPath $pending.Pop() -Force
                if (($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Isolated package stage must not contain reparse points.' }
                if ($entry.PSIsContainer) {
                    foreach ($child in Get-ChildItem -LiteralPath $entry.FullName -Force) { $pending.Push($child.FullName) }
                }
            }
        }
        Remove-Item -LiteralPath $packageRoot -Recurse -Force
    }

    New-Item -ItemType Directory -Path $packageRoot -Force | Out-Null
    # Escape the MSBuild property-list separator for the dotnet command-line parser.
    $privateRootsProperty = $resolvedPrivateRoots -join '%3B'
    & dotnet publish $projectFile --configuration Release --runtime $RuntimeIdentifier --self-contained true --output $applicationRoot "-p:LogicManagerPrivateRoots=$privateRootsProperty" '-p:LogicManagerSanitizedPortable=true' @publishProperties
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE."
    }
    foreach ($relative in $privatePublishPaths) {
        if (Test-Path -LiteralPath (Join-Path $applicationRoot $relative)) {
            throw "Declared private directory entered published output: $relative"
        }
    }

    # Discard legacy runtime content copied by SDK items, then insert only the
    # approved scene assets. Never copy Config or the whole Storage root.
    $legacyData = Join-Path $applicationRoot 'data'
    if (Test-Path -LiteralPath $legacyData) { Remove-Item -LiteralPath $legacyData -Recurse -Force }
    $packageData = Join-Path $applicationRoot 'Storage'
    if (Test-Path -LiteralPath $packageData) {
        Remove-Item -LiteralPath $packageData -Recurse -Force
    }

    New-Item -ItemType Directory -Path $packageData -Force | Out-Null
    $packageConfig = Join-Path $applicationRoot 'Config'
    New-Item -ItemType Directory -Path $packageConfig -Force | Out-Null
    [System.IO.File]::WriteAllText((Join-Path $packageConfig 'appsettings.json'), $safePortableConfig, [System.Text.UTF8Encoding]::new($false))
    foreach ($directory in @('scenes', 'scene-originals', 'scene-source/tiles')) {
        New-Item -ItemType Directory -Path (Join-Path $packageData $directory) -Force | Out-Null
    }
    # The existing public image stores, not arbitrary runtime files or the source master.
    $publicAssetRoots = @($sourceScenes, $sourceSceneSource) + @($sourceSceneOriginals | Where-Object { Test-Path -LiteralPath $_ -PathType Container })
    foreach ($file in Get-ChildItem -LiteralPath $publicAssetRoots -File -Recurse -Force -ErrorAction Stop) {
        $relative = $file.FullName.Substring($sourceData.Length + 1).Replace('\', '/')
        if ($relative -notmatch '^(?:scenes/[0-9a-f-]{36}\.webp|scene-originals/[0-9a-f-]{36}\.image|scene-source/(?:preview\.webp|build\.json|tiles/(?:[0-9]+-[0-9]+\.webp|ATTRIBUTION\.md)))$') { continue }
        if (($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'Public portable asset must not be a reparse point.' }
        Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $packageData $relative)
    }
    New-Item -ItemType File -Path (Join-Path $applicationRoot 'portable-release.marker') -Force | Out-Null

    if (Test-Path -LiteralPath (Join-Path $packageData 'Publishing')) {
        throw 'Private publishing workspace/configuration must never enter a portable artifact.'
    }
    if (Test-Path -LiteralPath (Join-Path $packageData 'history')) {
        throw 'Private record history must never enter a portable artifact.'
    }

    Copy-Item -LiteralPath $sourceReadme -Destination (Join-Path $packageRoot 'README.md')
    Copy-Item -LiteralPath (Join-Path (Split-Path $sourceReadme) 'AUTHENTICATION.md') -Destination (Join-Path $packageRoot 'AUTHENTICATION.md')
    Copy-Item -LiteralPath $sourceLogicGuide -Destination (Join-Path $packageRoot 'LOGIC.md')
    Copy-Item -LiteralPath $sourceLicense -Destination (Join-Path $packageRoot 'LICENSE')

    $userProfile = [Environment]::GetFolderPath([Environment+SpecialFolder]::UserProfile)
    $repositoryParent = Split-Path -Parent $repositoryRoot
    $workspaceRoot = if ((Split-Path -Leaf $repositoryRoot) -eq 'project' -and (Split-Path -Leaf $repositoryParent) -eq 'logic-manager') {
        Split-Path -Parent $repositoryParent
    }
    else {
        $repositoryParent
    }
    $builderPathMarkers = @($userProfile, $repositoryRoot, $workspaceRoot)

    if ($RuntimeIdentifier -eq 'win-x64') {
        [System.IO.File]::WriteAllLines(
            (Join-Path $packageRoot 'Launch Silksong Rando Logic Manager.cmd'),
            @('@echo off', 'pushd "%~dp0Silksong Rando Logic Manager"', 'start "" "Silksong_Rando_Logic_Manager.exe"', 'popd'),
            [System.Text.UTF8Encoding]::new($false))

        Assert-StagedPortableOutputSafe -StagedRoot $packageRoot -BuilderPathMarkers $builderPathMarkers
        New-Item -ItemType Directory -Path $temporaryArchiveDirectory -Force | Out-Null
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [System.IO.Compression.ZipFile]::CreateFromDirectory($packageRoot, $temporaryArchive)
    }
    else {
        $linuxHost = Join-Path $applicationRoot 'Silksong_Rando_Logic_Manager'
        $linuxLauncher = Join-Path $packageRoot 'Launch Silksong Rando Logic Manager.sh'
        [System.IO.File]::WriteAllText(
            $linuxLauncher,
            (@('#!/usr/bin/env sh', 'set -eu', 'script_directory=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)', 'cd "$script_directory/Silksong Rando Logic Manager"', 'exec ./Silksong_Rando_Logic_Manager "$@"') -join "`n"),
            [System.Text.UTF8Encoding]::new($false))
        Assert-StagedPortableOutputSafe -StagedRoot $packageRoot -BuilderPathMarkers $builderPathMarkers
        if ($SkipArchive) {
            # Keep LinuxTarballBuilder's input checks when no archive is needed.
            if (-not [IO.Directory]::Exists($packageRoot)) {
                throw "Package root was not found: $packageRoot"
            }
            foreach ($executable in @($linuxHost, $linuxLauncher)) {
                if (-not [IO.File]::Exists($executable)) {
                    throw "Required staged executable was not found: $executable"
                }
            }
        }
        else {
            New-Item -ItemType Directory -Path $temporaryArchiveDirectory -Force | Out-Null
            & dotnet run --project $tarballBuilderProject --configuration Release -- $packageRoot $temporaryArchive $linuxHost $linuxLauncher
            if ($LASTEXITCODE -ne 0) {
                throw "Linux tarball creation failed with exit code $LASTEXITCODE."
            }
        }
    }
    if (-not $SkipArchive) {
        Move-Item -LiteralPath $temporaryArchive -Destination $releaseArchive -Force
    }

    Write-Host "Portable release folder created: $packageRoot"
    if (-not $SkipArchive) {
        Write-Host "Portable release archive created: $releaseArchive"
    }
}
finally {
    if (Test-Path -LiteralPath $temporaryArchiveDirectory) {
        Remove-Item -LiteralPath $temporaryArchiveDirectory -Recurse -Force
    }
}
