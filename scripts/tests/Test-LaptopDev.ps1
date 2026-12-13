[CmdletBinding()]
param(
    [ValidateSet('Admission', 'Publication', 'Fixtures', 'Lifecycle', 'All')] [string] $Group = 'All',
    [string] $MigratorAssembly
)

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

if ($Group -in @('Fixtures', 'All')) {
    $initialize = Join-Path $repo 'scripts/dev/Initialize-LaptopDatabase.ps1'
    Check (Test-Path -LiteralPath $initialize -PathType Leaf) 'native initialization entry exists'
    Refuses { & $initialize @inputArgs -ExecutionMode LaptopNative -Purpose Integration -SchemaTarget 17 -FixtureProfile schema17 -Action Create } 'FixtureSelectionInvalid'
    Refuses { & $initialize @inputArgs -ExecutionMode LaptopNative -Purpose Integration -SchemaTarget 23 -FixtureProfile development-schema23 -Action Seed } 'FixtureSelectionInvalid'
    Refuses { & $initialize @inputArgs -ExecutionMode LaptopNative -Purpose Integration -SchemaTarget 23 -FixtureProfile schema23-security -Action Create } 'PrivateConfigRequired'
    & $runtime {
        param($root, $check, $refuses)
        $config = Get-Content -Raw -LiteralPath (Join-Path $root 'scripts/dev/laptop-native.example.json') | ConvertFrom-Json
        $sha = 'c' * 40
        $config.backendSourceSha = $sha
        $config.toolsSha = $sha
        $config.expectedSqlServerName = 'test.example'
        $config.fixtureId = 'a' * 32
        $config.expectedSqlDatabaseName = 'MyDmsVn_LaptopIT_' + $config.fixtureId
        $config.stateRoot = Join-Path $env:TEMP ('test-state-' + $config.fixtureId)
        Assert-LaptopNativeConfig $config $sha $sha @($root)
        & $check $true 'explicit owned SQL2017 scenario passes offline configuration admission'
        $config.expectedSqlDatabaseName = 'MyDmsVn_LaptopTrial'
        & $refuses { Assert-LaptopNativeConfig $config $sha $sha @($root) } 'DatabasePurposeMismatch'
        $config.expectedSqlDatabaseName = 'MyDmsVn_LaptopIT_' + $config.fixtureId
        $config.expectedSqlProductMajorVersion = 16
        & $refuses { Assert-LaptopNativeConfig $config $sha $sha @($root) } 'Sql2017DeveloperRequired'
        $config.expectedSqlProductMajorVersion = 14
        $config.sqlTlsMode = 'EncryptedLoopback'
        Assert-LaptopNativeConfig $config $sha $sha @($root)
        & $check $true 'explicit Integration scope accepts the encrypted loopback policy'
        $config.purpose = 'Development'
        $config.fixtureProfile = 'development-schema23'
        $config.expectedSqlDatabaseName = 'MyDmsVn_LaptopDev_' + $config.fixtureId
        Assert-LaptopNativeConfig $config $sha $sha @($root)
        & $check $true 'explicit Development scope accepts the encrypted loopback policy'
        $originalCi = [Environment]::GetEnvironmentVariable('CI')
        try {
            [Environment]::SetEnvironmentVariable('CI', 'true')
            & $refuses { Assert-LaptopNativeConfig $config $sha $sha @($root) } 'SqlTlsPolicyScopeRefused'
            $config.sqlTlsMode = 'Verified'
            Assert-LaptopNativeConfig $config $sha $sha @($root)
            & $check $true 'CI marker leaves Verified admission available'
        } finally { [Environment]::SetEnvironmentVariable('CI', $originalCi) }
        $config.sqlTlsMode = 'EncryptedLoopback'
        $config.purpose = 'Integration'
        $config.fixtureProfile = 'schema23-security'
        $config.expectedSqlDatabaseName = 'MyDmsVn_LaptopIT_' + $config.fixtureId
        $config.httpsOrigin = 'http://localhost:50443'
        & $refuses { Assert-LaptopNativeConfig $config $sha $sha @($root) } 'LoopbackHttpsRequired'
    } $repo ${function:Check} ${function:Refuses}
    Check (-not (Test-Path -LiteralPath $output)) 'fixture refusals left no output'
}

