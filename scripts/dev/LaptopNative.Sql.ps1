function Get-LaptopNativeFixtureProfile([string] $Purpose, [int] $Schema) {
    switch -CaseSensitive ($Purpose) {
        'Development' { if ($Schema -eq 23) { return 'development-schema23' } }
        'Integration' {
            switch ($Schema) { 13 { return 'schema13-live' }; 18 { return 'schema18-catalog' }; 23 { return 'schema23-security' } }
        }
    }
    Refuse-LaptopNative 'FixtureSelectionInvalid'
}

function Assert-LaptopNativeFixtureSelection([string] $Purpose, [int] $Schema, [string] $Profile) {
    if ($Profile -cne (Get-LaptopNativeFixtureProfile $Purpose $Schema)) { Refuse-LaptopNative 'FixtureSelectionInvalid' }
}

function Read-LaptopNativeSecret([string] $Path) {
    try {
        $resolved = Resolve-LaptopNativePath $Path
        Assert-LaptopTrialPrivatePath $resolved
        return [IO.File]::ReadAllText($resolved).TrimEnd("`r", "`n")
    } catch { Refuse-LaptopNative 'PrivateSecretFileRequired' }
}

function Assert-LaptopNativeInventory([string] $Root, [object[]] $Expected) {
    $actual = @(Get-LaptopNativeInventory $Root)
    if ($actual.Count -eq 0 -or $actual.Count -ne $Expected.Count) { Refuse-LaptopNative 'ArtifactInventoryMismatch' }
    $indexed = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
    foreach ($file in $Expected) {
        if ($indexed.ContainsKey($file.path)) { Refuse-LaptopNative 'ArtifactInventoryMismatch' }
        $indexed.Add($file.path, $file)
    }
    foreach ($file in $actual) {
        if (-not $indexed.ContainsKey($file.path)) { Refuse-LaptopNative 'ArtifactInventoryMismatch' }
        $recorded = $indexed[$file.path]
        if ($file.bytes -ne $recorded.bytes -or $file.sha256 -cne $recorded.sha256) {
            Refuse-LaptopNative 'ArtifactInventoryMismatch'
        }
    }
}

function Read-LaptopNativePublication([string] $Root, [string] $SourceSha, [string] $ToolsSha) {
    $null = Resolve-LaptopNativePath $Root
    try {
        Assert-LaptopTrialPrivatePath $Root
        $path = Resolve-LaptopNativePath (Join-Path $Root 'publication.json')
        $hash = Get-LaptopNativeHash $path
        $seal = Read-LaptopTrialProtectedJson (Join-Path $Root 'publication.bin')
        if ($seal.sha256 -cne $hash -or $seal.outputPath -ine $Root) { Refuse-LaptopNative 'PublicationSealMismatch' }
        $manifest = Get-Content -Raw -LiteralPath $path | ConvertFrom-Json
        if ($manifest.schemaVersion -ne 1 -or $manifest.kind -cne 'MyDmsVn.LaptopNative.Host' -or
            $manifest.executionMode -cne 'LaptopNative' -or $manifest.backendSourceSha -cne $SourceSha -or
            $manifest.toolsSha -cne $ToolsSha -or $manifest.profile -cne 'LaptopWinX64' -or
            $manifest.rid -cne 'win-x64' -or $manifest.configuration -cne 'Release' -or $manifest.selfContained -ne $false) {
            Refuse-LaptopNative 'PublicationReceiptMismatch'
        }
        $hostPath = Join-Path $Root 'host'
        Assert-LaptopNativeInventory $hostPath @($manifest.files)
        Assert-LaptopNativeHostArtifacts $hostPath
        return [pscustomobject] @{ Root = $Root; HostPath = $hostPath; Receipt = $manifest; Hash = $hash }
    } catch {
        if ($_.Exception.Message -cmatch '^LaptopNative\.[A-Za-z0-9]+$') { throw }
        Refuse-LaptopNative 'PublicationReceiptRequired'
    }
}

