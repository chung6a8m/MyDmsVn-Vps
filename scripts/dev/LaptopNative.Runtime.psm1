Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$script:ToolsRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$script:HostName = 'MyDmsVn.Server.AspNetCoreHost'
$script:SdkVersion = '10.0.405'
Import-Module (Join-Path (Split-Path -Parent $PSScriptRoot) 'laptop-trial/LaptopTrial.Runtime.psm1') -DisableNameChecking
. (Join-Path $PSScriptRoot 'LaptopNative.Sql.ps1')
. (Join-Path $PSScriptRoot 'LaptopNative.Lifecycle.ps1')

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

function New-LaptopNativeProcessInfo([string] $Executable, [string[]] $Arguments, [string] $Directory, [hashtable] $Settings) {
    $info = New-LaptopTrialProcessStartInfo $Executable $Arguments $Directory @{}
    $ambient = @('SystemRoot','WINDIR','SystemDrive','COMSPEC','PATH','PATHEXT','USERPROFILE','LOCALAPPDATA','APPDATA',
        'ProgramFiles','ProgramFiles(x86)','ProgramW6432','ProgramData','ALLUSERSPROFILE','CommonProgramFiles',
        'TEMP','TMP','HOMEDRIVE','HOMEPATH','USERNAME','USERDOMAIN','NUMBER_OF_PROCESSORS','PROCESSOR_ARCHITECTURE',
        'PROCESSOR_IDENTIFIER','PROCESSOR_LEVEL','PROCESSOR_REVISION')
    foreach ($key in @($info.EnvironmentVariables.Keys)) {
        if ($ambient -inotcontains $key) { $info.EnvironmentVariables.Remove($key) }
    }
    foreach ($key in $Settings.Keys) { $info.EnvironmentVariables[$key] = [string] $Settings[$key] }
    return $info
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
    $info = New-LaptopNativeProcessInfo $exe $Arguments $Directory @{}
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
        'backupVerificationConnectionStringFile','backupPath','maintenanceAcknowledgement','actorPasswordFile','sqlTlsMode')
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
    if (($Config.schemaTarget -isnot [int] -and $Config.schemaTarget -isnot [long]) -or
        $Config.fixtureId -cnotmatch '\A[a-f0-9]{32}\z') {
        Refuse-LaptopNative 'FixtureSelectionInvalid'
    }
    Assert-LaptopNativeFixtureSelection $Config.purpose $Config.schemaTarget $Config.fixtureProfile
    if ('sqlTlsMode' -cin $names -and ($Config.sqlTlsMode -isnot [string] -or
        $Config.sqlTlsMode -cnotin @('Verified', 'EncryptedLoopback') -or
        ($Config.sqlTlsMode -ceq 'EncryptedLoopback' -and ($env:CI -ieq 'true' -or $env:GITHUB_ACTIONS -ieq 'true')))) {
        Refuse-LaptopNative 'SqlTlsPolicyScopeRefused'
    }
    $prefix = if ($Config.purpose -ceq 'Integration') { 'MyDmsVn_LaptopIT_' } else { 'MyDmsVn_LaptopDev_' }
    if ($Config.expectedSqlDatabaseName -cne ($prefix + $Config.fixtureId)) { Refuse-LaptopNative 'DatabasePurposeMismatch' }
    if ($Config.httpsOrigin -cnotmatch '\Ahttps://(?:localhost|127\.0\.0\.1|\[::1\]):[1-9][0-9]{0,4}\z' -or
        -not [Uri]::IsWellFormedUriString($Config.httpsOrigin, [UriKind]::Absolute)) { Refuse-LaptopNative 'LoopbackHttpsRequired' }
    foreach ($field in @('stateRoot','certificatePath','certificatePasswordFile','sqlConnectionStringFile',
        'migrationConnectionStringFile','oracleConnectionStringFile','provisioningConnectionStringFile',
        'backupVerificationConnectionStringFile','actorPasswordFile')) {
        if ($field -cin $names) {
            if ($Config.$field -isnot [string]) { Refuse-LaptopNative 'PrivateConfigInvalid' }
            Assert-LaptopNativeSeparate (Resolve-LaptopNativePath $Config.$field) $Roots
        }
    }
    $state = Resolve-LaptopNativePath $Config.stateRoot
    foreach ($field in @('certificatePath','certificatePasswordFile','sqlConnectionStringFile',
        'migrationConnectionStringFile','oracleConnectionStringFile','provisioningConnectionStringFile',
        'backupVerificationConnectionStringFile','actorPasswordFile')) {
        if ($field -cin $names) { Assert-LaptopNativeSeparate (Resolve-LaptopNativePath $Config.$field) @($state) }
    }
}

