<#
.SYNOPSIS
Build iPlex on Windows with verified, unchanged playback runtimes from v0.1.57.
.DESCRIPTION
Run in Windows PowerShell 5.1 with Python 3 on PATH. Download the official v0.1.57 iPlex.Windows.zip
release separately, then pass its path with -UpstreamArchive. Its pinned SHA-256
is checked before any resource is reused. Application code and Web files always
come from the current checkout; the fixed dark app icon comes from Assets.
The matching PCM plugins come from the pinned VideoLAN package. For an offline
build put VideoLAN.LibVLC.Windows.3.0.24.nupkg in build\upstream.
.EXAMPLE
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Windows\build-from-release.ps1 -UpstreamArchive .\build\upstream\iPlex.Windows.zip
#>
param(
    [string] $UpstreamArchive = '',
    [string] $OutputDirectory = '',
    [switch] $PrepareOnly
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($PSVersionTable.PSEdition -ne 'Desktop') {
    throw 'Run this script with Windows PowerShell 5.1 (powershell.exe), which supports reflection-only .NET Framework resource loading.'
}

$sourceRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if ([string]::IsNullOrWhiteSpace($UpstreamArchive)) { $UpstreamArchive = Join-Path $sourceRoot 'build\upstream\iPlex.Windows.zip' }
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) { $OutputDirectory = Join-Path $sourceRoot 'dist' }
$releasePath = [IO.Path]::GetFullPath($UpstreamArchive)
$dist = [IO.Path]::GetFullPath($OutputDirectory)
$expectedReleaseSha256 = 'ae8848a6edec3431f778fe378bca100ff5c46a3c6992a703c9a113c88a48a852'
$releaseSha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $releasePath).Hash.ToLowerInvariant()
if ($releaseSha256 -ne $expectedReleaseSha256) { throw 'The upstream iPlex v0.1.57 archive did not match the pinned SHA-256 checksum.' }

$stage = Join-Path $sourceRoot 'build\release-windows'
$resources = Join-Path $stage 'resources'
$null = [IO.Directory]::CreateDirectory($resources)
$null = [IO.Directory]::CreateDirectory($dist)
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
Add-Type -AssemblyName System.Drawing

function Copy-ZipEntryToFile($entry, [string] $path) {
    if ($null -eq $entry) { throw ('Missing upstream archive entry for ' + $path) }
    $inputStream = $entry.Open()
    try {
        $outputStream = [IO.File]::Create($path)
        try { $inputStream.CopyTo($outputStream) } finally { $outputStream.Dispose() }
    } finally { $inputStream.Dispose() }
}

function Copy-ZipEntry($entry, $destination) {
    $newEntry = $destination.CreateEntry($entry.FullName, [IO.Compression.CompressionLevel]::Optimal)
    $newEntry.LastWriteTime = $entry.LastWriteTime
    $inputStream = $entry.Open()
    try {
        $outputStream = $newEntry.Open()
        try { $inputStream.CopyTo($outputStream) } finally { $outputStream.Dispose() }
    } finally { $inputStream.Dispose() }
}

