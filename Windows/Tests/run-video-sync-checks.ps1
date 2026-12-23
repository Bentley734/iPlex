# Compile the sync harness with the same production sources and app dependencies as the watch checks.
param([string] $AppPath)
$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot 'run-video-checks.ps1') -Sync @PSBoundParameters