function Invoke-LaptopNativePreflight($Context, [string] $Scope, [string] $ConfigPath, [string] $PublicationPath) {
    if (Test-Path -LiteralPath $Context.Output) { Refuse-LaptopNative 'OutputAlreadyExists' }
    $sql = $null
    if ($Scope -ceq 'Integration') {
        if (-not $PublicationPath) { Refuse-LaptopNative 'PublicationPathRequired' }
        $publicationRoot = Resolve-LaptopNativePath $PublicationPath
        Assert-LaptopNativeSeparate $publicationRoot @($Context.Source, $Context.Tools, $Context.Output)
        $config = Read-LaptopNativeConfig $ConfigPath $Context.SourceSha $Context.ToolsSha @($Context.Source, $Context.Tools, $Context.Output, $publicationRoot)
        $null = Read-LaptopNativeTls $config
        $database = New-LaptopNativeLock Database (Get-LaptopNativeDatabaseKey $config)
        $publicationLock = $null
        try {
            $publicationLock = New-LaptopNativeLock Output $publicationRoot
            $publication = Read-LaptopNativePublication $publicationRoot $Context.SourceSha $Context.ToolsSha
            $fixture = Read-LaptopNativeFixture $publication
            $verified = Invoke-LaptopNativeSql $Context $publication $ConfigPath $config AdmitRuntime
            Assert-LaptopNativePreparation $config $publication $fixture $verified
            $state = Read-LaptopNativeState (Resolve-LaptopNativePath $config.stateRoot)
            if ($null -ne $state) {
                Assert-LaptopNativeStateBinding $state (Get-LaptopNativeBinding $config $verified.sql)
                if ($state.auditInitialized) {
                    Assert-LaptopTrialPrivatePath (Join-Path $state.stateRoot 'audit')
                    Assert-LaptopTrialPrivatePath (Join-Path $state.stateRoot 'audit/security.jsonl')
                }
            }
            $sql = $verified.sql
        } finally {
            if ($null -ne $publicationLock) { $publicationLock.ReleaseMutex(); $publicationLock.Dispose() }
            $database.ReleaseMutex(); $database.Dispose()
        }
    }
    $mutex = New-LaptopNativeLock Output $Context.Output
    try {
        New-LaptopNativeOutput $Context.Output
        $receipt = [ordered] @{
            schemaVersion = 1; executionMode = 'LaptopNative'; scope = $Scope; status = 'PASS'
            backendSourceSha = $Context.SourceSha; toolsSha = $Context.ToolsSha
            windows = [Environment]::OSVersion.VersionString; sdk = $Context.Sdk
            profileSha256 = Get-LaptopNativeHash $Context.Profile; lockSha256 = Get-LaptopNativeHash $Context.Lock
            sql = $sql
        }
        Write-LaptopNativeReceipt (Join-Path $Context.Output 'environment.json') $receipt
        return $receipt
    } finally { $mutex.ReleaseMutex(); $mutex.Dispose() }
}

function Get-LaptopNativeHostProperties {
    return @('-p:ExecutionMode=LaptopNative', '-p:Configuration=Release', '-p:RuntimeIdentifier=win-x64',
        '-p:SelfContained=false', '-p:PublishProfile=LaptopWinX64', '-p:Vps04Server=true', '-p:Vps06bMediator=true')
}