function New-AppIcon([string] $pngPath, [string] $iconPath) {
    $image = [Drawing.Image]::FromFile($pngPath)
    try {
        $sizes = @(16, 32, 48, 64, 128, 256)
        $parts = [Collections.Generic.List[byte[]]]::new()
        foreach ($size in $sizes) {
            $bitmap = [Drawing.Bitmap]::new($size, $size, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
            try {
                $graphics = [Drawing.Graphics]::FromImage($bitmap)
                try {
                    $graphics.CompositingMode = [Drawing.Drawing2D.CompositingMode]::SourceCopy
                    $graphics.CompositingQuality = [Drawing.Drawing2D.CompositingQuality]::HighQuality
                    $graphics.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
                    $graphics.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::HighQuality
                    $graphics.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::HighQuality
                    $graphics.Clear([Drawing.Color]::Transparent)
                    $graphics.DrawImage($image, [Drawing.Rectangle]::new(0, 0, $size, $size))
                } finally { $graphics.Dispose() }
                $pngStream = [IO.MemoryStream]::new()
                try {
                    $bitmap.Save($pngStream, [Drawing.Imaging.ImageFormat]::Png)
                    $parts.Add($pngStream.ToArray())
                } finally { $pngStream.Dispose() }
            } finally { $bitmap.Dispose() }
        }
        $iconStream = [IO.File]::Create($iconPath)
        try {
            $writer = [IO.BinaryWriter]::new($iconStream)
            try {
                $writer.Write([uint16] 0)
                $writer.Write([uint16] 1)
                $writer.Write([uint16] $sizes.Count)
                $offset = 6 + $sizes.Count * 16
                for ($index = 0; $index -lt $sizes.Count; $index++) {
                    $dimension = if ($sizes[$index] -eq 256) { 0 } else { $sizes[$index] }
                    $writer.Write([byte] $dimension)
                    $writer.Write([byte] $dimension)
                    $writer.Write([byte] 0)
                    $writer.Write([byte] 0)
                    $writer.Write([uint16] 1)
                    $writer.Write([uint16] 32)
                    $writer.Write([uint32] $parts[$index].Length)
                    $writer.Write([uint32] $offset)
                    $offset += $parts[$index].Length
                }
                foreach ($part in $parts) { $writer.Write($part) }
            } finally { $writer.Dispose() }
        } finally { $iconStream.Dispose() }
    } finally { $image.Dispose() }
}

$upstreamExe = Join-Path $stage 'iPlex.upstream.exe'
$release = [IO.Compression.ZipFile]::OpenRead($releasePath)
try { Copy-ZipEntryToFile $release.GetEntry('iPlex.exe') $upstreamExe }
finally { $release.Dispose() }

# Reflection-only loading reads resources without running upstream app code.
$assembly = [Reflection.Assembly]::ReflectionOnlyLoadFrom($upstreamExe)
$resourceNames = @($assembly.GetManifestResourceNames() | Sort-Object)
if ($resourceNames -notcontains 'Desktop.site.zip') { throw 'The upstream application does not contain the expected Web UI archive.' }
foreach ($resourceName in $resourceNames) {
    if ($resourceName -notmatch '^Desktop\.[A-Za-z0-9_.-]+$') { throw ('Unexpected resource name: ' + $resourceName) }
    $inputStream = $assembly.GetManifestResourceStream($resourceName)
    try {
        $outputStream = [IO.File]::Create((Join-Path $resources $resourceName))
        try { $inputStream.CopyTo($outputStream) } finally { $outputStream.Dispose() }
    } finally { $inputStream.Dispose() }
}

$codecBuilder = Join-Path $PSScriptRoot 'build.py'
& python.exe -B $codecBuilder --audio-codecs $resources
if ($LASTEXITCODE -ne 0) { throw 'Packaging the pinned VideoLAN audio plugins failed.' }
$resourceNames += @('Desktop.AudioCodec-x86.zip', 'Desktop.AudioCodec-x64.zip', 'Desktop.AudioCodec-arm64.zip')

$darkPng = Join-Path $sourceRoot 'Assets\prismatic-note-dark.png'
$darkIcon = Join-Path $stage 'prismatic-note-dark.ico'
$mainAssets = [ordered]@{}
foreach ($name in @('prismatic-note-dark.png', 'wordmark.png', 'music-wordmarks.png')) {
    $mainAssets[$name] = Join-Path $sourceRoot ('Assets\' + $name)
}
foreach ($file in Get-ChildItem -LiteralPath (Join-Path $sourceRoot 'Assets\HeaderMarks') -Filter '*.png' -File | Sort-Object Name) {
    $mainAssets['HeaderMarks/' + $file.Name] = $file.FullName
}
foreach ($file in Get-ChildItem -LiteralPath (Join-Path $sourceRoot 'Assets\GlassBackgrounds') -Filter '*.jpg' -File | Sort-Object Name) {
    $mainAssets['GlassBackgrounds/' + $file.Name] = $file.FullName
}
$toolDriveRoot = Join-Path $sourceRoot 'ToolDrive\Windows\Resources'
$toolDriveFiles = @(Get-ChildItem -LiteralPath $toolDriveRoot -File -Recurse | Sort-Object FullName)
$integration = Join-Path $sourceRoot 'ToolDrive\Desktop\integrate.py'
$integratedIndex = Join-Path $stage 'ToolDrive.index.html'
$toolDriveSite = Join-Path $stage 'Desktop.ToolDrive.site.current.zip'
$catalog = Join-Path $toolDriveRoot 'catalog.json'
$iStreamRoot = Join-Path $PSScriptRoot 'IStream'
$animeSources = Join-Path $iStreamRoot 'AnimeSources.json'
$sources = @(Get-ChildItem -LiteralPath (Join-Path $sourceRoot 'Windows') -Filter '*.cs' -File | Sort-Object Name)
$sources += @(Get-ChildItem -LiteralPath $iStreamRoot -Filter '*.cs' -File | Sort-Object Name)
$sources += @(Get-ChildItem -LiteralPath (Join-Path $sourceRoot 'ToolDrive\Windows') -Filter '*.cs' -File | Sort-Object Name)
$sourceInputs = @($sources) + @(Get-ChildItem -LiteralPath (Join-Path $sourceRoot 'Windows\Web') -File | Where-Object { $_.Extension.ToLowerInvariant() -in '.js', '.html', '.css' })
$sourceInputs += @(Get-Item -LiteralPath @($mainAssets.Values)) + $toolDriveFiles
$sourceInputs += Get-Item -LiteralPath $animeSources, $codecBuilder, $integration, (Join-Path $sourceRoot 'ToolDrive\Desktop\archive.css'), (Join-Path $sourceRoot 'ToolDrive\Desktop\archive.js'), $PSCommandPath
$sourceInputs = @($sourceInputs | Sort-Object FullName -Unique)
$sourceHashes = [ordered]@{}
foreach ($file in $sourceInputs | Sort-Object FullName) {
    $sourceHashes[$file.FullName.Substring($sourceRoot.Length + 1).Replace('\', '/')] = (Get-FileHash -Algorithm SHA256 -LiteralPath $file.FullName).Hash.ToLowerInvariant()
}
New-AppIcon $darkPng $darkIcon
$updatedSite = Join-Path $stage 'Desktop.site.current.zip'
$siteStream = [IO.File]::Create($updatedSite)
try {
    $updated = [IO.Compression.ZipArchive]::new($siteStream, [IO.Compression.ZipArchiveMode]::Create, $true)
    try {
        foreach ($file in Get-ChildItem -LiteralPath (Join-Path $sourceRoot 'Windows\Web') -File | Sort-Object Name) {
            if ($file.Extension.ToLowerInvariant() -in '.js', '.html', '.css') {
                $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($updated, $file.FullName, $file.Name, [IO.Compression.CompressionLevel]::Optimal)
            }
        }
        foreach ($asset in $mainAssets.GetEnumerator()) {
            $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($updated, $asset.Value, $asset.Key, [IO.Compression.CompressionLevel]::Optimal)
        }
        $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($updated, $darkIcon, 'prismatic-note-dark.ico', [IO.Compression.CompressionLevel]::Optimal)
    } finally { $updated.Dispose() }
} finally { $siteStream.Dispose() }

# The catalog UI, integration scripts, and catalog data are application source,
# not playback dependencies. Build all three app resources from this checkout.
Copy-Item -LiteralPath (Join-Path $toolDriveRoot 'index.html') -Destination $integratedIndex -Force
& python.exe $integration $integratedIndex
if ($LASTEXITCODE -ne 0) { throw ('Tool Drive integration failed: ' + $LASTEXITCODE) }
$toolDriveStream = [IO.File]::Create($toolDriveSite)
try {
    $updated = [IO.Compression.ZipArchive]::new($toolDriveStream, [IO.Compression.ZipArchiveMode]::Create, $true)
    try {
        foreach ($file in $toolDriveFiles) {
            $name = $file.FullName.Substring($toolDriveRoot.Length + 1).Replace('\', '/')
            $inputPath = if ($name -eq 'index.html') { $integratedIndex } else { $file.FullName }
            $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($updated, $inputPath, $name, [IO.Compression.CompressionLevel]::Optimal)
        }
    } finally { $updated.Dispose() }
} finally { $toolDriveStream.Dispose() }
$applicationResources = @{
    'Desktop.site.zip' = $updatedSite
    'Desktop.ToolDrive.site.zip' = $toolDriveSite
    'Desktop.ToolDrive.catalog.json' = $catalog
    'IStream.AnimeSources.json' = $animeSources
}
$resourceNames += 'IStream.AnimeSources.json'

$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
$outputExe = Join-Path $dist 'iPlex.exe'
$compilerArgs = @('/nologo', '/target:winexe', '/platform:anycpu', '/langversion:5', '/optimize+', '/codepage:65001', '/nostdlib+', ('/out:' + $outputExe), ('/win32icon:' + $darkIcon))
foreach ($reference in 'mscorlib', 'System', 'System.Core', 'System.Drawing', 'System.Windows.Forms', 'System.Web', 'System.Web.Extensions', 'System.Net.Http', 'System.Security', 'System.IO.Compression', 'System.Xml') {
    $compilerArgs += '/reference:' + (Join-Path $framework ($reference + '.dll'))
}
foreach ($reference in 'Microsoft.Web.WebView2.Core.dll', 'Microsoft.Web.WebView2.WinForms.dll') {
    $compilerArgs += '/reference:' + (Join-Path $resources ('Desktop.' + $reference))
}
$resourceHashes = [ordered]@{}
foreach ($resourceName in $resourceNames) {
    $resourcePath = if ($applicationResources.ContainsKey($resourceName)) { $applicationResources[$resourceName] } else { Join-Path $resources $resourceName }
    $compilerArgs += '/resource:' + $resourcePath + ',' + $resourceName
    $resourceHashes[$resourceName] = (Get-FileHash -Algorithm SHA256 -LiteralPath $resourcePath).Hash.ToLowerInvariant()
}
$compilerArgs += @($sources | ForEach-Object { $_.FullName })

if ($PrepareOnly) {
    Write-Output ('Prepared verified v0.1.57 runtimes, current Web UI, and fixed dark icon. ' + $resourceNames.Count + ' embedded resources; ' + $sources.Count + ' C# files. Compilation skipped.')
    exit 0
}

& $compiler @compilerArgs
if ($LASTEXITCODE -ne 0) { throw ('C# compilation failed with exit code ' + $LASTEXITCODE) }

$outputZip = Join-Path $dist 'iPlex.Windows.zip'
$release = [IO.Compression.ZipFile]::OpenRead($releasePath)
try {
    $bundleStream = [IO.File]::Create($outputZip)
    try {
        $bundle = [IO.Compression.ZipArchive]::new($bundleStream, [IO.Compression.ZipArchiveMode]::Create, $true)
        try {
            $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($bundle, $outputExe, 'iPlex.exe', [IO.Compression.CompressionLevel]::Optimal)
            $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($bundle, $darkIcon, 'Icons/Prismatic Note Dark.ico', [IO.Compression.CompressionLevel]::Optimal)
            foreach ($entry in $release.Entries) {
                if ($entry.FullName -ne 'iPlex.exe' -and -not $entry.FullName.StartsWith('Icons/', [StringComparison]::OrdinalIgnoreCase)) { Copy-ZipEntry $entry $bundle }
            }
        } finally { $bundle.Dispose() }
    } finally { $bundleStream.Dispose() }
} finally { $release.Dispose() }

foreach ($file in $sourceInputs) {
    $name = $file.FullName.Substring($sourceRoot.Length + 1).Replace('\', '/')
    if ($sourceHashes[$name] -ne (Get-FileHash -Algorithm SHA256 -LiteralPath $file.FullName).Hash.ToLowerInvariant()) {
        throw ('A build input changed during compilation. Run the build again: ' + $name)
    }
}
$sourceCommit = $null
if ((Test-Path -LiteralPath (Join-Path $sourceRoot '.git')) -and (Get-Command git -ErrorAction SilentlyContinue)) {
    $gitHead = & git -C $sourceRoot rev-parse HEAD 2>$null
    if ($LASTEXITCODE -eq 0) { $sourceCommit = $gitHead.Trim() }
}
$provenance = [ordered]@{
    upstream_repository = 'https://github.com/Bentley734/iPlex'
    upstream_runtime_release = 'v0.1.57'
    upstream_archive_sha256 = $releaseSha256
    audio_plugin_package_sha256 = (Get-FileHash -LiteralPath (Join-Path $sourceRoot 'build\upstream\VideoLAN.LibVLC.Windows.3.0.24.nupkg') -Algorithm SHA256).Hash.ToLowerInvariant()
    application_version = [Diagnostics.FileVersionInfo]::GetVersionInfo($outputExe).FileVersion
    source_commit = $sourceCommit
    built_exe_sha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $outputExe).Hash.ToLowerInvariant()
    built_zip_sha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $outputZip).Hash.ToLowerInvariant()
    compiler = $compiler
    icon = 'Prismatic Note Dark'
    source_files_sha256 = $sourceHashes
    embedded_resources_sha256 = $resourceHashes
    built_at_utc = [DateTime]::UtcNow.ToString('o')
}
$provenance | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $dist 'build-provenance.json') -Encoding UTF8
Write-Output ('Built ' + $outputExe + ' (' + $provenance.application_version + ')')
Write-Output ('EXE SHA256: ' + $provenance.built_exe_sha256)
Write-Output ('ZIP SHA256: ' + $provenance.built_zip_sha256)
