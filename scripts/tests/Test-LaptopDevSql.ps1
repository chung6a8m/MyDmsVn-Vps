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
$dev = Join-Path (Split-Path -Parent $PSScriptRoot) 'dev'
$runtime = Import-Module (Join-Path $dev 'LaptopNative.Runtime.psm1') -PassThru -DisableNameChecking

function Invoke-SmokeRequest([string] $Origin, [string] $Route, [string] $Method, [hashtable] $Headers, $Body) {
    $requestHeaders = $Headers.Clone()
    if ($Method -cnotin @('GET', 'HEAD')) {
        $requestHeaders.Origin = $Origin
        $requestHeaders['X-Requested-With'] = 'XMLHttpRequest'
    }
    $options = @{
        Uri = $Origin + $Route; Method = $Method; Headers = $requestHeaders
        TimeoutSec = 10; MaximumRedirection = 0; ErrorAction = 'Stop'
    }
    if ($null -ne $Body) {
        $options.ContentType = 'application/json'
        $options.Body = $Body | ConvertTo-Json -Depth 8 -Compress
    }
    try { return (Invoke-RestMethod @options).data }
    catch {
        if ($_.Exception.PSObject.Properties['Response'] -and $null -ne $_.Exception.Response) {
            throw ('LaptopNative.SmokeHttpStatus' + [int] $_.Exception.Response.StatusCode)
        }
        throw 'LaptopNative.SmokeHttpRequestFailed'
    }
}