function Get-LaptopNativeComponent($Context, $Publication, [ValidateSet('provider', 'migrator', 'grants')] [string] $Kind) {
    $root = Join-Path $Publication.Root $Kind
    $sealPath = Join-Path $Publication.Root ($Kind + '.bin')
    $artifactSha = if ($Kind -ceq 'provider') { $Context.ToolsSha } else { $Context.SourceSha }
    if (Test-Path -LiteralPath $root) {
        try { $receipt = Read-LaptopTrialProtectedJson $sealPath } catch { Refuse-LaptopNative 'ComponentReceiptRequired' }
        if ($receipt.kind -cne $Kind -or $receipt.sha -cne $artifactSha -or
            $receipt.publicationSha256 -cne $Publication.Hash) { Refuse-LaptopNative 'ComponentPinMismatch' }
        Assert-LaptopNativeInventory $root @($receipt.files)
        return $root
    }
    if ($Kind -ceq 'grants') {
        [IO.Directory]::CreateDirectory($root) | Out-Null
        foreach ($name in @('Provision-MyDmsVnWebPrincipals.sql', 'Provision-MyDmsVnDesktopApiGrants.sql')) {
            $file = Resolve-LaptopNativePath (Join-Path $Context.Source ('deployment/sql/' + $name))
            [IO.File]::Copy($file, (Join-Path $root $name), $false)
        }
    } else {
        $project = if ($Kind -ceq 'provider') {
            Join-Path $Context.Tools 'tools/MyDmsVn.LaptopDev.SqlFixture/MyDmsVn.LaptopDev.SqlFixture.csproj'
        } else { Join-Path $Context.Source 'src/MyDmsVn.Server.FluentMigrator.Cli/MyDmsVn.Server.FluentMigrator.Cli.csproj' }
        $directory = Split-Path -Parent (Resolve-LaptopNativePath $project)
        $framework = if ($Kind -ceq 'provider') { 'net10.0-windows' } else { 'net10.0' }
        $exe = Invoke-LaptopNativeCommand dotnet @('--version') $directory
        if ($exe.ExitCode -ne 0 -or $exe.Output -cne $script:SdkVersion) { Refuse-LaptopNative 'ComponentSdkUnavailable' }
        $build = Join-Path $Publication.Root ($Kind + '-build')
        if (Test-Path -LiteralPath $build) { Refuse-LaptopNative 'IncompleteComponentBuild' }
        $sourceRoot = if ($Kind -ceq 'provider') { $Context.Tools } else { $Context.Source }
        $nugetConfig = Resolve-LaptopNativePath (Join-Path $sourceRoot 'NuGet.config')
        $flags = @('-p:Configuration=Release', '-p:UseAppHost=false', "-p:ArtifactsPath=$build", '-nodeReuse:false',
            "-p:DirectoryBuildTargetsPath=$(Join-Path $sourceRoot 'Directory.Build.targets')")
        if ($Kind -ceq 'migrator') { $flags += '-p:Vps04Server=true' }
        $restore = Invoke-LaptopNativeCommand dotnet (@('restore', $project, '--locked-mode', '--configfile', $nugetConfig) + $flags) $directory 600
        if ($restore.ExitCode -ne 0) { Refuse-LaptopNative 'ComponentLockedRestoreFailed' }
        $publish = Invoke-LaptopNativeCommand dotnet (@('publish', $project, '-c', 'Release', '-f', $framework, '--no-restore', '-warnaserror', '-o', $root) + $flags) $directory 900
        if ($publish.ExitCode -ne 0) { Refuse-LaptopNative 'ComponentPublishFailed' }
    }
    Assert-LaptopNativeCheckout $Context.Source $Context.SourceSha Source -CheckClean
    Assert-LaptopNativeCheckout $Context.Tools $Context.ToolsSha Tools -CheckClean
    $files = @(Get-LaptopNativeInventory $root | Sort-Object path)
    if ($files.Count -eq 0) { Refuse-LaptopNative 'ComponentArtifactMissing' }
    Write-LaptopTrialProtectedJson $sealPath @{
        kind = $Kind; sha = $artifactSha; publicationSha256 = $Publication.Hash; files = $files
    } -CreateOnly
    return $root
}

