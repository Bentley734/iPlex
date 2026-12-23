# Requires Windows PowerShell 5.1 for reflection-only .NET Framework loading.
# Example: powershell.exe -NoProfile -File Windows\Tests\run-pin-checks.ps1
param([string] $AppPath)

$ErrorActionPreference = 'Stop'
$sourceRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
if ($PSVersionTable.PSVersion.Major -ne 5) { throw 'Run this script with Windows PowerShell 5.1 (powershell.exe).' }
if (!$AppPath) { $AppPath = Join-Path $sourceRoot 'dist\iPlex.exe' }
$AppPath = [IO.Path]::GetFullPath($AppPath)
$frameworkPath = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$outputDirectory = Join-Path $sourceRoot 'build'
$null = [IO.Directory]::CreateDirectory($outputDirectory)
$referenceDirectory = Join-Path $outputDirectory 'pin-checks\references'
$null = [IO.Directory]::CreateDirectory($referenceDirectory)
# Read only the two compiler references; never invoke the supplied application's entry point.
$assembly = [Reflection.Assembly]::ReflectionOnlyLoadFrom($AppPath)
$webViewReferences = @()
foreach ($name in @('Microsoft.Web.WebView2.Core.dll', 'Microsoft.Web.WebView2.WinForms.dll')) {
    $referencePath = Join-Path $referenceDirectory $name
    $inputStream = $assembly.GetManifestResourceStream('Desktop.' + $name)
    if (!$inputStream) { throw ('The app is missing ' + $name) }
    try {
        $outputStream = [IO.File]::Create($referencePath)
        try { $inputStream.CopyTo($outputStream) } finally { $outputStream.Dispose() }
    } finally { $inputStream.Dispose() }
    $webViewReferences += $referencePath
}
$output = Join-Path $outputDirectory 'PlexPinChecks.exe'
$compilerArgs = @('/nologo', '/target:exe', '/platform:anycpu', '/langversion:5', '/optimize+', '/codepage:65001',
    '/nostdlib+', '/main:MusicRoom.PlexPinChecks', ('/out:' + $output))
foreach ($reference in @('mscorlib', 'System', 'System.Core', 'System.Drawing', 'System.Windows.Forms',
    'System.Web', 'System.Web.Extensions', 'System.Net.Http', 'System.Security', 'System.IO.Compression', 'System.Xml')) {
    $compilerArgs += '/reference:' + (Join-Path $frameworkPath ($reference + '.dll'))
}
foreach ($reference in $webViewReferences) { $compilerArgs += '/reference:' + $reference }
foreach ($sourceDirectory in @('Windows', 'Windows\IStream', 'ToolDrive\Windows')) {
    $compilerArgs += @(Get-ChildItem -LiteralPath (Join-Path $sourceRoot $sourceDirectory) -Filter '*.cs' -File |
        ForEach-Object { $_.FullName })
}
$compilerArgs += '/resource:' + (Join-Path $sourceRoot 'Windows\IStream\AnimeSources.json') + ',IStream.AnimeSources.json'
$compilerArgs += Join-Path $PSScriptRoot 'PlexPinChecks.cs'
& (Join-Path $frameworkPath 'csc.exe') @compilerArgs
if ($LASTEXITCODE -ne 0) { throw ('PIN check compilation failed: ' + $LASTEXITCODE) }
Push-Location -LiteralPath $sourceRoot
try {
    & $output
    if ($LASTEXITCODE -ne 0) { throw ('PIN checks failed: ' + $LASTEXITCODE) }
} finally { Pop-Location }
