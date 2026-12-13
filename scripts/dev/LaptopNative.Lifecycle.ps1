function Get-LaptopNativeTextHash([string] $Value) {
    $hash = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($hash.ComputeHash([Text.Encoding]::UTF8.GetBytes($Value))).Replace('-', '').ToLowerInvariant() }
    finally { $hash.Dispose() }
}

function Get-LaptopNativeDatabaseKey($Config) {
    return $Config.expectedSqlServerName.ToUpperInvariant() + '|' + $Config.expectedSqlDatabaseName
}

function Get-LaptopNativeReservation([string] $Kind, [string] $Key) {
    $root = Resolve-LaptopNativePath (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'MyDmsVn-Vps/LaptopNativeBindings')
    return (Join-Path $root ($Kind + '-' + (Get-LaptopNativeTextHash $Key) + '.bin'))
}

function Read-LaptopNativeState([string] $StateRoot) {
    if (-not (Test-Path -LiteralPath $StateRoot)) { return $null }
    try {
        $state = Read-LaptopTrialProtectedJson (Join-Path $StateRoot 'laptop-native.bin')
        if ($state.schemaVersion -ne 1 -or $state.stateRoot -ine $StateRoot -or
            $state.ownerSid -cne [Security.Principal.WindowsIdentity]::GetCurrent().User.Value) {
            Refuse-LaptopNative 'StateBindingMismatch'
        }
        return $state
    } catch {
        if ($_.Exception.Message -cmatch '^LaptopNative\.[A-Za-z0-9]+$') { throw }
        Refuse-LaptopNative 'NativeStateUnavailable'
    }
}

function Save-LaptopNativeState($State) {
    Write-LaptopTrialProtectedJson (Join-Path $State.stateRoot 'laptop-native.bin') $State
}

function Publish-LaptopNativeInitialState($State, [scriptblock] $WriteState = {
    param($Path, $Value)
    Write-LaptopTrialProtectedJson $Path $Value -CreateOnly
}) {
    $parent = Split-Path -Parent $State.stateRoot
    $stage = Join-Path $parent ('.laptop-native-state-' + [Guid]::NewGuid().ToString('N'))
    New-LaptopTrialPrivateDirectory $stage
    $file = Join-Path $stage 'laptop-native.bin'
    try {
        & $WriteState $file $State
        # Publish the DPAPI record and its directory together on the same volume.
        [IO.Directory]::Move($stage, $State.stateRoot)
    } catch {
        # Only this attempt's known staging resources are eligible for cleanup.
        try {
            Assert-LaptopTrialPrivatePath $stage
            [IO.File]::Delete($file)
            [IO.Directory]::Delete($stage)
        } catch { }
        throw
    }
}

function Read-LaptopNativeTls($Config) {
    if (-not (Test-Path -LiteralPath $Config.certificatePath -PathType Leaf)) { Refuse-LaptopNative 'CertificateFileRequired' }
    if (-not (Test-Path -LiteralPath $Config.certificatePasswordFile -PathType Leaf)) { Refuse-LaptopNative 'CertificatePasswordFileRequired' }
    $inventory = Invoke-LaptopNativeCommand dotnet @('--list-runtimes') (Split-Path -Parent (Get-LaptopNativeDotNet))
    if ($inventory.ExitCode -ne 0) { Refuse-LaptopNative 'RuntimeInventoryUnavailable' }
    try { Assert-LaptopTrialRuntimeInventory @($inventory.Output -split '\r?\n') }
    catch { Refuse-LaptopNative 'Net10RuntimesRequired' }
    foreach ($framework in @('Microsoft.NETCore.App', 'Microsoft.AspNetCore.App')) {
        $pattern = '^' + [regex]::Escape($framework) + ' (10\.0\.[0-9]+) \['
        $versions = @($inventory.Output -split '\r?\n' | ForEach-Object {
            if ($_ -cmatch $pattern) { [version] $Matches[1] }
        } | Where-Object { $_ -ge [version] '10.0.16' })
        if ($versions.Count -eq 0) { Refuse-LaptopNative 'ServicedNet10RuntimesRequired' }
    }
    $password = Read-LaptopNativeSecret $Config.certificatePasswordFile
    try {
        $bytes = Read-LaptopTrialServerCertificate ([pscustomobject] @{
            certificatePath = $Config.certificatePath; certificatePassword = $password; origin = $Config.httpsOrigin
        }) -ReportValidity
        return [pscustomobject] @{ Pfx = [byte[]] $bytes; Password = $password }
    } catch {
        $match = [regex]::Match($_.Exception.Message, '^LaptopTrial\.(Certificate[A-Za-z]+|PrivateAclRequired)$')
        if ($match.Success) { Refuse-LaptopNative $match.Groups[1].Value }
        Refuse-LaptopNative 'CertificateInvalid'
    }
}

