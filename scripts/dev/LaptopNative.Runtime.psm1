Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$script:ToolsRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$script:HostName = 'MyDmsVn.Server.AspNetCoreHost'
$script:SdkVersion = '10.0.405'
Import-Module (Join-Path (Split-Path -Parent $PSScriptRoot) 'laptop-trial/LaptopTrial.Runtime.psm1') -DisableNameChecking

function Refuse-LaptopNative([string] $Code) { throw [InvalidOperationException]::new('LaptopNative.' + $Code) }

function Assert-LaptopNativePlatform(
    [PlatformID] $Platform = [Environment]::OSVersion.Platform,
    [string] $Architecture = [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture.ToString()
) {
    if ($Platform -ne [PlatformID]::Win32NT -or $Architecture -cne 'X64') { Refuse-LaptopNative 'WindowsX64Required' }
}

function Assert-LaptopNativeMode([string] $ExecutionMode) {
    if ($ExecutionMode -cne 'LaptopNative') { Refuse-LaptopNative 'ModeRequired' }
    Assert-LaptopNativePlatform
}

function Assert-LaptopNativeSha([string] $Sha) {
    if ($Sha -cnotmatch '\A[0-9a-f]{40}\z') { Refuse-LaptopNative 'FullShaRequired' }
}

function Resolve-LaptopNativePath([string] $Path) {
    if ($Path -notmatch '\A[A-Za-z]:[\\/]' -or $Path.Substring(2) -match '[:*?"<>|\x00-\x1f]') {
        Refuse-LaptopNative 'AbsoluteLocalPathRequired'
    }
    foreach ($part in ($Path.Substring(3) -split '[\\/]')) {
        if ($part -match '~\d|[ .]$|^(?:CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³]|CONIN\$|CONOUT\$)(?:\.|$)') {
            Refuse-LaptopNative 'AbsoluteLocalPathRequired'
        }
    }
    $full = [IO.Path]::GetFullPath($Path)
    $drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($full))
    if ($drive.DriveType -ne [IO.DriveType]::Fixed) { Refuse-LaptopNative 'AbsoluteLocalPathRequired' }
    for ($item = $full; $item; $item = [IO.Path]::GetDirectoryName($item)) {
        $entry = Get-Item -LiteralPath $item -Force -ErrorAction SilentlyContinue
        if ($null -ne $entry -and ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            Refuse-LaptopNative 'ReparsePointRefused'
        }
    }
    return $full
}