if ($Group -in @('Lifecycle', 'All')) {
    $start = Join-Path $repo 'scripts/dev/Start-LaptopBackend.ps1'
    $stop = Join-Path $repo 'scripts/dev/Stop-LaptopBackend.ps1'
    Check ((Test-Path -LiteralPath $start) -and (Test-Path -LiteralPath $stop)) 'native lifecycle entry points exist'
    Refuses { & $start @inputArgs -ExecutionMode LaptopNative } 'PrivateConfigRequired'
    Refuses { & $stop -ExecutionMode LaptopNative -SourceSha $source -ToolsSha $source -OutputPath $output } 'PrivateConfigRequired'
    $marker = [Guid]::NewGuid().ToString('N')
    & $runtime {
        param($check, $refuses, $id, $scratch)
        $self = Get-LaptopTrialObservedProcess $PID ('a' * 64)
        try {
            & $refuses { Assert-LaptopNativeLaunchMatch @{ path = $self.executablePath; token = $id; notBeforeTicks = '0' } $self } 'ForeignHostProcess'
            & $check (-not $self.process.HasExited) 'foreign process remains alive'
        } finally { $self.process.Dispose() }
        New-LaptopNativeOutput $scratch
        $manifest = Join-Path $scratch 'publication.json'
        $seal = Join-Path $scratch 'publication.bin'
        $stateRoot = Join-Path $scratch 'state'
        $stateFile = Join-Path $stateRoot 'laptop-native.bin'
        $pfx = Join-Path $scratch 'host.pfx'
        $password = Join-Path $scratch 'pfx.password'
        $state = [pscustomobject] @{
            schemaVersion = 1; stateRoot = $stateRoot; ownerSid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
            deploymentEpoch = $id; signingKey = $id; auditInitialized = $false; launch = $null
        }
        try {
            & $refuses { Read-LaptopNativeTls @{ certificatePath = $pfx; certificatePasswordFile = $password } } 'CertificateFileRequired'
            Write-LaptopTrialPrivateBytes $pfx ([byte[]] @(1)) -CreateOnly
            & $refuses { Read-LaptopNativeTls @{ certificatePath = $pfx; certificatePasswordFile = $password } } 'CertificatePasswordFileRequired'
            Write-LaptopTrialPrivateBytes $password ([Text.Encoding]::UTF8.GetBytes('sample')) -CreateOnly
            & $refuses { Read-LaptopNativeTls @{ certificatePath = $pfx; certificatePasswordFile = $password; httpsOrigin = 'https://localhost:50443' } } 'CertificateInvalid'
            & $refuses { Set-LaptopNativeHostPfx $pfx ([byte[]] @(2)) -Running } 'StopHostBeforeCertificateRenewal'
            & $check ([IO.File]::ReadAllBytes($pfx)[0] -eq 1) 'running Host retains its active certificate'
            Set-LaptopNativeHostPfx $pfx ([byte[]] @(2))
            & $check ([IO.File]::ReadAllBytes($pfx)[0] -eq 2) 'stopped Host accepts the checked replacement PFX'
            $rsa = [Security.Cryptography.RSA]::Create(2048)
            try {
                $request = [Security.Cryptography.X509Certificates.CertificateRequest]::new('CN=localhost', $rsa,
                    [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pkcs1)
                $now = [DateTimeOffset]::UtcNow
                $expired = $request.CreateSelfSigned($now.AddDays(-2), $now.AddDays(-1))
                try { Write-LaptopTrialPrivateBytes $pfx ($expired.Export('Pfx', 'sample')) }
                finally { $expired.Dispose() }
            } finally { $rsa.Dispose() }
            & $refuses { Read-LaptopNativeTls @{ certificatePath = $pfx; certificatePasswordFile = $password; httpsOrigin = 'https://localhost:50443' } } 'CertificateExpired'
            Write-LaptopNativeReceipt $manifest @{ source = $id }
            Write-LaptopTrialProtectedJson $seal @{ sha256 = Get-LaptopNativeHash $manifest; outputPath = $scratch } -CreateOnly
            $inventory = @(Get-LaptopNativeInventory $scratch | Sort-Object path)
            [Array]::Reverse($inventory)
            Assert-LaptopNativeInventory $scratch $inventory
            & $check $true 'artifact admission accepts the recorded inventory in either PowerShell sort order'
            [IO.File]::AppendAllText($manifest, ' ')
            & $refuses { Read-LaptopNativePublication $scratch ('a' * 40) ('b' * 40) } 'PublicationSealMismatch'

            & $refuses {
                Publish-LaptopNativeInitialState $state {
                    param($path, $value)
                    Write-LaptopTrialProtectedJson $path $value -CreateOnly
                    Refuse-LaptopNative 'InjectedInitialStateWriteFailure'
                }
            } 'InjectedInitialStateWriteFailure'
            & $check ($null -eq (Read-LaptopNativeState $stateRoot)) 'failed first state write leaves no live root'
            & $check (@(Get-ChildItem -LiteralPath $scratch -Directory -Force).Count -eq 0) 'failed first state write removes its staging directory'
            Publish-LaptopNativeInitialState $state
            $retained = Read-LaptopNativeState $stateRoot
            & $check (($retained.deploymentEpoch -ceq $id) -and ($retained.signingKey -ceq $id)) 'first state write can be retried with a readable protected binding'
            $state.signingKey = 'replacement'
            $occupied = $false
            try { Publish-LaptopNativeInitialState $state } catch [IO.IOException] { $occupied = $true }
            & $check ($occupied -and ((Read-LaptopNativeState $stateRoot).signingKey -ceq $id)) 'initial publication preserves an existing protected state'
            [IO.File]::Delete($stateFile)
            & $refuses { Read-LaptopNativeState $stateRoot } 'NativeStateUnavailable'
            & $check (Test-Path -LiteralPath $stateRoot -PathType Container) 'unknown existing directory is retained'
        } finally {
            [IO.File]::Delete($password)
            [IO.File]::Delete($pfx)
            if (Test-Path -LiteralPath $stateRoot) {
                [IO.File]::Delete($stateFile)
                [IO.Directory]::Delete($stateRoot)
            }
            [IO.File]::Delete($manifest)
            [IO.File]::Delete($seal)
            [IO.Directory]::Delete($scratch)
        }
    } ${function:Check} ${function:Refuses} $marker $output
}

if ($MigratorAssembly) {
    & $runtime {
        param($path, $check)
        $path = Resolve-LaptopNativePath $path
        $directory = Split-Path -Parent $path
        $tool = Get-LaptopNativeDotNet
        function Invoke-MigratorGuard($arguments, $settings) {
            return Invoke-LaptopNativeProcess (New-LaptopNativeProcessInfo $tool (@($path) + $arguments) $directory $settings) 15
        }
        $capability = Invoke-MigratorGuard @('--describe-laptop-native-development-loopback-sql') @{}
        & $check ($capability.ExitCode -eq 0 -and $capability.Output -ceq 'LaptopNative.DevelopmentEncryptedLoopbackSql.v1') 'exact migrator advertises Development loopback support'
        $legacy = Invoke-MigratorGuard @('--describe-laptop-native-loopback-sql') @{}
        & $check ($legacy.ExitCode -eq 0 -and $legacy.Output -ceq 'LaptopNative.EncryptedLoopbackSql.v1') 'existing Integration capability remains available'
        $fixture = '8' * 32
        $settings = @{
            VPS07B_OPERATOR_APPROVAL = 'approved-maintenance-and-verified-backup'
            VPS07B_LAPTOP_NATIVE_FIXTURE_ID = $fixture; VPS07B_LAPTOP_NATIVE_SOURCE_SHA = '9' * 40
            VPS07B_LAPTOP_NATIVE_SQL_SERVER = 'synthetic'; VPS07B_LAPTOP_NATIVE_PURPOSE = 'Development'
        }
        $connection = "Server=tcp:127.0.0.1,65535;Database=MyDmsVn_LaptopDev_$fixture;User ID=fixture;Password=synthetic;Encrypt=True;TrustServerCertificate=True;Connect Timeout=1"
        $settings.VPS07B_SQL_CONNECTION_STRING = $connection
        $ordinary = Invoke-MigratorGuard @('migrate', 'schema23') $settings
        & $check ($ordinary.ExitCode -ne 0 -and $ordinary.Error.Contains('Migration.VerifiedSqlTlsRequired')) 'ordinary migrator requires Verified TLS without explicit native opt-in'
        $settings.VPS07B_LAPTOP_NATIVE_SQL_TLS = 'EncryptedLoopback'
        foreach ($marker in @('CI', 'GITHUB_ACTIONS')) {
            $settings[$marker] = 'true'
            $refusal = Invoke-MigratorGuard @('migrate', 'schema23') $settings
            & $check ($refusal.ExitCode -ne 0 -and $refusal.Error.Contains('Migration.NativeLoopbackSqlScopeRefused')) "migrator rejects native TLS policy with $marker marker"
            $settings.Remove($marker)
        }
        $settings.VPS07B_SQL_CONNECTION_STRING = $connection.Replace('MyDmsVn_LaptopDev_' + $fixture, 'MyDmsVn_LaptopTrial')
        $trial = Invoke-MigratorGuard @('migrate', 'schema23') $settings
        & $check ($trial.ExitCode -ne 0 -and $trial.Error.Contains('Migration.NativeLoopbackSqlScopeRefused')) 'migrator rejects the B database in native loopback mode'
        $settings.VPS07B_SQL_CONNECTION_STRING = $connection.Replace('127.0.0.1', 'localhost')
        $endpoint = Invoke-MigratorGuard @('migrate', 'schema23') $settings
        & $check ($endpoint.ExitCode -ne 0 -and $endpoint.Error.Contains('Migration.NativeLoopbackSqlScopeRefused')) 'migrator requires a literal TCP loopback address'
        $settings.VPS07B_SQL_CONNECTION_STRING = $connection.Replace('Encrypt=True', 'Encrypt=False')
        $unencrypted = Invoke-MigratorGuard @('migrate', 'schema23') $settings
        & $check ($unencrypted.ExitCode -ne 0 -and $unencrypted.Error.Contains('Migration.VerifiedSqlTlsRequired')) 'migrator requires encrypted SQL even with explicit native opt-in'
    } $MigratorAssembly ${function:Check}
}

if ($script:passed -eq 0) { throw "No tests executed for $Group." }
Write-Output "LaptopNative $Group passed=$script:passed failed=0 skipped=0"
