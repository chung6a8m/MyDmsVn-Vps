[CmdletBinding()]
param(
    [string] $ExecutionMode,
    [ValidateSet('Build', 'Integration')] [string] $Scope = 'Build',
    [string] $SourcePath,
    [string] $SourceSha,
    [string] $ToolsSha,
    [string] $OutputPath,
    [string] $ConfigPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'LaptopNative.Runtime.psm1') -DisableNameChecking
try {
    Assert-LaptopNativeMode $ExecutionMode
    if ($Scope -eq 'Integration' -and -not $ConfigPath) { Refuse-LaptopNative 'PrivateConfigRequired' }
    if ($Scope -eq 'Build' -and $ConfigPath) { Refuse-LaptopNative 'BuildDoesNotUseConfig' }
    $context = Get-LaptopNativeContext $ExecutionMode $SourcePath $SourceSha $ToolsSha $OutputPath
    Invoke-LaptopNativePreflight $context $Scope $ConfigPath
} catch {
    if ($_.Exception.Message -cmatch '^LaptopNative\.[A-Za-z0-9]+$') { throw $_.Exception.Message }
    throw 'LaptopNative.PreflightFailed'
}