function Invoke-LaptopNativeSql($Context, $Publication, [string] $ConfigPath, $Config, [string] $Action, [long] $ActionTarget = 0) {
    $required = switch -CaseSensitive ($Action) {
        'Create' { 'provisioningConnectionStringFile'; 'migrationConnectionStringFile' }
        'Migrate' { 'migrationConnectionStringFile'; 'backupVerificationConnectionStringFile' }
        'Seed' { 'migrationConnectionStringFile'; 'actorPasswordFile' }
        'Verify' { 'migrationConnectionStringFile' }
    }
    foreach ($name in @($required | Where-Object { $_ })) {
        if (-not $Config.PSObject.Properties[$name] -or -not (Test-Path -LiteralPath $Config.$name -PathType Leaf)) {
            Refuse-LaptopNative ($name.Substring(0, 1).ToUpperInvariant() + $name.Substring(1) + 'Required')
        }
        try { Assert-LaptopTrialPrivatePath $Config.$name } catch { Refuse-LaptopNative 'PrivateSecretFileRequired' }
    }
    if (-not (Test-Path -LiteralPath $Config.sqlConnectionStringFile -PathType Leaf)) { Refuse-LaptopNative 'RuntimeConnectionFileRequired' }
    if ($Config.purpose -ceq 'Integration' -and (-not $Config.PSObject.Properties['oracleConnectionStringFile'] -or
        -not (Test-Path -LiteralPath $Config.oracleConnectionStringFile -PathType Leaf))) { Refuse-LaptopNative 'OracleConnectionFileRequired' }
    if ($Action -ceq 'Migrate' -and (-not $Config.PSObject.Properties['backupPath'] -or
        -not $Config.PSObject.Properties['maintenanceAcknowledgement'] -or
        $Config.maintenanceAcknowledgement -cne 'approved-maintenance-and-verified-backup')) {
        Refuse-LaptopNative 'ExplicitBackupAcknowledgementRequired'
    }
    if ($Action -cin @('AdmitRuntime', 'ObserveSale') -and -not (Test-Path -LiteralPath (Join-Path $Publication.Root 'provider') -PathType Container)) {
        Refuse-LaptopNative 'ComponentReceiptRequired'
    }
    $provider = Get-LaptopNativeComponent $Context $Publication provider
    $component = $Publication.Root
    if ($Action -ceq 'Seed') { $component = Get-LaptopNativeComponent $Context $Publication grants }
    if ($Action -ceq 'Migrate' -or ($Action -ceq 'Create' -and
        $Config.PSObject.Properties['sqlTlsMode'] -and $Config.sqlTlsMode -ceq 'EncryptedLoopback')) {
        $component = Get-LaptopNativeComponent $Context $Publication migrator
    }
    $fixture = Resolve-LaptopNativePath (Join-Path $Context.Tools ('scripts/dev/fixtures/' + $Config.fixtureProfile + '.json'))
    $dll = Resolve-LaptopNativePath (Join-Path $provider 'MyDmsVn.LaptopDev.SqlFixture.dll')
    if (-not (Test-Path -LiteralPath $dll -PathType Leaf)) { Refuse-LaptopNative 'ComponentArtifactMissing' }
    $target = if ($ActionTarget) { $ActionTarget } else { $Config.schemaTarget }
    $arguments = @($dll, 'LaptopNative', $Action, (Resolve-LaptopNativePath $ConfigPath), $fixture, $Publication.HostPath,
        $component, $Context.SourceSha, $Context.ToolsSha, [string] $target)
    $info = New-LaptopNativeProcessInfo (Get-LaptopNativeDotNet) $arguments $provider @{}
    $result = Invoke-LaptopNativeProcess $info 650
    if ($result.ExitCode -ne 0) {
        if ($result.Error -cmatch '^LaptopNative\.[A-Za-z0-9]+$') { throw $result.Error }
        Refuse-LaptopNative 'NativeSqlProviderFailed'
    }
    return ($result.Output | ConvertFrom-Json)
}

