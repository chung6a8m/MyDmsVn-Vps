[CmdletBinding()]
param(
    [string] $ExecutionMode,
    [string] $SourcePath,
    [string] $SourceSha,
    [string] $ToolsSha,
    [string] $OutputPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'LaptopNative.Runtime.psm1') -DisableNameChecking
try {
    $context = Get-LaptopNativeContext $ExecutionMode $SourcePath $SourceSha $ToolsSha $OutputPath
    Invoke-LaptopNativePublish $context
} catch {
    if ($_.Exception.Message -cmatch '^LaptopNative\.[A-Za-z0-9]+$') { throw $_.Exception.Message }
    throw 'LaptopNative.PublicationFailed'
}
