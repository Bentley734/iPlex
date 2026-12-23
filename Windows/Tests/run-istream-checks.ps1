# Run with powershell.exe -NoProfile -File Windows\Tests\run-istream-checks.ps1.
# Compiles the services alone. No iPlex installation, media player or network is needed.
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$services = Join-Path $root 'Windows\IStream'
$work = Join-Path $root 'build\istream-checks'
$null = [IO.Directory]::CreateDirectory($work)
$test = Join-Path $work 'IStreamServiceChecks.exe'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe'
$arguments = @('/nologo', '/langversion:5', '/codepage:65001', '/target:exe', "/out:$test",
    '/r:System.Net.Http.dll', '/r:System.Web.dll', '/r:System.Web.Extensions.dll', '/r:System.Security.dll',
    "/resource:$services\AnimeSources.json,IStream.AnimeSources.json")
foreach ($file in 'Catalog','AnimeCatalog','AniLightResolver','AnimeXResolver','AnimoResolver',
    'Network','Library','PlexClient','StreamSources') {
    $arguments += Join-Path $services "$file.cs"
}
$arguments += Join-Path $PSScriptRoot 'IStreamServiceChecks.cs'
& $compiler @arguments
if ($LASTEXITCODE -ne 0) { throw 'iStream service checks failed to compile.' }
& $test
if ($LASTEXITCODE -ne 0) { throw 'iStream service checks failed.' }
