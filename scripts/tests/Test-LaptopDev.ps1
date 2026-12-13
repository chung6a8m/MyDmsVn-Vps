[CmdletBinding()]
param([ValidateSet('Admission', 'Publication', 'Fixtures', 'Lifecycle', 'All')] [string] $Group = 'All')

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$modulePath = Join-Path $repo 'scripts/dev/LaptopNative.Runtime.psm1'
if (-not (Test-Path -LiteralPath $modulePath)) { throw 'LaptopNative admission is unavailable.' }
$runtime = Import-Module $modulePath -Force -PassThru -DisableNameChecking
$script:passed = 0

function Check([bool] $Condition, [string] $Name) {
    if (-not $Condition) { throw "Failed: $Name" }
    $script:passed++
    Write-Output "PASS $Name"
}

function Refuses([scriptblock] $Call, [string] $Code) {
    $result = $null
    try { & $Call | Out-Null } catch { $result = $_.Exception.Message }
    Check ($result -ceq "LaptopNative.$Code") "$Code refusal"
}

$source = & git -C $repo rev-parse HEAD
if ($LASTEXITCODE -ne 0) { throw 'Test checkout is not available.' }
$output = Join-Path ([IO.Path]::GetTempPath()) ('LaptopNative-tests-' + [Guid]::NewGuid().ToString('N'))
$preflight = Join-Path $repo 'scripts/dev/Test-LaptopEnvironment.ps1'
$inputArgs = @{ SourcePath = $repo; SourceSha = $source; ToolsSha = $source; OutputPath = $output }

if ($Group -in @('Admission', 'All')) {
    Refuses { & $preflight @inputArgs -Scope Build } 'ModeRequired'
    Refuses { & $preflight @inputArgs -Scope Build -ExecutionMode Other } 'ModeRequired'
    Refuses { & $preflight @inputArgs -Scope Integration -ExecutionMode LaptopNative } 'PrivateConfigRequired'
    Refuses { & $runtime { Assert-LaptopNativePlatform -Platform Unix -Architecture X64 } } 'WindowsX64Required'
    Refuses { & $runtime { Assert-LaptopNativeSha main } } 'FullShaRequired'
    Refuses { & $runtime { Invoke-LaptopNativeCommand Docker @('version') 'C:\' } } 'CommandNotAllowed'
    Refuses { & $runtime { Invoke-LaptopNativeCommand dotnet @('tool', 'run', 'wsl') 'C:\' } } 'CommandNotAllowed'
    Refuses { & $runtime { Resolve-LaptopNativePath 'relative\output' } } 'AbsoluteLocalPathRequired'
    Refuses { & $runtime { Resolve-LaptopNativePath 'C:\temp\aux.txt' } } 'AbsoluteLocalPathRequired'
    Refuses { & $runtime { param($root) Assert-LaptopNativeSeparate (Join-Path $root 'bin') @($root) } $repo } 'OverlappingPaths'
    Refuses { & $runtime { param($path) Assert-LaptopNativeCheckout $path ('a' * 40) Source } $repo } 'SourceShaMismatch'
    Refuses { & $runtime { param($path) Assert-LaptopNativeCheckout $path ('b' * 40) Tools } $repo } 'ToolsShaMismatch'
    Check (-not (Test-Path -LiteralPath $output)) 'preflight refusals left no output'
}

if ($script:passed -eq 0) { throw "No tests executed for $Group." }
Write-Output "LaptopNative $Group passed=$script:passed failed=0 skipped=0"
