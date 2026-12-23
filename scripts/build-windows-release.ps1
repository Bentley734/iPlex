<#
.SYNOPSIS
Build and verify the Windows release using the source's common release version.
.EXAMPLE
powershell.exe -NoProfile -File scripts\build-windows-release.ps1
.EXAMPLE
powershell.exe -NoProfile -File build-tools\scripts\build-windows-release.ps1 -SourceRoot source
#>
param([string] $SourceRoot = '')

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($PSVersionTable.PSEdition -ne 'Desktop') { throw 'Run with Windows PowerShell 5.1 (powershell.exe).' }
if ([string]::IsNullOrWhiteSpace($SourceRoot)) { $SourceRoot = Join-Path $PSScriptRoot '..' }
$sourceRoot = [IO.Path]::GetFullPath($SourceRoot)
$dist = Join-Path $sourceRoot 'dist'
$upstream = Join-Path $sourceRoot 'build\upstream\iPlex.Windows.zip'
$expectedUpstreamHash = 'ae8848a6edec3431f778fe378bca100ff5c46a3c6992a703c9a113c88a48a852'
$maxPackage = 128 * 1024 * 1024

# No external DTD resolution is needed to read the checked-in plist.
$plist = [Xml.XmlDocument]::new()
$plist.XmlResolver = $null
$plist.Load((Join-Path $sourceRoot 'Info.plist'))
$version = $plist.SelectSingleNode('/plist/dict/key[text()="CFBundleShortVersionString"]/following-sibling::*[1]').InnerText
$build = $plist.SelectSingleNode('/plist/dict/key[text()="CFBundleVersion"]/following-sibling::*[1]').InnerText
if ($version -notmatch '^[0-9]+\.[0-9]+\.[0-9]+$' -or $build -notmatch '^[0-9]+$') { throw 'Invalid source release version/build.' }
$expectedVersion = [Version] ($version + '.0')

