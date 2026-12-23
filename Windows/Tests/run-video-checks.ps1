# Offline integration checks for SQLite, downloads, Plex metadata and playback source selection.
param([string] $AppPath, [switch] $Sync)
$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -ne 'Desktop') { throw 'Run with Windows PowerShell 5.1 (powershell.exe).' }
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
if (!$AppPath) { $AppPath = Join-Path $root 'dist\iPlex.exe' }
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$build = if ($Sync) { Join-Path $root 'build\video-sync-checks' } else { Join-Path $root 'build\video-checks' }
$null = [IO.Directory]::CreateDirectory($build)
$assembly = [Reflection.Assembly]::ReflectionOnlyLoadFrom([IO.Path]::GetFullPath($AppPath))
$arch = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64') { 'arm64' } else { 'x64' }
$test = if ($Sync) { 'VideoSyncChecks' } else { 'VideoWatchChecks' }
$exe = Join-Path $build ($test + '.exe')
$arguments = @('/nologo','/target:exe','/langversion:5','/codepage:65001','/main:MusicRoom.WindowsMediaService',('/out:' + $exe))
foreach ($name in @('System', 'System.Core', 'System.Drawing', 'System.Windows.Forms', 'System.Web', 'System.Web.Extensions',
    'System.Net.Http', 'System.Security', 'System.IO.Compression', 'System.Xml')) {
    $arguments += '/reference:' + (Join-Path $framework ($name + '.dll'))
}
foreach ($name in @('Microsoft.Web.WebView2.Core.dll', 'Microsoft.Web.WebView2.WinForms.dll', ($arch + '.sqlite3.dll'))) {
    $inputStream = $assembly.GetManifestResourceStream('Desktop.' + $name)
    if (!$inputStream) { throw "Missing embedded $name." }
    $target = if ($name.EndsWith('.sqlite3.dll')) { 'iPlexSQLite3.dll' } else { $name }
    $file = Join-Path $build $target
    try {
        $output = [IO.File]::Create($file)
        try { $inputStream.CopyTo($output) } finally { $output.Dispose() }
    } finally { $inputStream.Dispose() }
    if ($target -eq $name) { $arguments += '/reference:' + $file }
}
foreach ($directory in @('Windows', 'Windows\IStream', 'ToolDrive\Windows')) {
    $arguments += @(Get-ChildItem -LiteralPath (Join-Path $root $directory) -File -Filter '*.cs' | ForEach-Object { $_.FullName })
}
$arguments += '/resource:' + (Join-Path $root 'Windows\IStream\AnimeSources.json') + ',IStream.AnimeSources.json'
$arguments += Join-Path $PSScriptRoot ($test + '.cs')
if (!$Sync) { $arguments += Join-Path $PSScriptRoot 'MusicListeningChecks.cs' }
& (Join-Path $framework 'csc.exe') @arguments
if ($LASTEXITCODE -ne 0) { throw "$test compilation failed." }
& $exe (Join-Path $build 'iPlexSQLite3.dll') $build
if ($LASTEXITCODE -ne 0) { throw "$test failed." }