try {
    Assert-LaptopNativeMode $ExecutionMode
    if (-not $ConfigPath) { Refuse-LaptopNative 'PrivateConfigRequired' }
    $context = Get-LaptopNativeContext $ExecutionMode $SourcePath $SourceSha $ToolsSha $OutputPath
    & $runtime {
        param($ctx, $settingsPath)
        $config = Read-LaptopNativeConfig $settingsPath $ctx.SourceSha $ctx.ToolsSha @($ctx.Source, $ctx.Tools, $ctx.Output)
        if ($config.purpose -cne 'Integration') { Refuse-LaptopNative 'IntegrationSmokeRequiresNewFixture' }
        foreach ($field in @('provisioningConnectionStringFile','migrationConnectionStringFile','sqlConnectionStringFile',
            'oracleConnectionStringFile','backupVerificationConnectionStringFile','actorPasswordFile')) {
            if (-not $config.PSObject.Properties[$field]) { Refuse-LaptopNative 'SmokePrivateFilesRequired' }
            $null = Read-LaptopNativeSecret $config.$field
        }
        $null = Read-LaptopNativeTls $config
        $mutex = New-LaptopNativeLock Output $ctx.Output
        try { New-LaptopNativeOutput $ctx.Output } finally { $mutex.ReleaseMutex(); $mutex.Dispose() }
    } $context $ConfigPath
    $config = & $runtime {
        param($ctx, $path)
        Read-LaptopNativeConfig $path $ctx.SourceSha $ctx.ToolsSha @($ctx.Source,$ctx.Tools,$ctx.Output)
    } $context $ConfigPath
    $paths = @{
        ExecutionMode = $ExecutionMode; SourcePath = $SourcePath; SourceSha = $SourceSha; ToolsSha = $ToolsSha
        OutputPath = Join-Path $context.Output 'publication'
    }
    $native = $paths.Clone()
    $native.ConfigPath = $ConfigPath
    $stop = $native.Clone()
    $stop.Remove('SourcePath')
    $prep = $native.Clone()
    $prep.Purpose = $config.purpose
    $prep.SchemaTarget = $config.schemaTarget
    $prep.FixtureProfile = $config.fixtureProfile
    $cases = [Collections.Generic.List[object]]::new()
    $running = $false
    $step = 'Publish'
    $manifest = $null
    $fixture = $null
    try {
        $manifest = & (Join-Path $dev 'Publish-LaptopHost.ps1') @paths
        $cases.Add(@{ name = $step; status = 'PASS' })
        foreach ($step in @('Create', 'Migrate', 'Seed', 'Verify')) {
            $fixture = & (Join-Path $dev 'Initialize-LaptopDatabase.ps1') @prep -Action $step
            $cases.Add(@{ name = $step; status = 'PASS' })
        }
        $step = 'Start'
        $started = & (Join-Path $dev 'Start-LaptopBackend.ps1') @native
        $running = $true
        $cases.Add(@{ name = $step; status = 'PASS' })
        $step = 'LoginAndRead'
        $passwords = & $runtime {
            param($path)
            Read-LaptopNativeSecret $path | ConvertFrom-Json
        } $config.actorPasswordFile
        $token = Invoke-SmokeRequest $config.httpsOrigin '/api/v1/auth/login' POST @{} @{
            username = $fixture.owner; password = $passwords.($fixture.owner)
        }
        $passwords = $null
        if (-not $token.accessToken) { Refuse-LaptopNative 'SmokeLoginFailed' }
        $headers = @{ Authorization = 'Bearer ' + $token.accessToken }
        $current = Invoke-SmokeRequest $config.httpsOrigin '/api/v1/auth/me' GET $headers $null
        if ($null -eq $current) { Refuse-LaptopNative 'SmokeReadFailed' }
        $op = Invoke-SmokeRequest $config.httpsOrigin '/api/v1/operations/context' GET $headers $null
        if ($op.deploymentEpoch -cne $fixture.sql.epoch) { Refuse-LaptopNative 'SmokeEpochMismatch' }
        $cases.Add(@{ name = $step; status = 'PASS' })
        $step = 'CreateSalesDraft'
        $headers['Idempotency-Key'] = [Guid]::NewGuid().ToString('D')
        $headers['X-MyDmsVn-Deployment-Epoch'] = $op.deploymentEpoch
        $sale = Invoke-SmokeRequest $config.httpsOrigin '/api/v1/sales-receipts' POST $headers @{
            saleDate = [DateTime]::Today.ToString('yyyy-MM-dd'); customerId = $fixture.catalog.customerId
            employeeId = $fixture.catalog.employeeId; warehouseId = $fixture.catalog.warehouseId
            note = 'LaptopNative bounded smoke'; lines = @(@{
                saleLineId = '0'; productId = $fixture.catalog.productId; qty = '1.2500'; unitPrice = '2.0000'; isGift = $false
            })
        }
        if ($sale.status -cne 'Draft' -or [long] $sale.saleId -le 0) { Refuse-LaptopNative 'SmokeCreateFailed' }
        $cases.Add(@{ name = $step; status = 'PASS' })
        foreach ($step in @('Oracle', 'Restart', 'OracleAfterRestart')) {
            if ($step -ceq 'Restart') {
                $null = & (Join-Path $dev 'Stop-LaptopBackend.ps1') @stop
                $running = $false
                $restart = & (Join-Path $dev 'Start-LaptopBackend.ps1') @native
                $running = $true
                if ($restart.sql.epoch -cne $started.sql.epoch -or
                    $null -eq (Invoke-SmokeRequest $config.httpsOrigin '/api/v1/auth/me' GET @{ Authorization = $headers.Authorization } $null)) {
                    Refuse-LaptopNative 'SmokeRestartBindingChanged'
                }
            } else {
                $observation = & $runtime {
                    param($ctx, $root, $settingsPath, $cfg, $id)
                    $mutex = New-LaptopNativeLock Output $root
                    try {
                        $publication = Read-LaptopNativePublication $root $ctx.SourceSha $ctx.ToolsSha
                        Invoke-LaptopNativeSql $ctx $publication $settingsPath $cfg ObserveSale $id
                    } finally { $mutex.ReleaseMutex(); $mutex.Dispose() }
                } $context $paths.OutputPath $ConfigPath $config ([long] $sale.saleId)
                if ($observation.matchingRows -ne 1) { Refuse-LaptopNative 'OracleSaleMismatch' }
            }
            $cases.Add(@{ name = $step; status = 'PASS' })
        }
    } catch {
        $code = if ($_.Exception.Message -cmatch '^LaptopNative\.[A-Za-z0-9]+$') { $_.Exception.Message } else { 'LaptopNative.SmokeFailed' }
        $cases.Add(@{ name = $step; status = 'FAIL'; code = $code })
        throw $code
    } finally {
        try {
            if ($running) {
                try {
                    $null = & (Join-Path $dev 'Stop-LaptopBackend.ps1') @stop
                    $cases.Add(@{ name = 'Stop'; status = 'PASS' })
                } catch {
                    $cases.Add(@{ name = 'Stop'; status = 'FAIL'; code = 'LaptopNative.SmokeStopFailed' })
                    throw 'LaptopNative.SmokeStopFailed'
                }
            }
        } finally {
            foreach ($name in @('Publish','Create','Migrate','Seed','Verify','Start','LoginAndRead','CreateSalesDraft','Oracle','Restart','OracleAfterRestart','Stop')) {
                if ($name -cnotin @($cases | ForEach-Object { $_.name })) {
                    $cases.Add(@{ name = $name; status = 'NOT_RUN'; reason = 'A required prior step did not complete.' })
                }
            }
            $report = [ordered] @{
                schemaVersion = 1; executionMode = 'LaptopNative'; backendSourceSha = $SourceSha; toolsSha = $ToolsSha
                windows = [Environment]::OSVersion.VersionString; sdk = $context.Sdk; fixtureProfile = $config.fixtureProfile
                schemaTarget = $config.schemaTarget; b = 'NOT_REQUESTED'; scenarios = $cases.ToArray()
                passed = @($cases | Where-Object { $_.status -ceq 'PASS' }).Count
                failed = @($cases | Where-Object { $_.status -ceq 'FAIL' }).Count
                notRun = @($cases | Where-Object { $_.status -ceq 'NOT_RUN' }).Count
                publicationSidecar = 'publication/laptop-verification.json'
            }
            if ($null -ne $manifest) { $report.effectiveProfile = $manifest.profile; $report.lockSha256 = $manifest.lockSha256 }
            if ($null -ne $fixture -and $fixture.status -ceq 'VERIFIED') {
                $report.sql = $fixture.sql; $report.fixtureManifestSha256 = $fixture.manifestSha256
            }
            & $runtime { param($root, $data) Write-LaptopNativeReceipt (Join-Path $root 'laptop-verification.json') $data } $context.Output $report
        }
    }
} catch {
    if ($_.Exception.Message -cmatch '^LaptopNative\.[A-Za-z0-9]+$') { throw $_.Exception.Message }
    throw 'LaptopNative.SmokeFailed'
}