if (!(Test-Path -LiteralPath $upstream -PathType Leaf)) {
    $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($upstream))
    $download = $upstream + '.download'
    & curl.exe --fail --location --retry 3 --retry-delay 2 --connect-timeout 30 --max-time 300 `
        --output $download 'https://github.com/Bentley734/iPlex/releases/download/v0.1.57/iPlex.Windows.zip'
    if ($LASTEXITCODE -ne 0) { throw ('Downloading the fixed playback runtime release failed: ' + $LASTEXITCODE) }
    if ((Get-FileHash -LiteralPath $download -Algorithm SHA256).Hash.ToLowerInvariant() -ne $expectedUpstreamHash) {
        throw 'Downloaded playback runtime release did not match its pinned SHA-256 checksum.'
    }
    Move-Item -LiteralPath $download -Destination $upstream
}

& (Join-Path $sourceRoot 'Windows\build-from-release.ps1') -UpstreamArchive $upstream -OutputDirectory $dist
if ($LASTEXITCODE -ne 0) { throw ('Windows application build failed: ' + $LASTEXITCODE) }
$exe = Join-Path $dist 'iPlex.exe'
$package = Join-Path $dist 'iPlex.Windows.zip'
& powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $sourceRoot 'Windows\Tests\run-pin-checks.ps1') -AppPath $exe
if ($LASTEXITCODE -ne 0) { throw ('Windows PIN checks failed: ' + $LASTEXITCODE) }

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
function File-Hash([string] $path) { return (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant() }
function Stream-Hash($stream) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '').ToLowerInvariant() }
    finally { $sha.Dispose() }
}
function Entry-Hash($entry) {
    $stream = $entry.Open()
    try { return Stream-Hash $stream } finally { $stream.Dispose() }
}

$identity = [Reflection.AssemblyName]::GetAssemblyName($exe)
if ($identity.Name -ne 'iPlex' -or $identity.Version -ne $expectedVersion -or
    [Diagnostics.FileVersionInfo]::GetVersionInfo($exe).FileVersion -ne $expectedVersion.ToString()) {
    throw ('Windows executable identity/version does not match Info.plist: ' + $version)
}
foreach ($file in @($exe, $package)) {
    $length = (Get-Item -LiteralPath $file).Length
    if ($length -lt 1 -or $length -gt $maxPackage) { throw ('Windows updater size limit exceeded: ' + $file) }
}
$exeHash = File-Hash $exe
$packageHash = File-Hash $package
$provenance = Get-Content -LiteralPath (Join-Path $dist 'build-provenance.json') -Raw | ConvertFrom-Json
if ($provenance.application_version -ne $expectedVersion.ToString() -or $provenance.built_exe_sha256 -ne $exeHash -or
    $provenance.built_zip_sha256 -ne $packageHash -or $provenance.upstream_archive_sha256 -ne $expectedUpstreamHash) {
    throw 'Windows build provenance differs from the built files.'
}
foreach ($inputFile in $provenance.source_files_sha256.PSObject.Properties) {
    if ((File-Hash (Join-Path $sourceRoot $inputFile.Name)) -ne $inputFile.Value) {
        throw ('A source input changed after building: ' + $inputFile.Name)
    }
}

$assembly = [Reflection.Assembly]::ReflectionOnlyLoadFrom($exe)
$upstreamAssembly = [Reflection.Assembly]::ReflectionOnlyLoadFrom((Join-Path $sourceRoot 'build\release-windows\iPlex.upstream.exe'))
$resourceNames = @($assembly.GetManifestResourceNames() | Sort-Object)
$expectedResourceNames = @($provenance.embedded_resources_sha256.PSObject.Properties.Name | Sort-Object)
if (Compare-Object $resourceNames $expectedResourceNames) { throw 'Embedded resource names differ from provenance.' }
$audioPlugins = @('Desktop.AudioCodec-x86.zip', 'Desktop.AudioCodec-x64.zip', 'Desktop.AudioCodec-arm64.zip')
$animeResource = 'IStream.AnimeSources.json'
if (Compare-Object $resourceNames (@($upstreamAssembly.GetManifestResourceNames()) + $audioPlugins + $animeResource)) { throw 'An embedded resource is missing or unexpected.' }
$vlcPackage = Join-Path $sourceRoot 'build\upstream\VideoLAN.LibVLC.Windows.3.0.24.nupkg'
if ((File-Hash $vlcPackage) -ne $provenance.audio_plugin_package_sha256) { throw 'VideoLAN package changed during the build.' }
$runtimeCount = 0
$applicationResources = @('Desktop.site.zip', 'Desktop.ToolDrive.site.zip', 'Desktop.ToolDrive.catalog.json', $animeResource)
foreach ($resource in $provenance.embedded_resources_sha256.PSObject.Properties) {
    $stream = $assembly.GetManifestResourceStream($resource.Name)
    try { $hash = Stream-Hash $stream } finally { $stream.Dispose() }
    if ($hash -ne $resource.Value) { throw ('Embedded resource differs from provenance: ' + $resource.Name) }
    if ($applicationResources -contains $resource.Name) { continue }
    if ($audioPlugins -contains $resource.Name) {
        $arch = $resource.Name.Split('-')[1].Split('.')[0]
        $vendor = [IO.Compression.ZipFile]::OpenRead($vlcPackage)
        $plugins = [IO.Compression.ZipArchive]::new($assembly.GetManifestResourceStream($resource.Name), [IO.Compression.ZipArchiveMode]::Read)
        try {
            if ($plugins.Entries.Count -ne 2) { throw 'Unexpected number of AudioCodec plugins.' }
            foreach ($name in 'transcode', 'smem') {
                $path = "plugins/stream_out/libstream_out_$($name)_plugin.dll"
                if ((Entry-Hash $plugins.GetEntry($path)) -ne (Entry-Hash $vendor.GetEntry("build/$arch/$path"))) {
                    throw "Audio plugin differs from the pinned VideoLAN build: $arch/$name"
                }
            }
        } finally { $plugins.Dispose(); $vendor.Dispose() }
        continue
    }
    $stream = $upstreamAssembly.GetManifestResourceStream($resource.Name)
    try { $upstreamResourceHash = Stream-Hash $stream } finally { $stream.Dispose() }
    if ($hash -ne $upstreamResourceHash) { throw ('Playback runtime changed from the pinned release: ' + $resource.Name) }
    $runtimeCount++
}
if ($runtimeCount -ne 13) { throw 'Unexpected number of pinned vendor playback resources.' }

$webFiles = @(Get-ChildItem -LiteralPath (Join-Path $sourceRoot 'Windows\Web') -File |
    Where-Object { $_.Extension.ToLowerInvariant() -in '.js', '.html', '.css' })
$mainAssets = [ordered]@{}
foreach ($name in @('prismatic-note-dark.png', 'wordmark.png', 'music-wordmarks.png')) {
    $mainAssets[$name] = Join-Path $sourceRoot ('Assets\' + $name)
}
foreach ($file in Get-ChildItem -LiteralPath (Join-Path $sourceRoot 'Assets\HeaderMarks') -Filter '*.png' -File) {
    $mainAssets['HeaderMarks/' + $file.Name] = $file.FullName
}
foreach ($file in Get-ChildItem -LiteralPath (Join-Path $sourceRoot 'Assets\GlassBackgrounds') -Filter '*.jpg' -File) {
    $mainAssets['GlassBackgrounds/' + $file.Name] = $file.FullName
}
$siteStream = $assembly.GetManifestResourceStream('Desktop.site.zip')
try {
    $site = [IO.Compression.ZipArchive]::new($siteStream, [IO.Compression.ZipArchiveMode]::Read)
    try {
        foreach ($file in $webFiles) {
            $entries = @($site.Entries | Where-Object { $_.FullName -eq $file.Name })
            if ($entries.Count -ne 1 -or (Entry-Hash $entries[0]) -ne (File-Hash $file.FullName)) {
                throw ('Embedded Web source differs from the checkout: ' + $file.Name)
            }
        }
        foreach ($asset in $mainAssets.GetEnumerator()) {
            $entries = @($site.Entries | Where-Object { $_.FullName -eq $asset.Key })
            if ($entries.Count -ne 1 -or (Entry-Hash $entries[0]) -ne (File-Hash $asset.Value)) {
                throw ('Embedded app artwork differs from the checkout: ' + $asset.Key)
            }
        }
        $expectedEntries = @($webFiles | ForEach-Object { $_.Name }) + @($mainAssets.Keys) + @('prismatic-note-dark.ico')
        if (Compare-Object @($site.Entries | ForEach-Object { $_.FullName } | Sort-Object) @($expectedEntries | Sort-Object)) {
            throw 'Unexpected or stale main Web archive entries.'
        }
        $icons = @($site.Entries | Where-Object { $_.FullName.EndsWith('.ico', [StringComparison]::OrdinalIgnoreCase) })
        if ($icons.Count -ne 1 -or $icons[0].FullName -ne 'prismatic-note-dark.ico') { throw 'The embedded app must contain only its fixed dark icon.' }
        if ((Entry-Hash $icons[0]) -ne (File-Hash (Join-Path $sourceRoot 'build\release-windows\prismatic-note-dark.ico'))) { throw 'Embedded dark icon differs from the generated icon.' }
        $darkPng = $site.GetEntry('prismatic-note-dark.png')
        if (!$darkPng -or (Entry-Hash $darkPng) -ne (File-Hash (Join-Path $sourceRoot 'Assets\prismatic-note-dark.png'))) { throw 'Embedded welcome icon differs from the fixed dark artwork.' }
        if ($site.GetEntry('prismatic-note.png')) { throw 'The old light welcome icon is still embedded.' }
    } finally { $site.Dispose() }
} finally { $siteStream.Dispose() }

$toolDriveRoot = Join-Path $sourceRoot 'ToolDrive\Windows\Resources'
$toolDriveFiles = @(Get-ChildItem -LiteralPath $toolDriveRoot -File -Recurse)
$expectedIndex = Join-Path $sourceRoot 'build\release-windows\ToolDrive.expected.index.html'
Copy-Item -LiteralPath (Join-Path $toolDriveRoot 'index.html') -Destination $expectedIndex -Force
& python.exe (Join-Path $sourceRoot 'ToolDrive\Desktop\integrate.py') $expectedIndex
if ($LASTEXITCODE -ne 0) { throw ('Verifying current Tool Drive integration failed: ' + $LASTEXITCODE) }
$stream = $assembly.GetManifestResourceStream('Desktop.ToolDrive.site.zip')
try {
    $toolDrive = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Read)
    try {
        $expectedEntries = @()
        foreach ($file in $toolDriveFiles) {
            $name = $file.FullName.Substring($toolDriveRoot.Length + 1).Replace('\', '/')
            $expectedEntries += $name
            $entries = @($toolDrive.Entries | Where-Object { $_.FullName -eq $name })
            $inputPath = if ($name -eq 'index.html') { $expectedIndex } else { $file.FullName }
            if ($entries.Count -ne 1 -or (Entry-Hash $entries[0]) -ne (File-Hash $inputPath)) {
                throw ('Embedded Tool Drive source differs from the checkout: ' + $name)
            }
        }
        if (Compare-Object @($toolDrive.Entries | ForEach-Object { $_.FullName } | Sort-Object) @($expectedEntries | Sort-Object)) {
            throw 'Unexpected or stale Tool Drive archive entries.'
        }
    } finally { $toolDrive.Dispose() }
} finally { $stream.Dispose() }
$stream = $assembly.GetManifestResourceStream('Desktop.ToolDrive.catalog.json')
try { $catalogHash = Stream-Hash $stream } finally { $stream.Dispose() }
if ($catalogHash -ne (File-Hash (Join-Path $toolDriveRoot 'catalog.json'))) { throw 'Embedded Tool Drive catalog differs from the checkout.' }

$stream = $assembly.GetManifestResourceStream($animeResource)
try { $animeHash = Stream-Hash $stream } finally { $stream.Dispose() }
if ($animeHash -ne (File-Hash (Join-Path $sourceRoot 'Windows\IStream\AnimeSources.json'))) {
    throw 'Embedded iStream anime sources differ from the checkout.'
}

$zip = [IO.Compression.ZipFile]::OpenRead($package)
try {
    $executables = @($zip.Entries | Where-Object { $_.FullName -eq 'iPlex.exe' })
    if ($executables.Count -ne 1 -or (Entry-Hash $executables[0]) -ne $exeHash) { throw 'Packaged root executable differs from the built application.' }
    $icons = @($zip.Entries | Where-Object { $_.FullName.EndsWith('.ico', [StringComparison]::OrdinalIgnoreCase) })
    if ($icons.Count -ne 1 -or $icons[0].FullName -ne 'Icons/Prismatic Note Dark.ico') { throw 'Distribution must contain only the fixed dark app icon.' }
    if ((Entry-Hash $icons[0]) -ne (File-Hash (Join-Path $sourceRoot 'build\release-windows\prismatic-note-dark.ico'))) { throw 'Distribution dark icon differs from the built icon.' }
    $original = [IO.Compression.ZipFile]::OpenRead($upstream)
    try {
        $notices = @($original.Entries | Where-Object { $_.FullName -ne 'iPlex.exe' -and !$_.FullName.StartsWith('Icons/', [StringComparison]::OrdinalIgnoreCase) })
        $expectedEntries = @('iPlex.exe', 'Icons/Prismatic Note Dark.ico') + @($notices | ForEach-Object { $_.FullName })
        if (Compare-Object @($zip.Entries | ForEach-Object { $_.FullName } | Sort-Object) @($expectedEntries | Sort-Object)) { throw 'Unexpected distribution archive entries.' }
        foreach ($notice in $notices) {
            if ((Entry-Hash $notice) -ne (Entry-Hash ($zip.GetEntry($notice.FullName)))) { throw ('A required third-party notice changed: ' + $notice.FullName) }
        }
    } finally { $original.Dispose() }
} finally { $zip.Dispose() }

$validation = [ordered] @{
    platform = 'Windows'
    version = $version
    build = $build
    source_commit = $provenance.source_commit
    application_version = $identity.Version.ToString()
    artifact = 'iPlex.Windows.zip'
    artifact_sha256 = $packageHash
    artifact_bytes = (Get-Item -LiteralPath $package).Length
    executable_sha256 = $exeHash
    preserved_runtime_resources = $runtimeCount
    verified_audio_plugin_archives = $audioPlugins.Count
    embedded_web_files_verified = $webFiles.Count
    embedded_artwork_files_verified = $mainAssets.Count
    tool_drive_source_files_verified = $toolDriveFiles.Count
    istream_anime_sources_sha256 = $animeHash
    application_resources_rebuilt = $applicationResources
    icon = 'Prismatic Note Dark'
    pin_checks = 'passed'
    source_inputs_verified = $true
    updater_size_limits_verified = $true
    validated_at_utc = [DateTime]::UtcNow.ToString('o')
}
$validation | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $dist 'iPlex.Windows.validation.json') -Encoding UTF8
($packageHash + '  iPlex.Windows.zip') | Set-Content -LiteralPath (Join-Path $dist 'iPlex.Windows.sha256') -Encoding ASCII
$validation | ConvertTo-Json -Depth 5
