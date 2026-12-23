# Run against a locally built Windows binary. This checks routing and import
# signatures only; run-codec-checks.ps1 exercises the decoder with real audio.
param([string]$AppPath = (Join-Path $PSScriptRoot '..\..\dist\iPlex.exe'))
$ErrorActionPreference = 'Stop'
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $AppPath).Path)
$music = $assembly.GetType('MusicRoom.WindowsMediaService', $true)
$archive = $assembly.GetType('ToolDriveOffline.WindowsMediaService', $true)
$flags = [Reflection.BindingFlags]'Static,NonPublic'
$musicTypes = $music.GetField('Mime', $flags).GetValue($null)
$archiveTypes = $archive.GetField('Types', $flags).GetValue($null)
$hasHeader = $archive.GetMethod('HasAudioHeader', $flags)
$headers = @{
    'mp3 mp2 mpa' = 'FFFB9044'
    'flac' = '664C6143'
    'wave wav' = '524946460000000057415645'
    'aif aiff' = '464F524D0000000041494646'
    'aifc' = '464F524D0000000041494643'
    'caf' = '63616666'
    'aac' = 'FFF1'
    'alac m4a m4b mp4 3gp' = '0000001866747970'
    'wma asf' = '3026B2758E66CF11A6D900AA0062CE6C'
    'wv' = '7776706B'
    'ape' = '4D414320'
    'mka webm' = '1A45DFA3'
    'ogg oga opus spx' = '4F676753'
    'ac3' = '0B77'
    'ec3 eac3' = '0B7700000058'
    'dts' = '7FFE8001'
    'au snd' = '2E736E64'
    'w64' = '72696666'
    'amr' = '2321414D520A'
    'mpc' = '4D50434B'
}
$checked = 0
foreach ($entry in $headers.GetEnumerator()) {
    $bytes = [byte[]]::new(64)
    for ($i = 0; $i -lt $entry.Value.Length; $i += 2) {
        $bytes[$i / 2] = [Convert]::ToByte($entry.Value.Substring($i, 2), 16)
    }
    foreach ($ext in $entry.Key.Split(' ')) {
        $suffix = '.' + $ext.ToUpperInvariant()
        $mime = $musicTypes[$suffix]
        if (!$mime -or $archiveTypes[$suffix] -ne $mime) { throw "Inconsistent media type for $suffix" }
        $path = Join-Path ([IO.Path]::GetTempPath()) ([Guid]::NewGuid().ToString('N') + $suffix)
        try {
            [IO.File]::WriteAllBytes($path, $bytes)
            if (!$hasHeader.Invoke($null, @($path.ToString()))) { throw "Rejected valid header for $suffix" }
            [IO.File]::WriteAllText($path, '<html>Not an audio track</html>')
            if ($hasHeader.Invoke($null, @($path.ToString()))) { throw "Accepted invalid header for $suffix" }
        } finally {
            [IO.File]::Delete($path)
        }
        foreach ($service in @($music, $archive)) {
            $trackType = $service.GetNestedType('MediaTrack', [Reflection.BindingFlags]::NonPublic)
            $track = [Activator]::CreateInstance($trackType, $true)
            $track.mime = $mime
            $needs = $service.GetMethod('NeedsDecoder', $flags)
            $expected = $ext -notin @('mp3', 'wav', 'wave', 'aac', 'flac')
            if ($needs.Invoke($null, @($track.PSObject.BaseObject)) -ne $expected) { throw "Unexpected $suffix route in $service" }
            $track.forceDecode = $true
            if (!$needs.Invoke($null, @($track.PSObject.BaseObject))) { throw "Failed native retry for $suffix in $service" }
        }
        $checked++
    }
}
if ($archiveTypes.Count -ne $checked -or $musicTypes.Count -ne $checked) { throw 'Missing audio extension fixture' }
Write-Output "PASS $checked audio extensions, valid/invalid import signatures and playback routes in both services."