function Assert-LaptopNativeHostProperties([string[]] $Flags) {
    foreach ($expected in (Get-LaptopNativeHostProperties)) {
        $key = $expected.Split('=')[0]
        $actual = @($Flags | Where-Object { $_ -ilike "$key=*" })
        if ($actual.Count -ne 1 -or $actual[0] -cne $expected) { Refuse-LaptopNative 'UnsafeHostPublishArguments' }
    }
}

function Get-LaptopNativePublishProperties($Context, [string[]] $Flags) {
    Assert-LaptopNativeHostProperties $Flags
    $properties = 'PublishProfile,PublishProfileFullPath,PublishProfileImported,Configuration,RuntimeIdentifier,SelfContained,NuGetLockFilePath,ProjectAssetsFile,TargetFramework,Vps04Server,Vps06bMediator,ExecutionMode,UseAppHost'
    $result = Invoke-LaptopNativeCommand dotnet (@('msbuild', $Context.Project, '-nologo', "-getProperty:$properties") + $Flags) $Context.HostDirectory
    if ($result.ExitCode -ne 0) { Refuse-LaptopNative 'HostEvaluationFailed' }
    $effective = ($result.Output | ConvertFrom-Json).Properties
    if ($effective.PublishProfile -cne 'LaptopWinX64' -or $effective.PublishProfileImported -ine 'true' -or
        $effective.Configuration -cne 'Release' -or $effective.RuntimeIdentifier -cne 'win-x64' -or
        $effective.SelfContained -cne 'false' -or $effective.TargetFramework -cne 'net10.0' -or
        $effective.Vps04Server -cne 'true' -or $effective.Vps06bMediator -cne 'true' -or
        $effective.ExecutionMode -cne 'LaptopNative' -or $effective.UseAppHost -ine 'true' -or
        (Resolve-LaptopNativePath $effective.PublishProfileFullPath) -ine $Context.Profile -or
        (Resolve-LaptopNativePath $effective.NuGetLockFilePath) -ine $Context.Lock) {
        Refuse-LaptopNative 'EffectiveHostProfileMismatch'
    }
    return $effective
}

function Assert-LaptopNativeRestoreAssets([string] $Path, [string] $Project) {
    $null = Resolve-LaptopNativePath $Path
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { Refuse-LaptopNative 'HostRestoreGraphMismatch' }
    $assets = Get-Content -Raw -LiteralPath $Path | ConvertFrom-Json
    if ('net10.0/win-x64' -cnotin $assets.targets.PSObject.Properties.Name -or
        $assets.project.restore.projectPath -ine $Project) { Refuse-LaptopNative 'HostRestoreGraphMismatch' }
}