function Set-LaptopNativeHostPfx([string] $Path, [byte[]] $CheckedBytes, [switch] $Running) {
    if (Test-Path -LiteralPath $Path) {
        Assert-LaptopTrialPrivatePath $Path
        if ([Convert]::ToBase64String([IO.File]::ReadAllBytes($Path)) -ceq [Convert]::ToBase64String($CheckedBytes)) { return }
        if ($Running) { Refuse-LaptopNative 'StopHostBeforeCertificateRenewal' }
        Write-LaptopTrialPrivateBytes $Path $CheckedBytes
    } else {
        if ($Running) { Refuse-LaptopNative 'StopHostBeforeCertificateRenewal' }
        Write-LaptopTrialPrivateBytes $Path $CheckedBytes -CreateOnly
    }
}

function Get-LaptopNativeBinding($Config, $Sql) {
    return [ordered] @{
        databaseKey = Get-LaptopNativeDatabaseKey $Config; purpose = $Config.purpose; fixtureId = $Config.fixtureId
        databaseId = $Sql.id; databaseCreated = $Sql.created; deploymentEpoch = $Sql.epoch
        origin = $Config.httpsOrigin; stateRoot = Resolve-LaptopNativePath $Config.stateRoot
        ownerSid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    }
}

function Assert-LaptopNativeStateBinding($Stored, $Proposed) {
    foreach ($field in @('databaseKey','purpose','fixtureId','databaseId','databaseCreated','deploymentEpoch','origin','stateRoot','ownerSid')) {
        if ([string] $Stored.$field -cne [string] $Proposed.$field) { Refuse-LaptopNative 'StateBindingMismatch' }
    }
}

function Assert-LaptopNativeLaunchMatch($Launch, $Observed) {
    if ($Observed.executablePath -ine $Launch.path -or
        $Observed.ownerSid -cne [Security.Principal.WindowsIdentity]::GetCurrent().User.Value -or
        [long] $Observed.startTimeUtcTicks -lt [long] $Launch.notBeforeTicks -or
        $Observed.commandLine -cnotmatch ('(?:^|\s)"?--LaptopNativeLaunchId=' + [regex]::Escape($Launch.token) + '"?$')) {
        Refuse-LaptopNative 'ForeignHostProcess'
    }
}

function Assert-LaptopNativeExecutable($Launch) {
    $null = Resolve-LaptopNativePath $Launch.path
    if (-not (Test-Path -LiteralPath $Launch.path -PathType Leaf) -or
        (Get-LaptopNativeHash $Launch.path) -cne $Launch.exeSha256) { Refuse-LaptopNative 'HostExecutableChanged' }
}

function Find-LaptopNativeHost($State) {
    if ($null -eq $State.launch) { return $null }
    $launch = $State.launch
    if ($null -ne $launch.identity) {
        $observed = $null
        try {
            $observed = Get-LaptopTrialOwnedProcess $launch.identity $launch.publicationSha256
            if ($null -ne $observed) {
                Assert-LaptopNativeLaunchMatch $launch $observed
                Assert-LaptopNativeExecutable $launch
            }
            return $observed
        } catch {
            if ($null -ne $observed) { $observed.process.Dispose() }
            if ($_.Exception.Message -cmatch '^LaptopNative\.[A-Za-z0-9]+$') { throw }
            Refuse-LaptopNative 'ForeignHostProcess'
        }
    }
    # Recover only a launch with the unique persisted token if the parent exited
    # after spawning and before it could store the verified process identity.
    $image = [IO.Path]::GetFileName($launch.path)
    $matches = @(Get-CimInstance -ClassName Win32_Process -Filter ("Name = '" + $image + "'") |
        Where-Object { $_.CommandLine -and $_.CommandLine.Contains('--LaptopNativeLaunchId=' + $launch.token) })
    if ($matches.Count -gt 1) { Refuse-LaptopNative 'AmbiguousHostProcess' }
    if ($matches.Count -eq 0) { return $null }
    $found = Get-LaptopTrialObservedProcess $matches[0].ProcessId $launch.publicationSha256
    if ($null -eq $found) { return $null }
    try {
        Assert-LaptopNativeLaunchMatch $launch $found
        Assert-LaptopNativeExecutable $launch
        $launch.identity = $found | Select-Object pid,startTimeUtcTicks,ownerSid,executablePath,commandLine,packageHash
        Save-LaptopNativeState $State
        return $found
    } catch { $found.process.Dispose(); throw }
}