function Assert-LaptopNativeSeparate([string] $Path, [string[]] $Roots) {
    $candidate = $Path.TrimEnd('\')
    foreach ($root in $Roots) {
        $other = $root.TrimEnd('\')
        if ($candidate -ieq $other -or $candidate.StartsWith($other + '\', [StringComparison]::OrdinalIgnoreCase) -or
            $other.StartsWith($candidate + '\', [StringComparison]::OrdinalIgnoreCase)) {
            Refuse-LaptopNative 'OverlappingPaths'
        }
    }
}

function Get-LaptopNativeHash([string] $Path) {
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function New-LaptopNativeLock([string] $Name, [string] $Path) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $key = [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($Path.ToUpperInvariant()))).Replace('-', '') }
    finally { $sha.Dispose() }
    $mutex = [Threading.Mutex]::new($false, "Global\MyDmsVn.LaptopNative.$Name.$key")
    try {
        try { $held = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $held = $true }
        if (-not $held) { Refuse-LaptopNative 'OperationAlreadyRunning' }
        return $mutex
    } catch { $mutex.Dispose(); throw }
}

function Get-LaptopNativeDotNet {
    $path = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'dotnet/dotnet.exe'
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { Refuse-LaptopNative 'X64DotNetRequired' }
    return (Resolve-LaptopNativePath $path)
}

function Invoke-LaptopNativeProcess($Info, [int] $TimeoutSeconds) {
    $Info.RedirectStandardOutput = $true
    $Info.RedirectStandardError = $true
    $Info.CreateNoWindow = $true
    $process = [Diagnostics.Process]::new()
    $process.StartInfo = $Info
    try {
        if (-not $process.Start()) { Refuse-LaptopNative 'ProcessStartFailed' }
        $out = $process.StandardOutput.ReadToEndAsync()
        $err = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
            try { $process.Kill() } catch [InvalidOperationException] { }
            Refuse-LaptopNative 'ProcessTimedOut'
        }
        if (-not [Threading.Tasks.Task]::WaitAll([Threading.Tasks.Task[]] @($out, $err), 5000)) {
            Refuse-LaptopNative 'ProcessOutputTimedOut'
        }
        return [pscustomobject] @{ ExitCode = $process.ExitCode; Output = $out.Result.Trim(); Error = $err.Result.Trim() }
    } finally { $process.Dispose() }
}

function Invoke-LaptopNativeCommand(
    [string] $Tool, [string[]] $Arguments, [string] $Directory, [int] $TimeoutSeconds = 30,
    [scriptblock] $Runner = ${function:Invoke-LaptopNativeProcess}
) {
    if ($Arguments.Count -eq 0) { Refuse-LaptopNative 'CommandNotAllowed' }
    switch -CaseSensitive ($Tool) {
        'git' {
            if ($Arguments[0] -cnotin @('rev-parse', 'status', 'ls-files', 'check-ignore')) { Refuse-LaptopNative 'CommandNotAllowed' }
            $exe = (Get-Command git.exe -CommandType Application | Select-Object -First 1).Source
        }
        'dotnet' {
            if ($Arguments[0] -cnotin @('--version', '--list-runtimes', 'msbuild', 'restore', 'publish')) {
                Refuse-LaptopNative 'CommandNotAllowed'
            }
            $exe = Get-LaptopNativeDotNet
        }
        default { Refuse-LaptopNative 'CommandNotAllowed' }
    }
    $info = New-LaptopTrialProcessStartInfo -Executable $exe -Arguments $Arguments -WorkingDirectory $Directory -Settings @{}
    foreach ($key in @($info.EnvironmentVariables.Keys)) {
        if ($key -imatch '^(Git_|MSBuild|NuGetLockFilePath$|Configuration$|PublishProfile|RuntimeIdentifier$|SelfContained$|Vps04Server$|Vps06bMediator$|ExecutionMode$|CI$|GITHUB_ACTIONS$)') {
            $info.EnvironmentVariables.Remove($key)
        }
    }
    return (& $Runner $info $TimeoutSeconds)
}

function Assert-LaptopNativeCheckout([string] $Path, [string] $Sha, [ValidateSet('Source', 'Tools')] [string] $Kind, [switch] $CheckClean) {
    Assert-LaptopNativeSha $Sha
    if (-not (Test-Path -LiteralPath $Path -PathType Container)) { Refuse-LaptopNative ($Kind + 'CheckoutRequired') }
    $top = Invoke-LaptopNativeCommand git @('rev-parse', '--show-toplevel') $Path
    if ($top.ExitCode -ne 0 -or -not $top.Output -or
        [IO.Path]::GetFullPath($top.Output).TrimEnd('\') -ine $Path.TrimEnd('\')) {
        Refuse-LaptopNative ($Kind + 'CheckoutRequired')
    }
    $head = Invoke-LaptopNativeCommand git @('rev-parse', '--verify', 'HEAD^{commit}') $Path
    if ($head.ExitCode -ne 0 -or $head.Output -cne $Sha) { Refuse-LaptopNative ($Kind + 'ShaMismatch') }
    if ($CheckClean) {
        $status = Invoke-LaptopNativeCommand git @('status', '--porcelain=v1', '--untracked-files=all', '--ignore-submodules=none') $Path
        $files = Invoke-LaptopNativeCommand git @('ls-files', '-v') $Path
        if ($status.ExitCode -ne 0 -or $status.Output -or $files.ExitCode -ne 0 -or $files.Output -cmatch '(?m)^(?:[a-z]|S) ') {
            Refuse-LaptopNative ($Kind + 'CheckoutDirty')
        }
    }
}

function Get-LaptopNativeContext([string] $ExecutionMode, [string] $SourcePath, [string] $SourceSha, [string] $ToolsSha, [string] $OutputPath) {
    Assert-LaptopNativeMode $ExecutionMode
    Assert-LaptopNativeSha $SourceSha
    Assert-LaptopNativeSha $ToolsSha
    $source = Resolve-LaptopNativePath $SourcePath
    $tools = Resolve-LaptopNativePath $script:ToolsRoot
    $output = Resolve-LaptopNativePath $OutputPath
    Assert-LaptopNativeSeparate $output @($source, $tools)
    if (-not (Test-Path -LiteralPath ([IO.Path]::GetDirectoryName($output)) -PathType Container)) {
        Refuse-LaptopNative 'OutputParentRequired'
    }
    Assert-LaptopNativeCheckout $source $SourceSha Source -CheckClean
    if ($source -ine $tools -or $SourceSha -cne $ToolsSha) {
        Assert-LaptopNativeCheckout $tools $ToolsSha Tools -CheckClean
    }
    $hostProject = Join-Path $source ('src/' + $script:HostName)
    $profile = Join-Path $hostProject 'Properties/PublishProfiles/LaptopWinX64.pubxml'
    $lockFile = Join-Path $hostProject 'packages.laptop-win-x64.lock.json'
    $globalJson = Join-Path $hostProject 'global.json'
    $project = Join-Path $hostProject ($script:HostName + '.csproj')
    foreach ($path in @($profile, $lockFile, $globalJson, $project)) {
        $null = Resolve-LaptopNativePath $path
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { Refuse-LaptopNative 'HostProfileInputsMissing' }
    }
    try { $sdk = (Get-Content -Raw -LiteralPath $globalJson | ConvertFrom-Json).sdk }
    catch { Refuse-LaptopNative 'HostSdkPinRequired' }
    if ($sdk.version -cne $script:SdkVersion -or $sdk.rollForward -cne 'disable') { Refuse-LaptopNative 'HostSdkPinRequired' }
    $actual = Invoke-LaptopNativeCommand dotnet @('--version') $hostProject
    if ($actual.ExitCode -ne 0 -or $actual.Output -cne $script:SdkVersion) { Refuse-LaptopNative 'HostSdkUnavailable' }
    return [pscustomobject] @{
        Source = $source; Tools = $tools; Output = $output; SourceSha = $SourceSha; ToolsSha = $ToolsSha
        HostDirectory = $hostProject; Project = $project; Profile = $profile; Lock = $lockFile; Sdk = $sdk.version
    }
}

function Write-LaptopNativeReceipt([string] $Path, $Data) {
    $bytes = [Text.UTF8Encoding]::new($false).GetBytes(($Data | ConvertTo-Json -Depth 20) + [Environment]::NewLine)
    $file = [IO.File]::Open($Path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try { $file.Write($bytes, 0, $bytes.Length); $file.Flush($true) } finally { $file.Dispose() }
}

function New-LaptopNativeOutput([string] $Path) {
    if (Test-Path -LiteralPath $Path) { Refuse-LaptopNative 'OutputAlreadyExists' }
    New-LaptopTrialPrivateDirectory $Path
}

function Read-LaptopNativeConfig([string] $ConfigPath, [string] $SourceSha, [string] $ToolsSha, [string[]] $Roots) {
    if (-not $ConfigPath) { Refuse-LaptopNative 'PrivateConfigRequired' }
    $path = Resolve-LaptopNativePath $ConfigPath
    Assert-LaptopNativeSeparate $path $Roots
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { Refuse-LaptopNative 'PrivateConfigRequired' }
    try {
        Assert-LaptopTrialPrivatePath $path
        $config = Get-Content -Raw -Encoding UTF8 -LiteralPath $path | ConvertFrom-Json
        Assert-LaptopNativeConfig $config $SourceSha $ToolsSha $Roots
        return $config
    } catch {
        if ($_.Exception.Message -cmatch '^LaptopNative\.[A-Za-z0-9]+$') { throw }
        Refuse-LaptopNative 'PrivateConfigInvalid'
    }
}

function Assert-LaptopNativeConfig($Config, [string] $SourceSha, [string] $ToolsSha, [string[]] $Roots) {
    $required = @('schemaVersion','executionMode','backendSourceSha','toolsSha','purpose','expectedSqlServerName',
        'expectedSqlDatabaseName','expectedSqlProductMajorVersion','expectedSqlEdition','sqlConnectionStringFile',
        'httpsOrigin','certificatePath','certificatePasswordFile','stateRoot','schemaTarget','fixtureProfile','fixtureId')
    $optional = @('migrationConnectionStringFile','oracleConnectionStringFile','provisioningConnectionStringFile',
        'backupPath','maintenanceAcknowledgement','actorPasswordFile')
    $names = $Config.PSObject.Properties.Name
    if (@($required | Where-Object { $_ -cnotin $names }).Count -or
        @($names | Where-Object { $_ -cnotin ($required + $optional) }).Count) { Refuse-LaptopNative 'ConfigFieldsInvalid' }
    if ($Config.schemaVersion -isnot [int] -and $Config.schemaVersion -isnot [long]) { Refuse-LaptopNative 'ConfigVersionInvalid' }
    if ($Config.schemaVersion -ne 1 -or $Config.executionMode -cne 'LaptopNative') { Refuse-LaptopNative 'ConfigVersionInvalid' }
    if ($Config.backendSourceSha -cne $SourceSha -or $Config.toolsSha -cne $ToolsSha) { Refuse-LaptopNative 'ConfigPinMismatch' }
    if ($Config.expectedSqlProductMajorVersion -isnot [int] -and $Config.expectedSqlProductMajorVersion -isnot [long]) {
        Refuse-LaptopNative 'Sql2017DeveloperRequired'
    }
    if ($Config.expectedSqlProductMajorVersion -ne 14 -or $Config.expectedSqlEdition -cne 'Developer') {
        Refuse-LaptopNative 'Sql2017DeveloperRequired'
    }
    if ($Config.expectedSqlServerName -isnot [string] -or $Config.expectedSqlServerName -notmatch '\A[A-Za-z0-9][A-Za-z0-9_.\\-]{0,127}\z') {
        Refuse-LaptopNative 'SqlServerIdentityRequired'
    }
    $fixture = switch -CaseSensitive ($Config.purpose) {
        'Development' { if ($Config.schemaTarget -eq 23) { 'development-schema23' } }
        'Integration' {
            switch ($Config.schemaTarget) { 13 { 'schema13-live' }; 18 { 'schema18-catalog' }; 23 { 'schema23-security' } }
        }
    }
    if (($Config.schemaTarget -isnot [int] -and $Config.schemaTarget -isnot [long]) -or
        -not $fixture -or $Config.fixtureProfile -cne $fixture -or $Config.fixtureId -cnotmatch '\A[a-f0-9]{32}\z') {
        Refuse-LaptopNative 'FixtureSelectionInvalid'
    }
    $prefix = if ($Config.purpose -ceq 'Integration') { 'MyDmsVn_LaptopIT_' } else { 'MyDmsVn_LaptopDev_' }
    if ($Config.expectedSqlDatabaseName -cne ($prefix + $Config.fixtureId)) { Refuse-LaptopNative 'DatabasePurposeMismatch' }
    if ($Config.httpsOrigin -cnotmatch '\Ahttps://(?:localhost|127\.0\.0\.1|\[::1\]):[1-9][0-9]{0,4}\z' -or
        -not [Uri]::IsWellFormedUriString($Config.httpsOrigin, [UriKind]::Absolute)) { Refuse-LaptopNative 'LoopbackHttpsRequired' }
    foreach ($field in @('stateRoot','certificatePath','certificatePasswordFile','sqlConnectionStringFile',
        'migrationConnectionStringFile','oracleConnectionStringFile','provisioningConnectionStringFile','actorPasswordFile')) {
        if ($field -cin $names) {
            if ($Config.$field -isnot [string]) { Refuse-LaptopNative 'PrivateConfigInvalid' }
            Assert-LaptopNativeSeparate (Resolve-LaptopNativePath $Config.$field) $Roots
        }
    }
    $state = Resolve-LaptopNativePath $Config.stateRoot
    foreach ($field in @('certificatePath','certificatePasswordFile','sqlConnectionStringFile',
        'migrationConnectionStringFile','oracleConnectionStringFile','provisioningConnectionStringFile','actorPasswordFile')) {
        if ($field -cin $names) { Assert-LaptopNativeSeparate (Resolve-LaptopNativePath $Config.$field) @($state) }
    }
}

function Invoke-LaptopNativePreflight($Context, [string] $Scope, [string] $ConfigPath) {
    if (Test-Path -LiteralPath $Context.Output) { Refuse-LaptopNative 'OutputAlreadyExists' }
    if ($Scope -ceq 'Integration') {
        $config = Read-LaptopNativeConfig $ConfigPath $Context.SourceSha $Context.ToolsSha @($Context.Source, $Context.Tools, $Context.Output)
        Refuse-LaptopNative 'NativeSqlProviderUnavailable'
    }
    $mutex = New-LaptopNativeLock Output $Context.Output
    try {
        New-LaptopNativeOutput $Context.Output
        $receipt = [ordered] @{
            schemaVersion = 1; executionMode = 'LaptopNative'; scope = $Scope; status = 'PASS'
            backendSourceSha = $Context.SourceSha; toolsSha = $Context.ToolsSha
            windows = [Environment]::OSVersion.VersionString; sdk = $Context.Sdk
            profileSha256 = Get-LaptopNativeHash $Context.Profile; lockSha256 = Get-LaptopNativeHash $Context.Lock
        }
        Write-LaptopNativeReceipt (Join-Path $Context.Output 'environment.json') $receipt
        return $receipt
    } finally { $mutex.ReleaseMutex(); $mutex.Dispose() }
}

Export-ModuleMember -Function Assert-LaptopNativeMode, Get-LaptopNativeContext, Invoke-LaptopNativePreflight, Refuse-LaptopNative
