# Windows PowerShell 5.1. Requires FFmpeg for the silent video fixture.
param([string] $AppPath, [string] $FFmpegPath = 'ffmpeg')
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
if (!$AppPath) { $AppPath = Join-Path $root 'dist\iPlex.exe' }
$app = (Resolve-Path -LiteralPath $AppPath).Path
$work = Join-Path $root 'build\buffer-player-checks'
$null = [IO.Directory]::CreateDirectory($work)
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
Push-Location -LiteralPath $work
try {
    & $compiler /nologo /langversion:5 /codepage:65001 /target:exe /r:System.Windows.Forms.dll /r:System.Drawing.dll (Join-Path $PSScriptRoot 'BufferedPlaybackChecks.cs')
    if ($LASTEXITCODE) {throw 'Player fixture compilation failed'}
    & $FFmpegPath -v error -f lavfi -i 'testsrc2=size=480x270:rate=24:duration=42' -c:v libx264 -pix_fmt yuv420p -preset ultrafast -g 48 -sc_threshold 0 -hls_time 2 -hls_playlist_type vod -y sample.m3u8
    if ($LASTEXITCODE) {throw 'Unable to create sample video'}
    .\BufferedPlaybackChecks.exe $app
    if ($LASTEXITCODE) {throw 'Buffered player checks failed'}
} finally { Pop-Location }
