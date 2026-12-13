[CmdletBinding()]
param(
    [string] $ExecutionMode,
    [string] $ConfigPath,
    [string] $SourcePath,
    [string] $SourceSha,
    [string] $ToolsSha,
    [string] $OutputPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'LaptopNative.Runtime.psm1') -DisableNameChecking
try {
    Assert-LaptopNativeMode $ExecutionMode
    if (-not $ConfigPath) { Refuse-LaptopNative 'PrivateConfigRequired' }
    $context = Get-LaptopNativeContext $ExecutionMode $SourcePath $SourceSha $ToolsSha $OutputPath
    Start-LaptopNativeHost $context $ConfigPath
} catch {
    if ($_.Exception.Message -cmatch '^LaptopNative\.[A-Za-z0-9]+$') { throw $_.Exception.Message }
    throw 'LaptopNative.StartFailed'
}