function Write-LaptopNativeFixture($Context, $Publication, $Config, $Verified) {
    $receipt = [ordered] @{
        schemaVersion = 1; executionMode = 'LaptopNative'; status = 'VERIFIED'
        backendSourceSha = $Context.SourceSha; toolsSha = $Context.ToolsSha; publicationSha256 = $Publication.Hash
        purpose = $Config.purpose; schemaTarget = $Config.schemaTarget; fixtureId = $Config.fixtureId
        profile = $Config.fixtureProfile; httpsOrigin = $Config.httpsOrigin
        manifestSha256 = Get-LaptopNativeHash (Join-Path $Context.Tools ('scripts/dev/fixtures/' + $Config.fixtureProfile + '.json'))
        sql = $Verified.sql; dualJournalSha256 = $Verified.dualJournalSha256
        actors = $Verified.actors; catalog = $Verified.catalog
        owner = $Verified.fixture.owner; supportedProbes = $Verified.fixture.supportedProbes; deferredProbes = $Verified.fixture.deferredProbes
    }
    $path = Join-Path $Publication.Root 'fixture.json'
    $sealPath = Join-Path $Publication.Root 'fixture.bin'
    if (Test-Path -LiteralPath $path) {
        $null = Read-LaptopNativeFixture $Publication
        # Re-verification must observe the same bound receipt. A new source or
        # origin needs a new publication directory with an explicit Verify.
        $old = Get-Content -Raw -LiteralPath $path | ConvertFrom-Json
        if (($old | ConvertTo-Json -Depth 20 -Compress) -cne ($receipt | ConvertTo-Json -Depth 20 -Compress)) {
            Refuse-LaptopNative 'FixtureReceiptChanged'
        }
        return $old
    }
    Write-LaptopNativeReceipt $path $receipt
    Write-LaptopTrialProtectedJson $sealPath @{
        sha256 = Get-LaptopNativeHash $path; publicationSha256 = $Publication.Hash
        stateRoot = Resolve-LaptopNativePath $Config.stateRoot
    } -CreateOnly
    return $receipt
}

function Read-LaptopNativeFixture($Publication) {
    try {
        $path = Resolve-LaptopNativePath (Join-Path $Publication.Root 'fixture.json')
        $seal = Read-LaptopTrialProtectedJson (Join-Path $Publication.Root 'fixture.bin')
        if ($seal.sha256 -cne (Get-LaptopNativeHash $path) -or $seal.publicationSha256 -cne $Publication.Hash) {
            Refuse-LaptopNative 'FixtureReceiptChanged'
        }
        return [pscustomobject] @{
            Receipt = Get-Content -Raw -LiteralPath $path | ConvertFrom-Json
            Hash = $seal.sha256; StateRoot = $seal.stateRoot
        }
    } catch {
        if ($_.Exception.Message -cmatch '^LaptopNative\.[A-Za-z0-9]+$') { throw }
        Refuse-LaptopNative 'FixtureReceiptRequired'
    }
}

function Invoke-LaptopNativeDatabaseAction($Context, [string] $ConfigPath, [string] $Purpose, [int] $SchemaTarget,
    [string] $FixtureProfile, [string] $Action, [int] $MigrationTarget) {
    $config = Read-LaptopNativeConfig $ConfigPath $Context.SourceSha $Context.ToolsSha @($Context.Source, $Context.Tools, $Context.Output)
    if ($config.purpose -cne $Purpose -or $config.schemaTarget -ne $SchemaTarget -or $config.fixtureProfile -cne $FixtureProfile) {
        Refuse-LaptopNative 'FixtureSelectionMismatch'
    }
    $binding = $config.expectedSqlServerName + '|' + $config.expectedSqlDatabaseName
    $sqlLock = New-LaptopNativeLock Database $binding
    $outputLock = $null
    try {
        $outputLock = New-LaptopNativeLock Output $Context.Output
        $publication = Read-LaptopNativePublication $Context.Output $Context.SourceSha $Context.ToolsSha
        if ($Action -cin @('Create','Migrate','Seed')) { Assert-LaptopNativeDatabaseOffline $config }
        $result = Invoke-LaptopNativeSql $Context $publication $ConfigPath $config $Action $MigrationTarget
        if ($Action -ceq 'Verify' -or $Action -ceq 'Seed') { return (Write-LaptopNativeFixture $Context $publication $config $result) }
        return $result
    } finally {
        if ($null -ne $outputLock) { $outputLock.ReleaseMutex(); $outputLock.Dispose() }
        $sqlLock.ReleaseMutex(); $sqlLock.Dispose()
    }
}
