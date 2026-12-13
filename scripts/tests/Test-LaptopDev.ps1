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

if ($Group -in @('Publication', 'All')) {
    $project = Join-Path $repo 'src/MyDmsVn.Server.AspNetCoreHost'
    $guard = Join-Path $project 'LaptopNative.Publish.targets'
    Check (Test-Path -LiteralPath $guard -PathType Leaf) 'Host contains an independent marked-publish target'
    & $runtime {
        param($directory, $check, $refuses, $scratch)
        $correct = Get-LaptopNativeHostProperties
        foreach ($property in @('PublishProfile', 'Configuration', 'RuntimeIdentifier', 'SelfContained')) {
            $flags = @($correct | Where-Object { $_ -notlike "-p:$property=*" })
            if ($property -ne 'PublishProfile') {
                $wrong = @{ Configuration = 'Debug'; RuntimeIdentifier = 'linux-x64'; SelfContained = 'true' }
                $flags += "-p:$property=$($wrong[$property])"
            }
            $result = Invoke-LaptopNativeCommand dotnet (@('msbuild', '-nologo', '-t:ValidateLaptopNativePublication') + $flags) $directory
            & $check ($result.ExitCode -ne 0 -and ($result.Output + $result.Error) -match 'LaptopNative publication requires') "$property fails in the independent Host guard"
        }
        $unmarked = Invoke-LaptopNativeCommand dotnet @('msbuild', '-nologo', '-t:ValidateLaptopNativePublication') $directory
        & $check ($unmarked.ExitCode -eq 0) 'unmarked Host graph keeps its Default behavior'
        & $refuses { Assert-LaptopNativeHostProperties @($correct | Where-Object { $_ -notlike '-p:PublishProfile=*' }) } 'UnsafeHostPublishArguments'
        & $refuses { Assert-LaptopNativeHostProperties ($correct + '-p:RuntimeIdentifier=linux-x64') } 'UnsafeHostPublishArguments'
        $graph = $scratch + '.assets.json'
        try {
            [IO.File]::WriteAllText($graph, '{"targets":{"net10.0":{}}}')
            & $refuses { Assert-LaptopNativeRestoreAssets $graph 'unused' } 'HostRestoreGraphMismatch'
        } finally { [IO.File]::Delete($graph) }
    } $project ${function:Check} ${function:Refuses} $output
}

if ($script:passed -eq 0) { throw "No tests executed for $Group." }
Write-Output "LaptopNative $Group passed=$script:passed failed=0 skipped=0"
