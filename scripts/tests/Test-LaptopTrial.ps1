[CmdletBinding()]
param(
    [switch] $Windows,
    [Security.Cryptography.X509Certificates.StoreLocation] $FixtureTrustStore = 'CurrentUser'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$modulePath = Join-Path (Split-Path -Parent $PSScriptRoot) 'laptop-trial/LaptopTrial.Runtime.psm1'
if (-not (Test-Path -LiteralPath $modulePath)) { throw 'TEST FAIL: binary trial package validation is not implemented.' }
Import-Module $modulePath -Force
$script:passed = 0

function Check([bool] $Condition, [string] $Name) {
    if (-not $Condition) { throw ('TEST FAIL: ' + $Name) }
    $script:passed++
}
function Refuses([scriptblock] $Action, [string] $Name) {
    $refused = $false
    try { & $Action | Out-Null } catch {
        if ($_.Exception.Message -notmatch '^LaptopTrial\.[A-Za-z0-9]+$') { throw }
        $refused = $true
    }
    Check $refused $Name
}
function Test-InitializeCertificate($Module, $Configuration, [string] $Package, [string] $Scratch) {
    $fixtures = [Collections.Generic.List[object]]::new()
    $trust = [Security.Cryptography.X509Certificates.X509Store]::new('Root', $FixtureTrustStore)
    $trusted = [Collections.Generic.List[object]]::new()
    $originRoot = Join-Path $Scratch 'certificate-origins'
    New-LaptopTrialPrivateDirectory -Path $originRoot
    try {
        Write-Host ('LAPTOP_CERT_FIXTURES: preparing trust in ' + $FixtureTrustStore)
        $trust.Open('ReadWrite')
        $name = 'MyDmsVn certificate fixture ' + [Guid]::NewGuid().ToString('N')
        $addresses = '2.5.29.17={text}DNS=' + ('x' * 60) + '.invalid&DNS=' + ('y' * 60) + '.invalid&DNS=localhost&IPAddress=127.0.0.1'
        $certificate = New-SelfSignedCertificate -Type SSLServerAuthentication -Subject ('CN=' + $name) -TextExtension $addresses -CertStoreLocation Cert:\CurrentUser\My
        $fixtures.Add($certificate)
        $trusted.Add([Security.Cryptography.X509Certificates.X509Certificate2]::new($certificate.RawData))
        $trust.Add($trusted[0])
        $other = New-SelfSignedCertificate -Type SSLServerAuthentication -Subject 'CN=localhost' -TextExtension '2.5.29.17={text}DNS=elsewhere.invalid&DNS=127.0.0.1' -CertStoreLocation Cert:\CurrentUser\My
        $fixtures.Add($other)
        $trusted.Add([Security.Cryptography.X509Certificates.X509Certificate2]::new($other.RawData))
        $trust.Add($trusted[1])
        Write-Host 'LAPTOP_CERT_FIXTURES: trust installed'
        $client = New-SelfSignedCertificate -Type Custom -Subject ('CN=' + $name) -TextExtension @($addresses, '2.5.29.37={text}1.3.6.1.5.5.7.3.2') -CertStoreLocation Cert:\CurrentUser\My
        $fixtures.Add($client)
        $wrongUsage = New-SelfSignedCertificate -Type Custom -Subject ('CN=' + $name) -KeyUsage CrlSign -TextExtension @($addresses, '2.5.29.37={text}1.3.6.1.5.5.7.3.1') -CertStoreLocation Cert:\CurrentUser\My
        $fixtures.Add($wrongUsage)
        $expired = New-SelfSignedCertificate -Type SSLServerAuthentication -Subject ('CN=' + $name) -TextExtension $addresses -NotBefore (Get-Date).AddDays(-2) -NotAfter (Get-Date).AddDays(-1) -CertStoreLocation Cert:\CurrentUser\My
        $fixtures.Add($expired)
        $future = New-SelfSignedCertificate -Type SSLServerAuthentication -Subject ('CN=' + $name) -TextExtension $addresses -NotBefore (Get-Date).AddDays(1) -NotAfter (Get-Date).AddDays(2) -CertStoreLocation Cert:\CurrentUser\My
        $fixtures.Add($future)
        $untrusted = New-SelfSignedCertificate -Type SSLServerAuthentication -Subject ('CN=' + $name) -TextExtension $addresses -CertStoreLocation Cert:\CurrentUser\My
        $fixtures.Add($untrusted)

        $cases = @(
            @{ Certificate = $other; Host = 'localhost'; Refusal = 'CertificateOriginMismatch' },
            @{ Certificate = $other; Host = '127.0.0.1'; Refusal = 'CertificateOriginMismatch' },
            @{ Certificate = $client; Host = 'localhost'; Refusal = 'CertificateServerAuthenticationRequired' },
            @{ Certificate = $wrongUsage; Host = 'localhost'; Refusal = 'CertificateServerAuthenticationRequired' },
            @{ Certificate = $expired; Host = 'localhost'; Refusal = 'CertificateInvalid' },
            @{ Certificate = $future; Host = 'localhost'; Refusal = 'CertificateInvalid' },
            @{ Certificate = $certificate; Host = 'localhost'; Refusal = 'CertificateInvalid'; PublicOnly = $true },
            @{ Certificate = $certificate; Host = 'localhost'; Refusal = 'CertificateInvalid'; WrongPassword = $true },
            @{ Certificate = $untrusted; Host = 'localhost'; Refusal = 'CertificateNotTrusted' },
            @{ Certificate = $certificate; Host = 'localhost'; Refusal = ''; ReplaceInput = $true },
            @{ Certificate = $certificate; Host = '127.0.0.1'; Refusal = '' }
        )
        # Override only the SQL lookup, runtime inventory, and the fixture's origin
        # file location. The real Initialize validates the PFX and writes Windows state.
        for ($i = 0; $i -lt $cases.Count; $i++) {
            $case = $cases[$i]
            $state = Join-Path $Scratch ('certificate-state-' + $i)
            $origin = Join-Path $originRoot ('certificate-origin-' + $i + '.bin')
            $config = $Configuration | ConvertTo-Json | ConvertFrom-Json
            $certificatePath = Join-Path $Scratch ('certificate-' + $i + '.pfx')
            $configPath = Join-Path $Scratch ('certificate-' + $i + '.json')
            $config.certificatePath = $certificatePath
            $config.origin = 'https://' + $case.Host + ':50443'
            $bytes = if ($case.ContainsKey('PublicOnly')) { $case.Certificate.Export('Cert') } else { $case.Certificate.Export('Pfx', $config.certificatePassword) }
            [IO.File]::WriteAllBytes($certificatePath, $bytes)
            if ($case.ContainsKey('WrongPassword')) { $config.certificatePassword = 'fixture-wrong-password' }
            [IO.File]::WriteAllText($configPath, ($config | ConvertTo-Json -Compress))
            & $Module { param($pfx, $json) Set-LaptopTrialPrivateAcl $pfx $false; Set-LaptopTrialPrivateAcl $json $false } $certificatePath $configPath
            $admittedHash = (Get-FileHash -LiteralPath $certificatePath).Hash
            $replacement = if ($case.ContainsKey('ReplaceInput')) { $other.Export('Pfx', $config.certificatePassword) }
            $failure = ''
            $result = $null
            try {
                $result = & $Module {
                    param($p, $s, $c, $reservation, $pfxPath, $changedPfx)
                    function Get-LaptopTrialDotNet($Configuration) { return 'fixture bypasses runtime discovery' }
                    function Get-LaptopTrialOriginPath([string] $Origin) { return $reservation }
                    function Get-LaptopTrialDatabaseIdentity($Configuration) {
                        if ($null -ne $changedPfx) { [IO.File]::WriteAllBytes($pfxPath, $changedPfx) }
                        return [pscustomobject]@{ server = 'TEST'; database = 'MyDmsVnTrial'; databaseId = '7'; created = '2026-11-30T00:00:00'; deploymentEpoch = '8d0e0d8f-ced6-4efb-ae0e-7be6b7bba79e'; version = '14.test'; edition = 'fixture' }
                    }
                    Initialize-LaptopTrialCore $p $s $c
                } $Package $state $configPath $origin $certificatePath $replacement
            } catch { $failure = $_.Exception.Message }
            if ($case.Refusal) {
                Check ($failure -ceq ('LaptopTrial.' + $case.Refusal)) ('Initialize returns the expected certificate refusal for case ' + $i + '; actual=' + $failure)
                Check (-not (Test-Path -LiteralPath $state) -and -not (Test-Path -LiteralPath $origin)) ('certificate refusal leaves state and origin absent for case ' + $i)
            } else {
                Check ($null -ne $result -and $result.status -ceq 'PREPARED') ('Initialize accepts the trusted TLS server PFX for ' + $case.Host + '; error=' + $failure)
                Check ((Test-Path -LiteralPath (Join-Path $state 'state.bin')) -and (Test-Path -LiteralPath $origin)) ('certificate acceptance saves the state and origin for ' + $case.Host)
                Check ((Get-FileHash -LiteralPath (Join-Path $state 'host.pfx')).Hash -ceq $admittedHash) ('the persisted PFX matches the validated bytes for ' + $case.Host)
                if ($case.ContainsKey('ReplaceInput')) { Check ((Get-FileHash -LiteralPath $certificatePath).Hash -cne $admittedHash) 'the input PFX replacement did not change the saved certificate' }
            }
        }
    } finally {
        foreach ($root in $trusted) { $trust.Remove($root); $root.Dispose() }
        $trust.Dispose()
        foreach ($fixture in $fixtures) {
            Remove-Item -LiteralPath ('Cert:\CurrentUser\My\' + $fixture.Thumbprint) -DeleteKey
            $fixture.Dispose()
        }
    }
}
function Read-ActiveLog([string] $Path) {
    $stream = [IO.FileStream]::new($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite)
    $reader = [IO.StreamReader]::new($stream)
    try { return $reader.ReadToEnd() } finally { $reader.Dispose() }
}
function Write-FixtureManifest([string] $Root) {
    $entries = @(Get-ChildItem -LiteralPath $Root -File -Recurse | Where-Object Name -ne 'package-manifest.json' | ForEach-Object {
        [ordered]@{
            path = $_.FullName.Substring($Root.Length + 1).Replace('\', '/')
            length = $_.Length.ToString([Globalization.CultureInfo]::InvariantCulture)
            sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        }
    })
    [ordered]@{
        schemaVersion = 1; packageKind = 'MyDmsVn.LaptopTrial'; sourceSha = ('a' * 40)
        desktopFramework = 'net48'; desktopPlatform = 'x86'; serverFramework = 'net10.0'; databaseSchema = 21
        files = $entries
    } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $Root 'package-manifest.json') -Encoding UTF8
}
function Edit-FixtureManifest([string] $Root, [scriptblock] $Edit) {
    $manifest = Get-Content -LiteralPath (Join-Path $Root 'package-manifest.json') -Raw | ConvertFrom-Json
    & $Edit $manifest
    $manifest | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $Root 'package-manifest.json') -Encoding UTF8
}

$scratch = Join-Path ([IO.Path]::GetTempPath()) ('MyDmsVnLaptopTrialTests-' + [Guid]::NewGuid().ToString('N'))
$package = Join-Path $scratch 'package'
[IO.Directory]::CreateDirectory($package) | Out-Null
try {
    # A missing component, unlisted file or changed byte must invalidate the actual inventory.
    $required = @(
        'Invoke-MyDmsVnLaptopTrial.ps1', 'LaptopTrial.Runtime.psm1', 'config/trial.example.json',
        'desktop/MyDmsVn.Desktop.App.exe', 'host/MyDmsVn.Server.AspNetCoreHost.dll',
        'host/MyDmsVn.Server.AspNetCoreHost.deps.json', 'host/MyDmsVn.Server.AspNetCoreHost.runtimeconfig.json',
        'migrator/MyDmsVn.Server.FluentMigrator.Cli.dll', 'migrator/MyDmsVn.Server.FluentMigrator.Cli.deps.json',
        'migrator/MyDmsVn.Server.FluentMigrator.Cli.runtimeconfig.json',
        'security-admin/MyDmsVn.Server.DbMigrator.exe',
        'sql/Provision-MyDmsVnWebPrincipals.sql', 'sql/Provision-MyDmsVnDesktopApiGrants.sql',
        'docs/laptop-product-trial.md', 'docs/prepare-trial-database.md', 'docs/product-handoff.md', 'docs/vps-07b-sql-migration.md', 'docs/master-write-recovery.md', 'docs/permission-cache-handoff.md', 'docs/catalog-lookup-cache-handoff.md'
    )
    foreach ($relative in $required) {
        $file = Join-Path $package $relative
        [IO.Directory]::CreateDirectory((Split-Path -Parent $file)) | Out-Null
        [IO.File]::WriteAllText($file, 'fixture payload; never executed')
    }
    Write-FixtureManifest $package
    $admitted = Test-LaptopTrialPackage -PackageRoot $package
    Check ($admitted.SourceSha -ceq ('a' * 40)) 'complete manifest is admitted'
    Edit-FixtureManifest $package { param($m) $m.databaseSchema = 20 }
    Refuses { Test-LaptopTrialPackage -PackageRoot $package } 'old schema20 package manifest is not accepted by schema21 launcher'
    Write-FixtureManifest $package
    [IO.File]::AppendAllText((Join-Path $package $required[3]), 'tampered')
    Refuses { Test-LaptopTrialPackage -PackageRoot $package } 'modified binary is refused'
    [IO.File]::WriteAllText((Join-Path $package $required[3]), 'fixture payload; never executed')
    [IO.File]::WriteAllText((Join-Path $package 'unlisted.dll'), 'unexpected')
    Refuses { Test-LaptopTrialPackage -PackageRoot $package } 'unlisted payload is refused'
    Remove-Item -LiteralPath (Join-Path $package 'unlisted.dll')
    Remove-Item -LiteralPath (Join-Path $package $required[3])
    Write-FixtureManifest $package
    Refuses { Test-LaptopTrialPackage -PackageRoot $package } 'incomplete package cannot bless a new manifest'
    [IO.File]::WriteAllText((Join-Path $package $required[3]), 'fixture payload; never executed')
    Write-FixtureManifest $package
    foreach ($path in @('../escape.dll', '/absolute.dll', 'host/../escape.dll', 'host\\alias.dll', 'host/file.dll:stream', 'host/CON.txt', 'host/file.')) {
        Edit-FixtureManifest $package { param($m) $m.files[0].path = $path }
        Refuses { Test-LaptopTrialPackage -PackageRoot $package } ('unsafe manifest path refused: ' + $path)
        Write-FixtureManifest $package
    }
    Edit-FixtureManifest $package { param($m) $m.files += [pscustomobject]@{ path = $m.files[0].path.ToUpperInvariant(); length = $m.files[0].length; sha256 = $m.files[0].sha256 } }
    Refuses { Test-LaptopTrialPackage -PackageRoot $package } 'Windows case alias is refused on every builder OS'
    Write-FixtureManifest $package
    Edit-FixtureManifest $package { param($m) $m.files[0].length = '1.5' }
    Refuses { Test-LaptopTrialPackage -PackageRoot $package } 'noninteger manifest length is refused'
    Write-FixtureManifest $package
    Refuses { Test-LaptopTrialPackage -PackageRoot $package -ExpectedManifestHash ('0' * 64) } 'state remains pinned to its package manifest'

    $valid = [pscustomobject]@{
        schemaVersion = 1; origin = 'https://localhost:50443'; superuserUsername = 'trial_owner'
        sqlConnectionString = 'Server=localhost;Initial Catalog=MyDmsVnTrial;User ID=trial_runtime;Password=private-example;Encrypt=True;TrustServerCertificate=False'
        certificatePath = (Join-Path $scratch 'host.pfx'); certificatePassword = 'private-example'
    }
    Assert-LaptopTrialConfiguration -Configuration $valid
    Check $true 'canonical loopback HTTPS and verified SQL configuration admitted'
    foreach ($origin in @('http://localhost:50443', 'https://customer.example', 'https://localhost:50443/', 'https://localhost:50443/path', 'https://user:secret@localhost:50443', 'https://localhost:443', 'https://[::1]:50443', 'https://[0000:0000:0000:0000:0000:0000:0000:0001]:50443')) {
        $copy = $valid | ConvertTo-Json | ConvertFrom-Json; $copy.origin = $origin
        Refuses { Assert-LaptopTrialConfiguration -Configuration $copy } ('unsafe origin refused: ' + $origin)
    }
    foreach ($connection in @(
        'Server=localhost;Initial Catalog=master;Encrypt=True;TrustServerCertificate=False',
        'Server=localhost;Initial Catalog=MyDmsVnTrial;Encrypt=False;TrustServerCertificate=False',
        'Server=localhost;Initial Catalog=MyDmsVnTrial;Encrypt=True;TrustServerCertificate=True',
        'Server=localhost;Initial Catalog=MyDmsVnTrial;AttachDbFilename=C:\data.mdf;Encrypt=True;TrustServerCertificate=False'
    )) {
        $copy = $valid | ConvertTo-Json | ConvertFrom-Json; $copy.sqlConnectionString = $connection
        Refuses { Assert-LaptopTrialConfiguration -Configuration $copy } 'unsafe SQL transport or database is refused'
    }

    Assert-LaptopTrialRuntimeInventory -Lines @('Microsoft.NETCore.App 10.0.13 [runtime]', 'Microsoft.AspNetCore.App 10.0.13 [runtime]')
    Check $true 'runtime-only installation admitted without SDK inventory'
    Refuses { Assert-LaptopTrialRuntimeInventory -Lines @('Microsoft.NETCore.App 10.0.13 [runtime]') } 'missing ASP.NET shared framework refused'
    Refuses { Assert-LaptopTrialRuntimeInventory -Lines @('Microsoft.AspNetCore.App 10.0.13 [runtime]') } 'missing core shared framework refused'
    Refuses { Assert-LaptopTrialRuntimeInventory -Lines @('Microsoft.NETCore.App 10.0.0-preview.1 [runtime]', 'Microsoft.AspNetCore.App 10.0.0-preview.1 [runtime]') } 'preview runtime cannot satisfy stable prerequisite'

    $env:MYDMSVN_WEB_SQL_CONNECTION_STRING = 'must-not-leak'
    $env:MYDMSVN_WEB_JWT_KEYS = 'must-not-leak'
    $env:ASPNETCORE_Kestrel__Certificates__Default__Password = 'must-not-leak'
    $env:Kestrel__Endpoints__Unexpected__Url = 'https://0.0.0.0:50443'
    [Environment]::SetEnvironmentVariable('Kestrel:Endpoints:Public:Url', 'https://0.0.0.0:50444', 'Process')
    $env:URLS = 'https://0.0.0.0:50443'
    try {
        $desktopInfo = New-LaptopTrialProcessStartInfo -Executable (Join-Path $package $required[3]) -Arguments @('--smoke-test') -WorkingDirectory $package -Settings @{
            MYDMSVN_DESKTOP_API_ORIGIN = 'https://localhost:50443'; MYDMSVN_DESKTOP_OPERATION_MODE = 'master-write-v1'
        }
        Check (-not $desktopInfo.EnvironmentVariables.ContainsKey('MYDMSVN_WEB_SQL_CONNECTION_STRING')) 'Desktop child excludes inherited SQL secret'
        Check (-not $desktopInfo.EnvironmentVariables.ContainsKey('MYDMSVN_WEB_JWT_KEYS')) 'Desktop child excludes inherited JWT secret'
        Check (-not $desktopInfo.EnvironmentVariables.ContainsKey('ASPNETCORE_Kestrel__Certificates__Default__Password')) 'Desktop child excludes inherited certificate secret'
        Check (-not $desktopInfo.EnvironmentVariables.ContainsKey('Kestrel__Endpoints__Unexpected__Url')) 'inherited general Kestrel configuration cannot override loopback binding'
        Check (-not $desktopInfo.EnvironmentVariables.ContainsKey('Kestrel:Endpoints:Public:Url')) 'colon-separated inherited Kestrel configuration cannot add a public listener'
        Check (-not $desktopInfo.EnvironmentVariables.ContainsKey('URLS')) 'inherited general URL configuration cannot override loopback binding'
        Check ($desktopInfo.EnvironmentVariables['MYDMSVN_DESKTOP_OPERATION_MODE'] -ceq 'master-write-v1') 'Desktop gets explicit operation mode'
    } finally {
        Remove-Item Env:MYDMSVN_WEB_SQL_CONNECTION_STRING, Env:MYDMSVN_WEB_JWT_KEYS, Env:ASPNETCORE_Kestrel__Certificates__Default__Password, Env:Kestrel__Endpoints__Unexpected__Url, Env:URLS -ErrorAction SilentlyContinue
        [Environment]::SetEnvironmentVariable('Kestrel:Endpoints:Public:Url', $null, 'Process')
    }

    $identity = [pscustomobject]@{ pid = 42; startTimeUtcTicks = '638000000000000000'; ownerSid = 'S-1-5-21-test'; executablePath = 'C:\dotnet\dotnet.exe'; commandLine = '"C:\dotnet\dotnet.exe" "C:\package\host.dll"'; packageHash = ('a' * 64) }
    Check (Test-LaptopTrialProcessIdentity -Recorded $identity -Observed $identity) 'exact owned process identity matches'
    foreach ($property in @('pid', 'startTimeUtcTicks', 'ownerSid', 'executablePath', 'commandLine', 'packageHash')) {
        $other = $identity | ConvertTo-Json | ConvertFrom-Json
        $other.$property = 'different'
        Check (-not (Test-LaptopTrialProcessIdentity -Recorded $identity -Observed $other)) ('process ownership mismatch rejected: ' + $property)
    }

    $binding = [pscustomobject]@{ stateRoot = 'C:\private\trial'; ownerSid = 'S-1-5-21-test'; origin = 'https://localhost:50443'; packageHash = ('a' * 64); server = 'LAPTOP'; database = 'TrialOne'; databaseId = '7'; created = '2026-11-30T01:00:00'; deploymentEpoch = '8d0e0d8f-ced6-4efb-ae0e-7be6b7bba79e' }
    Assert-LaptopTrialBindingMatch -Expected $binding -Actual $binding
    Check $true 'the same origin and database binding can resume'
    foreach ($property in @('stateRoot', 'origin', 'server', 'database', 'deploymentEpoch', 'packageHash')) {
        $other = $binding | ConvertTo-Json | ConvertFrom-Json; $other.$property = 'changed'
        Refuses { Assert-LaptopTrialBindingMatch -Expected $binding -Actual $other } ('persistent origin binding rejects changed ' + $property)
    }
    $listener = [pscustomobject]@{ LocalAddress = '127.0.0.1'; LocalPort = 50443; OwningProcess = 42; State = 'Listen' }
    Assert-LaptopTrialListenerOwner -Connections @($listener) -Origin 'https://localhost:50443' -HostProcessId 42
    Check $true 'the spawned Host owns the loopback listener'
    Refuses { Assert-LaptopTrialListenerOwner -Connections @($listener) -Origin 'https://localhost:50443' -HostProcessId 99 } 'unrelated healthy process cannot satisfy Host readiness'
    $listener.LocalAddress = '0.0.0.0'
    Refuses { Assert-LaptopTrialListenerOwner -Connections @($listener) -Origin 'https://localhost:50443' -HostProcessId 42 } 'wildcard listener cannot satisfy loopback trial'
    $listener.LocalAddress = '127.0.0.1'
    foreach ($address in @('0.0.0.0', '127.0.0.1')) {
        $extra = [pscustomobject]@{ LocalAddress = $address; LocalPort = 50444; OwningProcess = 42; State = 'Listen' }
        Refuses { Assert-LaptopTrialListenerOwner -Connections @($listener, $extra) -Origin 'https://localhost:50443' -HostProcessId 42 } 'Host cannot expose an additional listener on another port'
    }

    if ($Windows) {
        if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) { throw 'Windows test mode requires Windows; it is not skipped.' }
        Test-InitializeCertificate (Get-Module LaptopTrial.Runtime) $valid $package $scratch
        $state = Join-Path $scratch 'private-state'
        New-LaptopTrialPrivateDirectory -Path $state
        $secretPath = Join-Path $state 'protected.bin'
        Write-LaptopTrialProtectedJson -Path $secretPath -Value @{ privateValue = 'not-plaintext'; schemaVersion = 1 }
        Check ((Read-LaptopTrialProtectedJson -Path $secretPath).privateValue -ceq 'not-plaintext') 'actual Windows DPAPI round trip'
        Check (-not ([Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes($secretPath))).Contains('not-plaintext')) 'private state is not plaintext'
        Write-LaptopTrialProtectedJson -Path $secretPath -Value @{ privateValue = 'replacement-private-value'; schemaVersion = 1 }
        Check ((Read-LaptopTrialProtectedJson -Path $secretPath).privateValue -ceq 'replacement-private-value') 'existing Windows DPAPI state is atomically replaced and decrypts'
        Check (@(Get-ChildItem -LiteralPath $state -File).Count -eq 1) 'state replacement leaves no backup or temporary file'
        Assert-LaptopTrialPrivatePath -Path $state
        Assert-LaptopTrialPrivatePath -Path $secretPath
        $before = (Get-FileHash -LiteralPath $secretPath).Hash
        Stop-LaptopTrialOwnedProcesses -Processes @() -PackageHash ('a' * 64)
        Check ((Get-FileHash -LiteralPath $secretPath).Hash -ceq $before) 'stopping no owned processes retains private state'

        # A real child outlives the PowerShell launcher, then Stop validates its
        # actual Windows SID/PID/start time/path/command line before termination.
        $module = Get-Module LaptopTrial.Runtime
        $hash = (Test-LaptopTrialPackage $package).ManifestHash
        $executable = Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe'
        $launcher = Join-Path $scratch 'launch-child.ps1'
        $childScript = Join-Path $scratch 'owned-child.ps1'
        $launcherExitedSignal = Join-Path $state 'launcher-exited.signal'
        $record = Join-Path $state 'child.json'
        $logPrefix = Join-Path $state 'child'
        @'
param($LauncherExitedSignal)
$deadline = [DateTime]::UtcNow.AddSeconds(30)
while (-not [IO.File]::Exists($LauncherExitedSignal) -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 100 }
if (-not [IO.File]::Exists($LauncherExitedSignal)) { exit 3 }
[Console]::WriteLine('after-launcher-exit')
Start-Sleep -Seconds 90
'@ | Set-Content -LiteralPath $childScript -Encoding UTF8
        @'
param($ModulePath, $Executable, $Directory, $LogPrefix, $Record, $Hash, $ChildScript, $LauncherExitedSignal)
$ErrorActionPreference = 'Stop'
Import-Module $ModulePath -Force
$info = New-LaptopTrialProcessStartInfo -Executable $Executable -Arguments @('-NoLogo', '-NoProfile', '-NonInteractive', '-File', $ChildScript, $LauncherExitedSignal) -WorkingDirectory $Directory -Settings @{}
$identity = & (Get-Module LaptopTrial.Runtime) { param($i,$h,$l) Start-LaptopTrialProcess $i $h $l } $info $Hash $LogPrefix
$identity | ConvertTo-Json | Set-Content -LiteralPath $Record -Encoding UTF8
'@ | Set-Content -LiteralPath $launcher -Encoding UTF8
        # A native PowerShell pipeline drains inherited output pipes until all
        # descendants close them. Wait only for the launcher handle, with no
        # redirected outer streams, so that wait cannot consume the child's life.
        $launcherInfo = New-LaptopTrialProcessStartInfo -Executable $executable -Arguments @('-NoLogo', '-NoProfile', '-NonInteractive', '-File', $launcher, $modulePath, $executable, $state, $logPrefix, $record, $hash, $childScript, $launcherExitedSignal) -WorkingDirectory $scratch -Settings @{}
        $launcherProcess = [Diagnostics.Process]::Start($launcherInfo)
        try {
            [void] $launcherProcess.Handle
            Check ($launcherProcess.WaitForExit(10000)) 'separate Windows launcher exits while its child is still waiting'
            Check ($launcherProcess.ExitCode -eq 0) 'separate Windows launcher exits successfully'
        } finally {
            if (-not $launcherProcess.HasExited) { $launcherProcess.Kill(); [void] $launcherProcess.WaitForExit(5000) }
            $launcherProcess.Dispose()
        }
        $child = Get-Content -LiteralPath $record -Raw | ConvertFrom-Json
        $owned = [Diagnostics.Process]::GetProcessById([int] $child.pid)
        [void] $owned.Handle
        $originFile = $null
        $originCreated = $false
        try {
            Check (-not $owned.HasExited) 'real child outlives the separate Windows launcher'
            [IO.File]::WriteAllText($launcherExitedSignal, 'launcher exited')
            $deadline = [DateTime]::UtcNow.AddSeconds(10)
            while ([DateTime]::UtcNow -lt $deadline -and -not (Read-ActiveLog ($logPrefix + '.stdout.log')).Contains('after-launcher-exit')) { Start-Sleep -Milliseconds 100 }
            Check ((Read-ActiveLog ($logPrefix + '.stdout.log')).Contains('after-launcher-exit')) 'redirected log stays usable after the launcher exits'
            foreach ($field in @('startTimeUtcTicks', 'commandLine')) {
                $wrong = $child | ConvertTo-Json | ConvertFrom-Json; $wrong.$field = 'wrong'
                Refuses { Stop-LaptopTrialOwnedProcesses -Processes @([pscustomobject]@{ kind = 'host'; identity = $wrong }) -PackageHash $hash } ('real child is not terminated for wrong ' + $field)
                Check (-not $owned.HasExited) 'unmatched live process remains alive'
            }
            $socket = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
            $socket.Start(); $port = ([Net.IPEndPoint] $socket.LocalEndpoint).Port; $socket.Stop()
            $configuration = $valid | ConvertTo-Json | ConvertFrom-Json
            $configuration.origin = 'https://127.0.0.1:' + $port
            $database = [pscustomobject]@{ server = 'TEST-INSTANCE'; version = '14.test'; edition = 'test fixture'; database = 'TEST-DATABASE'; databaseId = '7'; created = '2026-11-30T01:00:00'; deploymentEpoch = [Guid]::NewGuid().ToString('D') }
            $saved = [pscustomobject]@{ schemaVersion = 1; stateRoot = $state; packageRoot = $package; packageHash = $hash; sourceSha = ('a' * 40); ownerSid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value; configuration = $configuration; database = $database; hostProcess = $child; desktopProcess = $null }
            $reserved = & $module { param($s,$d) Get-LaptopTrialBinding $s $d } $saved $database
            $originFile = & $module { param($o) Get-LaptopTrialOriginPath $o } $configuration.origin
            if (Test-Path -LiteralPath $originFile) { throw 'Test origin is already reserved; do not overwrite it.' }
            Write-LaptopTrialProtectedJson -Path $originFile -Value $reserved -CreateOnly
            $originCreated = $true
            Write-LaptopTrialProtectedJson -Path (Join-Path $state 'state.bin') -Value $saved -CreateOnly
            $reservedHash = (Get-FileHash -LiteralPath $originFile).Hash
            $stopped = Stop-LaptopTrial -PackageRoot $package -StateRoot $state
            Check ($stopped.status -ceq 'STOPPED' -and $owned.WaitForExit(1000)) 'actual Stop terminates the exactly owned process'
            $retained = Read-LaptopTrialProtectedJson (Join-Path $state 'state.bin')
            Check ($null -eq $retained.hostProcess -and $retained.database.deploymentEpoch -ceq $database.deploymentEpoch) 'Stop retains database identity and clears only process receipt'
            Check ((Get-FileHash -LiteralPath $originFile).Hash -ceq $reservedHash) 'Stop retains its origin reservation'
            Check ((Get-FileHash -LiteralPath $secretPath).Hash -ceq $before) 'Stop retains preexisting private recovery data'
            Check ([IO.File]::ReadAllText($logPrefix + '.stdout.log').Contains('after-launcher-exit')) 'Stop retains process logs'
            $retained.configuration.origin = 'https://localhost:50443'
            Write-LaptopTrialProtectedJson -Path (Join-Path $state 'state.bin') -Value $retained
            Refuses { Stop-LaptopTrial -PackageRoot $package -StateRoot $state } 'changed saved origin cannot acquire a different reservation'

            $failedLog = Join-Path $state 'failed-start'
            $failedInfo = New-LaptopTrialProcessStartInfo -Executable $executable -Arguments @('-NoLogo', '-NoProfile', '-NonInteractive', '-Command', "[Console]::WriteLine('failed-start-log'); Start-Sleep -Seconds 90") -WorkingDirectory $state -Settings @{}
            $failedStart = & $module { param($i,$h,$l) Start-LaptopTrialProcess $i $h $l -KeepHandle } $failedInfo $hash $failedLog
            $failedProcess = $failedStart.process
            [void] $failedProcess.Handle
            try {
                & $module { param($process) Stop-LaptopTrialCreatedProcess $process } $failedProcess
                Check ($failedProcess.WaitForExit(1000)) 'failed start stops only its freshly created verified Host'
                Check (Test-Path -LiteralPath ($failedLog + '.stdout.log')) 'failed-start cleanup retains diagnostic logs'
            } finally {
                if (-not $failedProcess.HasExited) { $failedProcess.Kill(); [void] $failedProcess.WaitForExit(5000) }
                $failedProcess.Dispose()
            }
        } finally {
            if (-not $owned.HasExited) { $owned.Kill(); [void] $owned.WaitForExit(5000) }
            $owned.Dispose()
            if ($originCreated) { Remove-Item -LiteralPath $originFile -Force }
        }
        & icacls.exe $secretPath /grant '*S-1-5-32-545:(R)' | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'TEST FAIL: failed to set fixture DACL' }
        Refuses { Read-LaptopTrialProtectedJson -Path $secretPath } 'broad private-state ACL refused before decryption'

        . (Join-Path $PSScriptRoot 'Test-LaptopTrialRecovery.ps1')
        Test-LaptopTrialRecovery $module $package $scratch $valid $FixtureTrustStore
    }

    Write-Output ('LAPTOP_TRIAL_TESTS_PASS: passed=' + $script:passed + '; windows=' + $Windows.IsPresent)
} finally {
    Remove-Item -LiteralPath $scratch -Recurse -Force -ErrorAction SilentlyContinue
}
