# Windows PowerShell 5.1. Use -FFmpegPath to generate additional synthetic
# codec fixtures (the application never invokes this test tool).
param([string] $AppPath, [string] $FFmpegPath, [ValidateSet('x86','x64','arm64')] [string] $Architecture = 'x64')
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
if (!$AppPath) { $AppPath = Join-Path $root 'dist\iPlex.exe' }
$work = Join-Path $root "build\codec-checks\$Architecture"
$null = [IO.Directory]::CreateDirectory($work)
$framework = if ($Architecture -eq 'x86') { 'Framework' } else { 'Framework64' }
$compiler = Join-Path $env:WINDIR "Microsoft.NET\$framework\v4.0.30319\csc.exe"
$assembly = [Reflection.Assembly]::ReflectionOnlyLoadFrom([IO.Path]::GetFullPath($AppPath))
$test = Join-Path $work 'CodecChecks.exe'
$platform = if ($Architecture -eq 'arm64') { 'anycpu' } else { $Architecture }
$arguments = @('/nologo', '/langversion:5', '/codepage:65001', "/out:$test", "/platform:$platform",
    '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll', '/r:System.IO.Compression.dll')
foreach ($name in "Desktop.VLC-$Architecture.zip", "Desktop.AudioCodec-$Architecture.zip") {
    $stream = $assembly.GetManifestResourceStream($name)
    if (!$stream) { throw "Missing codec archive $name" }
    $path = Join-Path $work $name
    try {
        $destination = [IO.File]::Create($path)
        try { $stream.CopyTo($destination) } finally { $destination.Dispose() }
    } finally { $stream.Dispose() }
    $arguments += "/resource:$path,$name"
}
foreach ($file in 'NativeVideo.cs','VideoWindowPresentation.cs','VideoTransport.cs','VideoPipGesture.cs','NativeAudioCodec.cs') {
    $arguments += Join-Path $root "Windows\$file"
}
$arguments += Join-Path $PSScriptRoot 'CodecChecks.cs'
& $compiler @arguments
if ($LASTEXITCODE) { throw 'Codec fixture compilation failed.' }

# A two-channel, big-endian AU file with the same opaque suffix used by cached Plex media.
$files = @(Join-Path $work 'tone.audio')
$generate = @"
import math, struct, sys
rate = 48000
with open(sys.argv[1], 'wb') as dest:
    dest.write(struct.pack('>4s5I', b'.snd', 24, 10 * rate, 3, rate, 2))
    cycle = b''.join(struct.pack('>h', int(5000*math.sin(i*math.pi/24))) * 2 for i in range(48))
    dest.write(cycle * 2500)
"@
& python.exe -c $generate $files[0]
if ($LASTEXITCODE) { throw 'Synthetic tone generation failed.' }
if ($FFmpegPath) {
    $audio = [ordered]@{ wma='wmav2'; ac3='ac3'; eac3='eac3'; dts='dca'; wv='wavpack'; ogg='libvorbis'
        opus='libopus'; mka='flac'; webm='libopus'; mp2='mp2'; m4a='alac'; wav='adpcm_ima_wav'
        w64='pcm_s16le'; mp3='libmp3lame'; aac='aac'; flac='flac'; aiff='pcm_s16be'; caf='pcm_s16le'; '3gp'='aac' }
    foreach ($ext in $audio.Keys) {
        $file = Join-Path $work "tone.$ext"
        $channels = if ($ext -eq 'eac3') { 6 } elseif ($ext -eq 'opus') { 1 } else { 2 }
        & $FFmpegPath -v error -y -f lavfi -i 'sine=frequency=1000:sample_rate=48000:duration=2.5' -ac $channels -c:a $audio[$ext] -strict -2 $file
        if ($LASTEXITCODE) { throw "Cannot generate $ext" }
        $files += $file
    }
    $subtitle = Join-Path $work 'test.srt'
    @('1','00:00:00,000 --> 00:00:04,000','iPlex captions','') | Set-Content -LiteralPath $subtitle -Encoding Ascii
    $video = [ordered]@{ mkv='libx264'; avi='mpeg4'; webm='libvpx-vp9'; mp4='libx265'; wmv='wmv2' }
    foreach ($ext in $video.Keys) {
        $file = Join-Path $work "video-test.$ext"
        $captions = @()
        if ($ext -eq 'mkv') { $captions = @('-i',$subtitle,'-c:s','srt') }
        if ($ext -eq 'mp4') { $captions = @('-x265-params','log-level=error:pools=1') }
        & $FFmpegPath -v error -y -f lavfi -i 'testsrc2=duration=5:size=160x120:rate=20' @captions -g 10 -c:v $video[$ext] $file
        if ($LASTEXITCODE) { throw "Cannot generate $ext" }
        $files += $file
    }
    # Verify display geometry, including a rotated source with non-square pixels.
    $shapes = [ordered]@{ wide='384x160'; portrait='180x320'; anamorphic='180x144' }
    foreach ($shape in $shapes.Keys) {
        $file = Join-Path $work "video-$shape.mp4"
        $sar = if ($shape -eq 'anamorphic') { '64/45' } else { '1' }
        & $FFmpegPath -v error -y -f lavfi -i "testsrc2=duration=5:size=$($shapes[$shape]):rate=20" -vf "setsar=$sar" -g 10 -c:v libx264 $file
        if ($LASTEXITCODE) { throw "Cannot generate $shape" }
        $files += $file
    }
    $rotated = Join-Path $work 'video-rotated.mp4'
    & $FFmpegPath -v error -y -display_rotation 90 -i (Join-Path $work 'video-anamorphic.mp4') -c copy $rotated
    if ($LASTEXITCODE) { throw 'Cannot generate rotated video' }
    $files += $rotated
}
& $test @files
if ($LASTEXITCODE) { throw 'Codec playback checks failed.' }
