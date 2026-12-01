# A-only verification of the real extracted product. No SQL or attended B claim.
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $PackageRoot,
    [Parameter(Mandatory)] [string] $ExpectedSourceSha,
    [Parameter(Mandatory)] [string] $ScratchRoot,
    [Parameter(Mandatory)] [string] $OutputReport
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT -or -not [Environment]::Is64BitProcess) { throw 'LaptopArtifact.WindowsX64Required' }
if ($PSVersionTable.PSVersion.Major -ne 5 -or $PSVersionTable.PSVersion.Minor -ne 1) { throw 'LaptopArtifact.WindowsPowerShell51Required' }
$package = [IO.Path]::GetFullPath($PackageRoot).TrimEnd('\')
$scratch = [IO.Path]::GetFullPath($ScratchRoot).TrimEnd('\')
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
if ($package.StartsWith($repo.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase) -or $package -ieq $repo -or
    (Test-Path -LiteralPath $scratch) -or $scratch.StartsWith($package + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'LaptopArtifact.IsolatedPathsRequired' }
[IO.Directory]::CreateDirectory($scratch) | Out-Null
Import-Module (Join-Path $package 'LaptopTrial.Runtime.psm1') -Force
$admitted = Test-LaptopTrialPackage -PackageRoot $package
if ($admitted.SourceSha -cne $ExpectedSourceSha) { throw 'LaptopArtifact.SourceMismatch' }
$checks = [Collections.Generic.List[string]]::new()
$checks.Add('Exact source and complete extracted inventory')

# Shared net48 projects must be rebuilt for each component's architecture.
# A clean Git checkout alone does not isolate MSBuild's shared obj/bin caches.
$architectureCounts = [ordered]@{}
foreach ($component in @('desktop', 'security-admin')) {
    $expectedArchitecture = if ($component -eq 'desktop') { 'X86' } else { 'MSIL' }
    $managedFiles = @(Get-ChildItem -LiteralPath (Join-Path $package $component) -Filter 'MyDmsVn.*' -File | Where-Object Extension -in @('.exe', '.dll'))
    if ($managedFiles.Count -lt 3) { throw 'LaptopArtifact.ManagedComponentsMissing' }
    foreach ($file in $managedFiles) {
        $architecture = [Reflection.AssemblyName]::GetAssemblyName($file.FullName).ProcessorArchitecture.ToString()
        if ($architecture -cne $expectedArchitecture) {
            Write-Output ('LAPTOP_PE_MISMATCH: component=' + $component + '; file=' + $file.Name + '; expected=' + $expectedArchitecture + '; actual=' + $architecture)
            throw 'LaptopArtifact.ManagedArchitectureMismatch'
        }
    }
    $architectureCounts[$component] = $managedFiles.Count
}
$checks.Add('Actual managed PE headers: Desktop X86, security admin and dependencies MSIL')

function Run-Product([string] $Executable, [string[]] $Arguments, [hashtable] $Settings, [int] $TimeoutSeconds = 60) {
    $info = New-LaptopTrialProcessStartInfo -Executable $Executable -Arguments $Arguments -WorkingDirectory $scratch -Settings $Settings
    $info.RedirectStandardOutput = $true; $info.RedirectStandardError = $true
    $process = [Diagnostics.Process]::Start($info)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync(); $stderr = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
            $process.Kill(); $process.WaitForExit()
            throw 'LaptopArtifact.ProcessTimedOut'
        }
        return [pscustomobject]@{ ExitCode = $process.ExitCode; Out = $stdout.GetAwaiter().GetResult(); Error = $stderr.GetAwaiter().GetResult() }
    } finally { $process.Dispose() }
}

# Copy only the native host and 10.0 shared frameworks. The child has no SDK,
# current directory or DOTNET_ROOT pointing at the checkout/build installation.
$installedDotnet = (Get-Command dotnet -CommandType Application -ErrorAction Stop).Source
$installedRoot = Split-Path -Parent $installedDotnet
$runtime = Join-Path $scratch 'runtime-only'
[IO.Directory]::CreateDirectory($runtime) | Out-Null
Copy-Item -LiteralPath $installedDotnet -Destination (Join-Path $runtime 'dotnet.exe')
$fxr = @(Get-ChildItem -LiteralPath (Join-Path $installedRoot 'host\fxr') -Directory | Where-Object Name -match '^10\.0\.[0-9]+$' | Sort-Object { [version] $_.Name } -Descending)
if ($fxr.Count -eq 0) { throw 'LaptopArtifact.RuntimeMissing' }
[IO.Directory]::CreateDirectory((Join-Path $runtime 'host\fxr')) | Out-Null
Copy-Item -LiteralPath $fxr[0].FullName -Destination (Join-Path $runtime 'host\fxr') -Recurse
foreach ($framework in @('Microsoft.NETCore.App', 'Microsoft.AspNetCore.App')) {
    $versions = @(Get-ChildItem -LiteralPath (Join-Path $installedRoot ('shared\' + $framework)) -Directory | Where-Object Name -match '^10\.0\.[0-9]+$' | Sort-Object { [version] $_.Name } -Descending)
    if ($versions.Count -eq 0) { throw 'LaptopArtifact.RuntimeMissing' }
    $destination = Join-Path $runtime ('shared\' + $framework)
    [IO.Directory]::CreateDirectory($destination) | Out-Null
    Copy-Item -LiteralPath $versions[0].FullName -Destination $destination -Recurse
}
$dotnet = Join-Path $runtime 'dotnet.exe'
$runtimeEnvironment = @{ DOTNET_ROOT = $runtime; DOTNET_MULTILEVEL_LOOKUP = '0'; DOTNET_NOLOGO = '1' }
$sdkInventory = Run-Product $dotnet @('--list-sdks') $runtimeEnvironment
if ($sdkInventory.ExitCode -ne 0 -or -not [string]::IsNullOrWhiteSpace($sdkInventory.Out) -or (Test-Path -LiteralPath (Join-Path $runtime 'sdk'))) { throw 'LaptopArtifact.SdkLeakedIntoRuntime' }
$runtimeInventory = Run-Product $dotnet @('--list-runtimes') $runtimeEnvironment
if ($runtimeInventory.ExitCode -ne 0) { throw 'LaptopArtifact.RuntimeInventoryFailed' }
Assert-LaptopTrialRuntimeInventory -Lines ($runtimeInventory.Out -split '\r?\n')
$checks.Add('NETCore and ASP.NET Core 10 runtimes, zero installed SDKs')

$routesResult = Run-Product $dotnet @((Join-Path $package 'host\MyDmsVn.Server.AspNetCoreHost.dll'), '--list-routes') $runtimeEnvironment
if ($routesResult.ExitCode -ne 0) { throw 'LaptopArtifact.HostInventoryFailed' }
# Windows PowerShell 5.1 emits the JSON array as one pipeline object. Assign it
# directly so @(...pipeline...) does not add an extra array dimension.
$routes = ConvertFrom-Json -InputObject $routesResult.Out
if ($routes -isnot [Array]) { throw 'LaptopArtifact.RouteInventoryNotArray' }
$expected = (Get-Content -LiteralPath (Join-Path $repo 'docs\contracts\vps-10-route-migration.json') -Raw | ConvertFrom-Json).routes
$actualIds = @($routes | ForEach-Object { $_.httpMethod + ' ' + $_.path } | Sort-Object -Unique)
$expectedIds = @($expected | ForEach-Object { $_.httpMethod + ' ' + $_.path } | Sort-Object -Unique)
$routeDifferences = @(Compare-Object -ReferenceObject $expectedIds -DifferenceObject $actualIds -CaseSensitive)
Write-Output ('LAPTOP_ROUTE_COUNTS: total=' + $routes.Count + '; actual_unique=' + $actualIds.Count + '; expected_unique=' + $expectedIds.Count + '; differences=' + $routeDifferences.Count)
if ($routes.Count -ne 57 -or $actualIds.Count -ne 57 -or $expectedIds.Count -ne 57 -or
    @($routes | Where-Object activeOwner -cne 'native').Count -ne 0 -or
    $routeDifferences.Count -ne 0) { throw 'LaptopArtifact.RouteDrift' }
$checks.Add('Actual native Host: all 57 frozen routes, runtime-only')

$migrator = Run-Product $dotnet @((Join-Path $package 'migrator\MyDmsVn.Server.FluentMigrator.Cli.dll'), 'migrate', 'schema18') $runtimeEnvironment
if ($migrator.ExitCode -ne 2 -or $migrator.Error -notmatch '^Migration\.OperatorApprovalRequired:') { throw 'LaptopArtifact.MigrationGuardFailed' }
$checks.Add('Actual FluentMigrator: refuses missing operator approval before SQL')
$catalogResult = Run-Product (Join-Path $package 'security-admin\MyDmsVn.Server.DbMigrator.exe') @('permissions', 'list', '--format', 'json') @{}
if ($catalogResult.ExitCode -ne 0) {
    # This command is SQL-free, with all product credentials removed from its
    # environment. Preserve the actual loader/command failure for diagnosis.
    Write-Output ('LAPTOP_ADMIN_EXIT: ' + $catalogResult.ExitCode)
    Write-Output $catalogResult.Error.Substring(0, [Math]::Min(4096, $catalogResult.Error.Length))
    throw 'LaptopArtifact.SecurityAdminFailed'
}
$catalog = $catalogResult.Out | ConvertFrom-Json
if ($catalog.catalogDigest -cnotmatch '^[0-9a-f]{64}$' -or @($catalog.items).Count -eq 0) { throw 'LaptopArtifact.PermissionCatalogEmpty' }
$checks.Add('Actual net48 security admin: nonempty permission catalog')

$bootstrap = Run-Product (Join-Path $package 'security-admin\MyDmsVn.Server.DbMigrator.exe') @(
    'security', 'bootstrap-superuser', '--server', 'FIXTURE\SQL', '--target', 'FixtureDB'
) @{
    MYDMSVN_MIGRATION_SQLSERVER_CONNECTION_STRING = 'Server=never-open-fixture;Database=FixtureDB;Password=bootstrap-fixture-secret'
    MYDMSVN_MIGRATION_SQLSERVER_CONNECTION_STRING_FILE = (Join-Path $scratch 'nonexistent-fixture.connection')
}
if ($bootstrap.ExitCode -ne 2 -or $bootstrap.Error -notmatch '^SecurityBootstrap\.Failed: Both MYDMSVN_MIGRATION_SQLSERVER_CONNECTION_STRING and MYDMSVN_MIGRATION_SQLSERVER_CONNECTION_STRING_FILE are set\.' -or
    -not [string]::IsNullOrWhiteSpace($bootstrap.Out) -or $bootstrap.Error.Contains('bootstrap-fixture-secret')) { throw 'LaptopArtifact.BootstrapSourceGuardFailed' }
$checks.Add('Actual net48 security admin: ambiguous migration sources refused before SQL')

$desktop = Run-Product (Join-Path $package 'desktop\MyDmsVn.Desktop.App.exe') @('--smoke-test', '--LaptopTrialLaunchId=00000000000000000000000000000000') @{
    MYDMSVN_DESKTOP_API_ORIGIN = 'https://localhost:59443'; MYDMSVN_DESKTOP_OPERATION_MODE = 'master-write-v1'
}
if ($desktop.ExitCode -ne 0) { throw 'LaptopArtifact.DesktopSmokeFailed' }
$checks.Add('Actual net48 x86 Desktop: login-form smoke and clean exit')

# Exercise the shipped entry point against a bound, incomplete local profile.
# This must stop before attempting SQL, runtime startup or any process change.
$pendingRoot = Join-Path $scratch 'pending-profile'
New-LaptopTrialPrivateDirectory $pendingRoot
$pendingFile = Join-Path $pendingRoot 'initialize.bin'
Write-LaptopTrialProtectedJson $pendingFile ([pscustomobject]@{
    schemaVersion = 1; stateRoot = $pendingRoot; packageRoot = $package; packageHash = $admitted.ManifestHash
    ownerSid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    configuration = [pscustomobject]@{
        schemaVersion = 1; origin = 'https://localhost:59443'; superuserUsername = 'fixture'
        sqlConnectionString = 'Server=fixture;Initial Catalog=MyDmsVnTrial;Encrypt=True;TrustServerCertificate=False'
        certificatePath = (Join-Path $pendingRoot 'host.pfx'); certificatePassword = 'fixture'
    }
}) -CreateOnly
$pendingHash = (Get-FileHash -LiteralPath $pendingFile).Hash
$windowsPowerShell = Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe'
$pending = Run-Product $windowsPowerShell @('-NoProfile', '-NonInteractive', '-File', (Join-Path $package 'Invoke-MyDmsVnLaptopTrial.ps1'), '-Action', 'Verify', '-StateRoot', $pendingRoot) $runtimeEnvironment
$pendingResult = $pending.Out | ConvertFrom-Json
if ($pending.ExitCode -ne 2 -or $pendingResult.status -cne 'REFUSED' -or $pendingResult.code -cne 'LaptopTrial.InitializationIncomplete' -or
    (Get-FileHash -LiteralPath $pendingFile).Hash -cne $pendingHash -or (Test-Path -LiteralPath (Join-Path $pendingRoot 'state.bin'))) {
    throw 'LaptopArtifact.PendingProfileRefusalFailed'
}
$checks.Add('Shipped launcher refuses a bound incomplete profile and preserves its receipt')

# Mutate a copy, preserving the deliverable. This executes the shipped validator.
$tampered = Join-Path $scratch 'tampered-package'
Copy-Item -LiteralPath $package -Destination $tampered -Recurse
[IO.File]::AppendAllText((Join-Path $tampered 'host\MyDmsVn.Server.AspNetCoreHost.dll'), 'artifact-negative-control')
$refused = $false
try { Test-LaptopTrialPackage -PackageRoot $tampered | Out-Null } catch {
    if ($_.Exception.Message -cne 'LaptopTrial.ManifestHashMismatch') { throw }
    $refused = $true
}
if (-not $refused) { throw 'LaptopArtifact.TamperedBinaryAccepted' }
Test-LaptopTrialPackage -PackageRoot $package -ExpectedManifestHash $admitted.ManifestHash | Out-Null
$checks.Add('Changed binary refused; deliverable inventory remains unchanged')

$report = [ordered]@{
    status = 'PASS'; sourceSha = $admitted.SourceSha; manifestSha256 = $admitted.ManifestHash
    files = $admitted.FileCount; powershell = $PSVersionTable.PSVersion.ToString(); windows = [Environment]::OSVersion.VersionString
    architectureCheckedFiles = $architectureCounts
    runtimeInventory = @($runtimeInventory.Out.Trim() -split '\r?\n'); checks = $checks.ToArray()
    limitations = @('SQL-free component smoke; not a Windows/SQL2017 lifecycle or business test.', 'Unattended GUI smoke; not attended Windows behavior.', 'B is NOT REQUESTED.')
}
$report | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $OutputReport -Encoding UTF8
Write-Output ('LAPTOP_ARTIFACT_PASS: source_sha=' + $admitted.SourceSha + '; files=' + $admitted.FileCount + '; checks=' + $checks.Count + '; sdk_count=0; routes=57; sql=NOT_RUN; B=NOT_REQUESTED')