function Assert-LaptopNativeDatabaseOffline($Config) {
    $path = Get-LaptopNativeReservation 'db' (Get-LaptopNativeDatabaseKey $Config)
    if (-not (Test-Path -LiteralPath $path)) { return }
    $binding = Read-LaptopTrialProtectedJson $path
    if ($binding.stateRoot -ine (Resolve-LaptopNativePath $Config.stateRoot) -or $binding.origin -cne $Config.httpsOrigin) {
        Refuse-LaptopNative 'DatabaseStateAlreadyReserved'
    }
    $state = Read-LaptopNativeState $binding.stateRoot
    if ($null -eq $state) { Refuse-LaptopNative 'NativeStateUnavailable' }
    $hostProcess = Find-LaptopNativeHost $state
    if ($null -ne $hostProcess) {
        $hostProcess.process.Dispose()
        Refuse-LaptopNative 'StopHostBeforeDatabaseAction'
    }
}

function Assert-LaptopNativePortAvailable([Uri] $Origin) {
    $trialRoot = Resolve-LaptopNativePath (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'MyDmsVn-Vps/LaptopTrialOrigins')
    foreach ($name in @('localhost', '127.0.0.1')) {
        $trialOrigin = ([Uri] ('https://' + $name + ':' + $Origin.Port)).GetLeftPart([UriPartial]::Authority)
        if (Test-Path -LiteralPath (Join-Path $trialRoot ((Get-LaptopNativeTextHash $trialOrigin) + '.bin'))) {
            Refuse-LaptopNative 'TrialOriginAlreadyReserved'
        }
    }
    $listeners = [Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners()
    if (@($listeners | Where-Object Port -eq $Origin.Port).Count) { Refuse-LaptopNative 'OriginPortOccupied' }
}

function Assert-LaptopNativeHealth($State, $Observed) {
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    do {
        if ($Observed.process.HasExited) { Refuse-LaptopNative 'HostExitedBeforeReadiness' }
        try {
            $listeners = @(Get-NetTCPConnection -State Listen -ErrorAction Stop)
            Assert-LaptopTrialListenerOwner $listeners $State.origin $Observed.pid
            $response = Invoke-WebRequest -Uri ($State.origin + '/api/v1/health') -UseBasicParsing -TimeoutSec 3 -MaximumRedirection 0
            $body = $response.Content | ConvertFrom-Json
            $listeners = @(Get-NetTCPConnection -State Listen -ErrorAction Stop)
            Assert-LaptopTrialListenerOwner $listeners $State.origin $Observed.pid
            if ([int] $response.StatusCode -eq 200 -and $body.data.status -ceq 'ok' -and -not $Observed.process.HasExited) { return }
        } catch {
            # Health is polled on a fixed budget. Request and startup exceptions
            # may contain configuration values and stay out of the output.
        }
        Start-Sleep -Milliseconds 350
    } while ([DateTime]::UtcNow -lt $deadline)
    Refuse-LaptopNative 'VerifiedHttpsHealthUnavailable'
}

function New-LaptopNativeHostSettings($Config, $State, $Fixture, [string] $Pfx, [string] $Password, [string] $Sql) {
    $material = [Convert]::FromBase64String($State.signingKey)
    $hmac = [Security.Cryptography.HMACSHA256]::new($material)
    try { $intentKey = [Convert]::ToBase64String($hmac.ComputeHash([Text.Encoding]::UTF8.GetBytes('MyDmsVn.MasterWrite.LaptopNative.v1'))) }
    finally { $hmac.Dispose(); [Array]::Clear($material, 0, $material.Length) }
    $versioned = if ($Config.schemaTarget -ge 18) { 'enabled' } else { 'disabled' }
    $generation = if ($Config.schemaTarget -eq 23) { 'enabled' } else { 'disabled' }
    $lineage = if ($Config.schemaTarget -eq 23) { 'schema23' } else { 'disabled' }
    return @{
        DOTNET_ROOT = Split-Path -Parent (Get-LaptopNativeDotNet)
        ASPNETCORE_ENVIRONMENT = 'Production'; ASPNETCORE_URLS = $State.origin
        ASPNETCORE_Kestrel__Certificates__Default__Path = $Pfx
        ASPNETCORE_Kestrel__Certificates__Default__Password = $Password
        MYDMSVN_WEB_ORIGIN = $State.origin; MYDMSVN_WEB_JWT_ISSUER = $State.origin
        MYDMSVN_WEB_JWT_AUDIENCE = ('mydmsvn-native-' + $State.fixtureId)
        MYDMSVN_WEB_JWT_ACTIVE_KID = 'native-v1'; MYDMSVN_WEB_JWT_KEYS = ('native-v1:' + $State.signingKey)
        MYDMSVN_MASTER_WRITE_HMAC_KEY = $intentKey; MYDMSVN_MASTER_WRITE_REQUIRED = $versioned
        MYDMSVN_CATALOG_ROWVERSION = $versioned; MYDMSVN_PERMISSION_GENERATION_SCHEMA = $generation
        MYDMSVN_CATALOG_LOOKUP_GENERATION_SCHEMA = $lineage; MYDMSVN_PERMISSION_CACHE = 'disabled'
        MYDMSVN_CATALOG_LOOKUP_CACHE = 'disabled'; MYDMSVN_WEB6_RESEND_ELIGIBILITY = 'disabled'
        MYDMSVN_WEB_OPERATION_MODE = 'web5'; MYDMSVN_WEB_DESKTOP_API = 'enabled'
        MYDMSVN_WEB_SUPERUSER_USERNAME = $Fixture.owner; MYDMSVN_WEB_SQL_CONNECTION_STRING = $Sql
        MYDMSVN_LAPTOP_NATIVE_AUDIT_ROOT = Join-Path $State.stateRoot 'audit'
        MYDMSVN_WEB_SECURITY_AUDIT_PATH = Join-Path $State.stateRoot 'audit/security.jsonl'
    }
}

function Assert-LaptopNativePreparation($Config, $Publication, $Fixture, $Sql) {
    $prepared = $Fixture.Receipt
    if ($Fixture.StateRoot -ine (Resolve-LaptopNativePath $Config.stateRoot) -or
        $prepared.status -cne 'VERIFIED' -or $prepared.publicationSha256 -cne $Publication.Hash -or
        $prepared.purpose -cne $Config.purpose -or $prepared.profile -cne $Config.fixtureProfile -or
        $prepared.fixtureId -cne $Config.fixtureId -or $prepared.schemaTarget -ne $Config.schemaTarget -or
        $prepared.httpsOrigin -cne $Config.httpsOrigin -or $Sql.status -cne 'VERIFIED' -or
        $prepared.dualJournalSha256 -cne $Sql.dualJournalSha256) { Refuse-LaptopNative 'FixtureBindingMismatch' }
    foreach ($field in @('id', 'created', 'epoch', 'seedSha256', 'originalSource', 'originalProfile', 'sqlTlsMode')) {
        if ([string] $prepared.sql.$field -cne [string] $Sql.sql.$field) { Refuse-LaptopNative 'FixtureBindingMismatch' }
    }
}

function Start-LaptopNativeHost($Context, [string] $ConfigPath) {
    $config = Read-LaptopNativeConfig $ConfigPath $Context.SourceSha $Context.ToolsSha @($Context.Source, $Context.Tools, $Context.Output)
    $databaseLock = New-LaptopNativeLock Database (Get-LaptopNativeDatabaseKey $config)
    $locks = @($databaseLock)
    $created = $null
    $observed = $null
    try {
        $origin = [Uri] $config.httpsOrigin
        $port = [string] $origin.Port
        $locks += New-LaptopNativeLock Origin $port
        $locks += New-LaptopNativeLock Output $Context.Output
        $root = Resolve-LaptopNativePath $config.stateRoot
        $locks += New-LaptopNativeLock State $root
        $publication = Read-LaptopNativePublication $Context.Output $Context.SourceSha $Context.ToolsSha
        $exe = Join-Path $publication.HostPath ($script:HostName + '.exe')
        $runtimeRoot = Split-Path -Parent (Get-LaptopNativeDotNet)
        $capability = Invoke-LaptopNativeProcess (New-LaptopNativeProcessInfo $exe @('--describe-laptop-native-audit') $publication.HostPath @{ DOTNET_ROOT = $runtimeRoot }) 10
        if ($capability.ExitCode -ne 0 -or $capability.Output -cne 'LaptopNative.WindowsProtectedAudit.v1') {
            Refuse-LaptopNative 'PinnedHostNativeAuditUnsupported'
        }
        $fixture = Read-LaptopNativeFixture $publication
        $tls = Read-LaptopNativeTls $config
        $connection = Read-LaptopNativeSecret $config.sqlConnectionStringFile
        $verified = Invoke-LaptopNativeSql $Context $publication $ConfigPath $config AdmitRuntime
        if ($connection -cne (Read-LaptopNativeSecret $config.sqlConnectionStringFile)) { Refuse-LaptopNative 'RuntimeConnectionChanged' }
        Assert-LaptopNativePreparation $config $publication $fixture $verified
        $binding = Get-LaptopNativeBinding $config $verified.sql
        $state = Read-LaptopNativeState $root
        $reservations = @(
            (Get-LaptopNativeReservation db $binding.databaseKey),
            (Get-LaptopNativeReservation port $port)
        )
        $parent = Split-Path -Parent $reservations[0]
        if (Test-Path -LiteralPath $parent) { Assert-LaptopTrialPrivatePath $parent }
        foreach ($path in $reservations) {
            if (Test-Path -LiteralPath $path) { Assert-LaptopNativeStateBinding (Read-LaptopTrialProtectedJson $path) $binding }
        }
        if ($null -ne $state) {
            Assert-LaptopNativeStateBinding $state $binding
            $observed = Find-LaptopNativeHost $state
        }
        $pfx = Join-Path $root 'host.pfx'
        if ($null -ne $observed) {
            Assert-LaptopTrialPrivatePath (Join-Path $state.stateRoot 'audit')
            Assert-LaptopTrialPrivatePath (Join-Path $state.stateRoot 'audit/security.jsonl')
            if ($state.launch.publicationSha256 -cne $publication.Hash -or $state.launch.fixtureSha256 -cne $fixture.Hash) {
                Refuse-LaptopNative 'StopPreviousHostFirst'
            }
            Set-LaptopNativeHostPfx $pfx $tls.Pfx -Running
            Assert-LaptopNativeHealth $state $observed
        } else {
            Assert-LaptopNativePortAvailable $origin
            if ($null -eq $state) {
                if (-not (Test-Path -LiteralPath (Split-Path -Parent $root) -PathType Container)) {
                    Refuse-LaptopNative 'StateParentRequired'
                }
                if (-not (Test-Path -LiteralPath $parent)) {
                    $reservationLock = New-LaptopNativeLock Reservations $parent
                    try {
                        if (-not (Test-Path -LiteralPath $parent)) { New-LaptopTrialPrivateDirectory $parent }
                    } finally { $reservationLock.ReleaseMutex(); $reservationLock.Dispose() }
                }
                $material = New-Object byte[] 32
                $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
                try { $rng.GetBytes($material); $signingKey = [Convert]::ToBase64String($material) }
                finally { $rng.Dispose(); [Array]::Clear($material, 0, $material.Length) }
                $state = [pscustomobject] $binding
                $state | Add-Member -NotePropertyMembers @{ schemaVersion = 1; signingKey = $signingKey; launch = $null; auditInitialized = $false }
                Publish-LaptopNativeInitialState $state
            }
            foreach ($path in $reservations) {
                if (-not (Test-Path -LiteralPath $path)) { Write-LaptopTrialProtectedJson $path $binding -CreateOnly }
            }
            $audit = Join-Path $root 'audit'
            $auditFile = Join-Path $audit 'security.jsonl'
            if (-not $state.auditInitialized) {
                if (-not (Test-Path -LiteralPath $audit)) { New-LaptopTrialPrivateDirectory $audit }
                if (-not (Test-Path -LiteralPath $auditFile)) { Write-LaptopTrialPrivateBytes $auditFile ([byte[]] @()) -CreateOnly }
                $state.auditInitialized = $true
            }
            Assert-LaptopTrialPrivatePath $audit
            Assert-LaptopTrialPrivatePath $auditFile
            Set-LaptopNativeHostPfx $pfx $tls.Pfx
            $state.launch = [pscustomobject] @{
                token = [Guid]::NewGuid().ToString('N'); path = $exe; exeSha256 = Get-LaptopNativeHash $exe
                notBeforeTicks = [DateTime]::UtcNow.Ticks.ToString(); publicationSha256 = $publication.Hash
                backendSourceSha = $Context.SourceSha; toolsSha = $Context.ToolsSha; fixtureSha256 = $fixture.Hash
                outputPath = $Context.Output; identity = $null
            }
            Save-LaptopNativeState $state
            $settings = New-LaptopNativeHostSettings $config $state $fixture.Receipt $pfx $tls.Password $connection
            $info = New-LaptopNativeProcessInfo $exe @('--LaptopNativeLaunchId=' + $state.launch.token) $publication.HostPath $settings
            $info.CreateNoWindow = $true
            $created = [Diagnostics.Process]::Start($info)
            [void] $created.Handle
            $observed = Get-LaptopTrialObservedProcess $created.Id $publication.Hash
            if ($null -eq $observed) { Refuse-LaptopNative 'HostExitedBeforeReadiness' }
            Assert-LaptopNativeLaunchMatch $state.launch $observed
            Assert-LaptopNativeExecutable $state.launch
            $state.launch.identity = $observed | Select-Object pid,startTimeUtcTicks,ownerSid,executablePath,commandLine,packageHash
            Save-LaptopNativeState $state
            Assert-LaptopNativeHealth $state $observed
        }
        $receipt = [ordered] @{
            schemaVersion = 1; executionMode = 'LaptopNative'; status = 'READY'; pid = $observed.pid
            backendSourceSha = $Context.SourceSha; toolsSha = $Context.ToolsSha; httpsOrigin = $state.origin
            fixtureId = $state.fixtureId; fixtureSha256 = $fixture.Hash; publicationSha256 = $publication.Hash
            sql = $verified.sql; audit = 'WindowsProtected'; hostProcess = if ($null -eq $created) { 'existing' } else { 'created' }
        }
        if ($null -ne $created) {
            Write-LaptopNativeReceipt (Join-Path $Context.Output ('ready-' + $state.launch.token + '.json')) $receipt
        }
        return $receipt
    } catch {
        if ($null -ne $created) { Stop-LaptopTrialCreatedProcess $created }
        throw
    } finally {
        if ($null -ne $observed) { $observed.process.Dispose() }
        if ($null -ne $created) { $created.Dispose() }
        foreach ($mutex in $locks) { $mutex.ReleaseMutex(); $mutex.Dispose() }
    }
}

function Stop-LaptopNativeHost([string] $ConfigPath, [string] $SourceSha, [string] $ToolsSha, [string] $OutputPath) {
    Assert-LaptopNativeSha $SourceSha
    Assert-LaptopNativeSha $ToolsSha
    $tools = Resolve-LaptopNativePath $script:ToolsRoot
    $output = Resolve-LaptopNativePath $OutputPath
    Assert-LaptopNativeSeparate $output @($tools)
    $config = Read-LaptopNativeConfig $ConfigPath $SourceSha $ToolsSha @($tools, $output)
    Assert-LaptopNativeCheckout $tools $ToolsSha Tools -CheckClean
    $locks = @(New-LaptopNativeLock Database (Get-LaptopNativeDatabaseKey $config))
    try {
        $locks += New-LaptopNativeLock Origin ([string] ([Uri] $config.httpsOrigin).Port)
        $locks += New-LaptopNativeLock State (Resolve-LaptopNativePath $config.stateRoot)
        $state = Read-LaptopNativeState (Resolve-LaptopNativePath $config.stateRoot)
        if ($null -eq $state -or $null -eq $state.launch) { return @{ status = 'ALREADY_STOPPED' } }
        if ($state.origin -cne $config.httpsOrigin -or $state.databaseKey -cne (Get-LaptopNativeDatabaseKey $config) -or
            $state.fixtureId -cne $config.fixtureId -or $state.launch.backendSourceSha -cne $SourceSha -or
            $state.launch.toolsSha -cne $ToolsSha -or $state.launch.outputPath -ine $output) {
            Refuse-LaptopNative 'LaunchBindingMismatch'
        }
        $observed = Find-LaptopNativeHost $state
        $status = 'ALREADY_STOPPED'
        if ($null -ne $observed) {
            try {
                if (-not $observed.process.HasExited) {
                    $observed.process.Kill()
                    if (-not $observed.process.WaitForExit(15000)) { Refuse-LaptopNative 'HostDidNotStop' }
                    $status = 'STOPPED'
                }
            } finally { $observed.process.Dispose() }
        }
        $state.launch = $null
        Save-LaptopNativeState $state
        return @{ status = $status; fixtureId = $state.fixtureId; deploymentEpoch = $state.deploymentEpoch }
    } finally { foreach ($mutex in $locks) { $mutex.ReleaseMutex(); $mutex.Dispose() } }
}
