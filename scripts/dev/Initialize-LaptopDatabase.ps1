[CmdletBinding()]
param(
    [string] $ExecutionMode,
    [string] $ConfigPath,
    [string] $SourcePath,
    [string] $SourceSha,
    [string] $ToolsSha,
    [string] $OutputPath,
    [ValidateSet('Development', 'Integration', IgnoreCase = $false)] [string] $Purpose,
    [int] $SchemaTarget,
    [string] $FixtureProfile,
    [ValidateSet('Inspect', 'Create', 'Migrate', 'Seed', 'Verify', IgnoreCase = $false)] [string] $Action,
    [int] $MigrationTarget
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'LaptopNative.Runtime.psm1') -DisableNameChecking
try {
    Assert-LaptopNativeMode $ExecutionMode
    Assert-LaptopNativeFixtureSelection $Purpose $SchemaTarget $FixtureProfile
    if (-not $ConfigPath) { Refuse-LaptopNative 'PrivateConfigRequired' }
    if (-not $Action) { Refuse-LaptopNative 'ExplicitFixtureActionRequired' }
    if ($MigrationTarget -and ($Action -ne 'Migrate' -or $Purpose -ne 'Development' -or $MigrationTarget -notin @(20, 21, 22))) {
        Refuse-LaptopNative 'NativeMigrationTargetUnsupported'
    }
    $context = Get-LaptopNativeContext $ExecutionMode $SourcePath $SourceSha $ToolsSha $OutputPath
    Invoke-LaptopNativeDatabaseAction $context $ConfigPath $Purpose $SchemaTarget $FixtureProfile $Action $MigrationTarget
} catch {
    if ($_.Exception.Message -cmatch '^LaptopNative\.[A-Za-z0-9]+$') { throw $_.Exception.Message }
    throw 'LaptopNative.InitializationFailed'
}