function Get-LaptopNativeInventory([string] $Root) {
    if (-not (Test-Path -LiteralPath $Root -PathType Container)) { Refuse-LaptopNative 'ArtifactDirectoryMissing' }
    $items = [Collections.Generic.Stack[string]]::new()
    $items.Push((Resolve-LaptopNativePath $Root))
    while ($items.Count) {
        foreach ($item in (Get-ChildItem -Force -LiteralPath $items.Pop() | Sort-Object Name)) {
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { Refuse-LaptopNative 'ReparsePointRefused' }
            if ($item.PSIsContainer) { $items.Push($item.FullName); continue }
            [pscustomobject] @{
                path = $item.FullName.Substring($Root.Length + 1).Replace('\', '/')
                bytes = $item.Length; sha256 = Get-LaptopNativeHash $item.FullName
            }
        }
    }
}

function Assert-LaptopNativeHostArtifacts([string] $Root) {
    $required = @('.dll','.exe','.runtimeconfig.json','.deps.json') | ForEach-Object { $script:HostName + $_ }
    foreach ($file in $required) {
        if (-not (Test-Path -LiteralPath (Join-Path $Root $file) -PathType Leaf)) { Refuse-LaptopNative 'HostArtifactMissing' }
    }
    $runtime = (Get-Content -Raw -LiteralPath (Join-Path $Root ($script:HostName + '.runtimeconfig.json')) | ConvertFrom-Json).runtimeOptions
    $deps = Get-Content -Raw -LiteralPath (Join-Path $Root ($script:HostName + '.deps.json')) | ConvertFrom-Json
    if ($runtime.tfm -cne 'net10.0' -or $null -ne $runtime.PSObject.Properties['includedFrameworks'] -or
        @('Microsoft.NETCore.App', 'Microsoft.AspNetCore.App' | Where-Object { $_ -cnotin $runtime.frameworks.name }).Count -or
        $deps.runtimeTarget.name -cnotmatch '/win-x64$' -or
        (Test-Path -LiteralPath (Join-Path $Root 'coreclr.dll'))) { Refuse-LaptopNative 'HostArtifactRuntimeMismatch' }
    $stream = [IO.File]::OpenRead((Join-Path $Root ($script:HostName + '.exe')))
    $reader = [IO.BinaryReader]::new($stream)
    try {
        if ($reader.ReadUInt16() -ne 0x5a4d) { Refuse-LaptopNative 'HostAppHostArchitectureMismatch' }
        $stream.Position = 0x3c
        $stream.Position = $reader.ReadUInt32()
        if ($reader.ReadUInt32() -ne 0x4550 -or $reader.ReadUInt16() -ne 0x8664) {
            Refuse-LaptopNative 'HostAppHostArchitectureMismatch'
        }
    } finally { $reader.Dispose() }
}

function Invoke-LaptopNativePublish($Context) {
    $sourceLock = New-LaptopNativeLock Build $Context.Source
    $outputLock = $null
    try {
        $outputLock = New-LaptopNativeLock Output $Context.Output
        if (Test-Path -LiteralPath $Context.Output) { Refuse-LaptopNative 'OutputAlreadyExists' }
        $profileHash = Get-LaptopNativeHash $Context.Profile
        $lockHash = Get-LaptopNativeHash $Context.Lock
        $build = Join-Path $Context.Output 'build'
        $target = Join-Path $Context.Output 'host'
        $graphTargets = Resolve-LaptopNativePath (Join-Path $PSScriptRoot 'LaptopNative.HostGraph.targets')
        $graphHash = Get-LaptopNativeHash $graphTargets
        $nugetConfig = Resolve-LaptopNativePath (Join-Path $Context.Source 'NuGet.config')
        # Isolate every project's bin/obj from Default builds and from the auxiliary graphs.
        $flags = (Get-LaptopNativeHostProperties) + @("-p:ArtifactsPath=$build", '-nodeReuse:false',
            "-p:DirectoryBuildTargetsPath=$(Join-Path $Context.Source 'Directory.Build.targets')",
            "-p:CustomBeforeMicrosoftCommonTargets=$graphTargets", "-p:LaptopNativeRootProject=$($Context.Project)")
        $effective = Get-LaptopNativePublishProperties $Context $flags
        if (-not (Resolve-LaptopNativePath $effective.ProjectAssetsFile).StartsWith($build + '\', [StringComparison]::OrdinalIgnoreCase)) {
            Refuse-LaptopNative 'HostRestoreGraphNotIsolated'
        }
        $projectGuard = Test-Path -LiteralPath (Join-Path $Context.HostDirectory 'LaptopNative.Publish.targets') -PathType Leaf
        if ($projectGuard) {
            $guard = Invoke-LaptopNativeCommand dotnet (@('msbuild', $Context.Project, '-nologo', '-t:ValidateLaptopNativePublication') + $flags) $Context.HostDirectory
            if ($guard.ExitCode -ne 0) { Refuse-LaptopNative 'HostProjectGuardFailed' }
        }
        New-LaptopNativeOutput $Context.Output
        Assert-LaptopNativeHostProperties $flags
        $restore = Invoke-LaptopNativeCommand dotnet (@('restore', $Context.Project, '--locked-mode', '--configfile', $nugetConfig, '-v', 'minimal') + $flags) $Context.HostDirectory 600
        if ($restore.ExitCode -ne 0) { Refuse-LaptopNative 'HostLockedRestoreFailed' }
        Assert-LaptopNativeRestoreAssets $effective.ProjectAssetsFile $Context.Project
        $assetsHash = Get-LaptopNativeHash $effective.ProjectAssetsFile
        Assert-LaptopNativeHostProperties $flags
        $publish = Invoke-LaptopNativeCommand dotnet (@('publish', $Context.Project, '-c', 'Release', '-f', 'net10.0', '--no-restore', '-warnaserror', '-o', $target) + $flags) $Context.HostDirectory 900
        if ($publish.ExitCode -ne 0) { Refuse-LaptopNative 'HostPublishFailed' }
        if ((Get-LaptopNativeHash $effective.ProjectAssetsFile) -cne $assetsHash -or
            (Get-LaptopNativeHash $Context.Lock) -cne $lockHash -or (Get-LaptopNativeHash $Context.Profile) -cne $profileHash -or
            (Get-LaptopNativeHash $graphTargets) -cne $graphHash) {
            Refuse-LaptopNative 'HostBuildInputsChanged'
        }
        Assert-LaptopNativeCheckout $Context.Source $Context.SourceSha Source -CheckClean
        if ($Context.Tools -ine $Context.Source) { Assert-LaptopNativeCheckout $Context.Tools $Context.ToolsSha Tools -CheckClean }
        $files = @(Get-LaptopNativeInventory $target | Sort-Object path)
        Assert-LaptopNativeHostArtifacts $target
        $manifest = [ordered] @{
            schemaVersion = 1; kind = 'MyDmsVn.LaptopNative.Host'; executionMode = 'LaptopNative'
            backendSourceSha = $Context.SourceSha; toolsSha = $Context.ToolsSha; sdk = $Context.Sdk
            profile = $effective.PublishProfile; configuration = $effective.Configuration; rid = $effective.RuntimeIdentifier
            selfContained = $false; projectGuard = [bool] $projectGuard
            toolsGraphSha256 = $graphHash
            profilePath = $Context.Profile.Substring($Context.Source.Length + 1).Replace('\', '/')
            profileSha256 = $profileHash; lockPath = $Context.Lock.Substring($Context.Source.Length + 1).Replace('\', '/')
            lockSha256 = $lockHash; restoreAssetsSha256 = $assetsHash; files = $files
        }
        $manifestPath = Join-Path $Context.Output 'publication.json'
        Write-LaptopNativeReceipt $manifestPath $manifest
        $publicationHash = Get-LaptopNativeHash $manifestPath
        $verification = [ordered] @{
            schemaVersion = 1; executionMode = 'LaptopNative'; backendSourceSha = $Context.SourceSha; toolsSha = $Context.ToolsSha
            windows = [Environment]::OSVersion.VersionString; sdk = $Context.Sdk; effectiveProfile = $manifest.profile
            profileSha256 = $profileHash; lockSha256 = $lockHash; publicationSha256 = $publicationHash
            configuration = $manifest.configuration; rid = $manifest.rid; selfContained = $false; artifacts = $files
            checks = @(
                @{ scenario = 'HostLockedRestore'; status = 'PASS'; exitCode = $restore.ExitCode }
                @{ scenario = 'HostPublication'; status = 'PASS'; exitCode = $publish.ExitCode }
                @{ scenario = 'NativeSql'; status = 'NOT_RUN'; reason = 'Host publication is SQL-free.' }
                @{ scenario = 'B'; status = 'NOT_REQUESTED' }
            )
        }
        Write-LaptopNativeReceipt (Join-Path $Context.Output 'laptop-verification.json') $verification
        Write-LaptopTrialProtectedJson (Join-Path $Context.Output 'publication.bin') @{
            sha256 = $publicationHash; outputPath = $Context.Output
        } -CreateOnly
        return $manifest
    } finally {
        if ($null -ne $outputLock) { $outputLock.ReleaseMutex(); $outputLock.Dispose() }
        $sourceLock.ReleaseMutex(); $sourceLock.Dispose()
    }
}

Export-ModuleMember -Function Assert-LaptopNativeMode, Get-LaptopNativeContext, Invoke-LaptopNativePreflight,
    Invoke-LaptopNativePublish, Assert-LaptopNativeFixtureSelection, Invoke-LaptopNativeDatabaseAction,
    Start-LaptopNativeHost, Stop-LaptopNativeHost, Refuse-LaptopNative
