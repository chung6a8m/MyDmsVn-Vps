# A/build entry point. This script is not shipped as a B runtime dependency.
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $OutputDirectory,
    [string] $SourceSha,
    [ValidateSet('Default', 'LaptopWinX64')] [string] $HostPublishProfile = 'Default'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$output = [IO.Path]::GetFullPath($OutputDirectory).TrimEnd([IO.Path]::DirectorySeparatorChar)
if (Test-Path -LiteralPath $output) { throw 'LaptopTrial.PackageOutputMustBeNew' }
Push-Location $repo
try {
    $actual = [string] (& git rev-parse HEAD)
    if ($LASTEXITCODE -ne 0 -or $actual.Trim() -cnotmatch '^[0-9a-f]{40}$') { throw 'LaptopTrial.SourceShaUnavailable' }
    $actual = $actual.Trim()
    if ($SourceSha -and $SourceSha -cne $actual) { throw 'LaptopTrial.SourceShaMismatch' }
    $SourceSha = $actual
    $dirty = @(& git status --porcelain --untracked-files=all)
    if ($LASTEXITCODE -ne 0 -or $dirty.Count -ne 0) { throw 'LaptopTrial.CleanSourceRequired' }
} finally { Pop-Location }

function Publish-Component([string] $Project, [string] $WorkingDirectory, [string] $Destination, [string] $Framework, [string[]] $Properties) {
    Push-Location $WorkingDirectory
    try {
        & dotnet restore $Project @Properties --locked-mode -v minimal
        if ($LASTEXITCODE -ne 0) { throw 'LaptopTrial.ComponentRestoreFailed' }
        # PlatformTarget changes do not invalidate every shared net48 compiler
        # cache. Clean this component's graph before publishing its actual bits.
        & dotnet clean $Project @Properties -c Release -f $Framework -v minimal
        if ($LASTEXITCODE -ne 0) { throw 'LaptopTrial.ComponentCleanFailed' }
        & dotnet publish $Project @Properties -c Release -f $Framework --no-restore -warnaserror -o $Destination
        if ($LASTEXITCODE -ne 0) { throw 'LaptopTrial.ComponentPublishFailed' }
    } finally { Pop-Location }
}
function Copy-PublishedComponent([string] $Source, [string] $Destination) {
    $sourceRoot = [IO.Path]::GetFullPath($Source).TrimEnd([IO.Path]::DirectorySeparatorChar)
    if (-not (Test-Path -LiteralPath $sourceRoot -PathType Container) -or
        $output.StartsWith($sourceRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or $output -ieq $sourceRoot) { throw 'LaptopTrial.ComponentPathInvalid' }
    $items = @(Get-ChildItem -LiteralPath $sourceRoot -Force -Recurse)
    if (([IO.File]::GetAttributes($sourceRoot) -band [IO.FileAttributes]::ReparsePoint) -ne 0 -or
        @($items | Where-Object { ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 }).Count -ne 0) { throw 'LaptopTrial.ReparsePointRefused' }
    [IO.Directory]::CreateDirectory($Destination) | Out-Null
    foreach ($file in @($items | Where-Object { -not $_.PSIsContainer -and $_.Extension -ne '.pdb' })) {
        if ($file.Extension -in @('.cs', '.csproj', '.sln', '.slnx')) { throw 'LaptopTrial.SourceInPublishedComponent' }
        $relative = $file.FullName.Substring($sourceRoot.Length + 1)
        $target = Join-Path $Destination $relative
        [IO.Directory]::CreateDirectory((Split-Path -Parent $target)) | Out-Null
        [IO.File]::Copy($file.FullName, $target, $false)
    }
}
function Copy-PackageGuide([string] $Name) {
    $source = Join-Path $repo ('docs/runbooks/' + $Name)
    $text = [IO.File]::ReadAllText($source)
    $shipped = @('laptop-product-trial.md', 'prepare-trial-database.md', 'product-handoff.md', 'vps-07b-sql-migration.md', 'master-write-recovery.md', 'permission-cache-handoff.md', 'catalog-lookup-cache-handoff.md')
    $rewritten = [regex]::Replace($text, '(?<!!)\[(?<label>[^\]]+)\]\((?<target>[^)]+)\)', [Text.RegularExpressions.MatchEvaluator] {
        param($match)
        $target = $match.Groups['target'].Value
        if ($target -match '^[A-Za-z][A-Za-z0-9+.-]*:' -or $target.StartsWith('#')) { return $match.Value }
        $fragment = ''; $hashIndex = $target.IndexOf('#')
        if ($hashIndex -ge 0) { $fragment = $target.Substring($hashIndex); $target = $target.Substring(0, $hashIndex) }
        $resolved = [IO.Path]::GetFullPath((Join-Path (Split-Path -Parent $source) $target))
        if (-not $resolved.StartsWith($repo + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { throw 'LaptopTrial.GuideLinkOutsideRepository' }
        $relative = $resolved.Substring($repo.Length + 1).Replace('\', '/')
        $leaf = [IO.Path]::GetFileName($resolved)
        $destination = if ($relative -ceq ('docs/runbooks/' + $leaf) -and $leaf -cin $shipped) { $leaf + $fragment } else { 'https://github.com/chung6a8m/MyDmsVn-Vps/blob/' + $SourceSha + '/' + $relative + $fragment }
        return '[' + $match.Groups['label'].Value + '](' + $destination + ')'
    })
    [IO.File]::WriteAllText((Join-Path $output ('docs/' + $Name)), $rewritten, [Text.UTF8Encoding]::new($false))
}

$temporary = $null
try {
    if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) { throw 'LaptopTrial.WindowsBuildRequired' }
    $temporary = Join-Path ([IO.Path]::GetTempPath()) ('mydmsvn-package-' + [Guid]::NewGuid().ToString('N'))
    [IO.Directory]::CreateDirectory($temporary) | Out-Null
    $DesktopPublishDirectory = Join-Path $temporary 'desktop'; $HostPublishDirectory = Join-Path $temporary 'host'
    $MigratorPublishDirectory = Join-Path $temporary 'migrator'; $SecurityAdminPublishDirectory = Join-Path $temporary 'security-admin'
    # Restore immediately before each publish: conditional Server graphs share obj paths.
    Publish-Component (Join-Path $repo 'src/MyDmsVn.Desktop.App/MyDmsVn.Desktop.App.csproj') $repo $DesktopPublishDirectory 'net48' @('-p:PlatformTarget=x86')
    Publish-Component (Join-Path $repo 'src/MyDmsVn.Server.DbMigrator/MyDmsVn.Server.DbMigrator.csproj') $repo $SecurityAdminPublishDirectory 'net48' @()
    Publish-Component (Join-Path $repo 'src/MyDmsVn.Server.FluentMigrator.Cli/MyDmsVn.Server.FluentMigrator.Cli.csproj') (Join-Path $repo 'src/MyDmsVn.Server.AspNetCoreHost') $MigratorPublishDirectory 'net10.0' @('-p:Vps04Server=true', '-p:UseAppHost=false')
    $hostProperties = @('-p:Vps04Server=true', '-p:Vps06bMediator=true', '-p:UseAppHost=false')
    if ($HostPublishProfile -eq 'LaptopWinX64') {
        # Restore, clean and publish must all select the same Release/RID lock.
        $hostProperties += @('-p:PublishProfile=LaptopWinX64', '-p:Configuration=Release')
    }
    Publish-Component (Join-Path $repo 'src/MyDmsVn.Server.AspNetCoreHost/MyDmsVn.Server.AspNetCoreHost.csproj') (Join-Path $repo 'src/MyDmsVn.Server.AspNetCoreHost') $HostPublishDirectory 'net10.0' $hostProperties
    [IO.Directory]::CreateDirectory($output) | Out-Null
    Copy-PublishedComponent $DesktopPublishDirectory (Join-Path $output 'desktop')
    Copy-PublishedComponent $HostPublishDirectory (Join-Path $output 'host')
    Copy-PublishedComponent $MigratorPublishDirectory (Join-Path $output 'migrator')
    Copy-PublishedComponent $SecurityAdminPublishDirectory (Join-Path $output 'security-admin')

    $desktopFiles = @(Get-ChildItem -LiteralPath (Join-Path $output 'desktop') -Recurse -File)
    if (@($desktopFiles | Where-Object Name -match '(?i)SqlClient|MediatR|RepoDb|Dapper|linq2db|DbMigrator|MyDmsVn\.Server\.|MyDmsVn\.Desktop\.Infrastructure\.Local').Count -ne 0) { throw 'LaptopTrial.DesktopBoundaryFailed' }
    $hostDependencies = Get-Content -LiteralPath (Join-Path $output 'host/MyDmsVn.Server.AspNetCoreHost.deps.json') -Raw
    if ($hostDependencies -match '"(?:Newtonsoft\.Json|MediatR)/') { throw 'LaptopTrial.HostBoundaryFailed' }

    foreach ($name in @('Invoke-MyDmsVnLaptopTrial.ps1', 'LaptopTrial.Runtime.psm1')) { Copy-Item -LiteralPath (Join-Path $repo ('scripts/laptop-trial/' + $name)) -Destination (Join-Path $output $name) }
    foreach ($directory in @('config', 'sql', 'docs')) { [IO.Directory]::CreateDirectory((Join-Path $output $directory)) | Out-Null }
    Copy-Item -LiteralPath (Join-Path $repo 'scripts/laptop-trial/trial.example.json') -Destination (Join-Path $output 'config/trial.example.json')
    foreach ($name in @('Provision-MyDmsVnWebPrincipals.sql', 'Provision-MyDmsVnDesktopApiGrants.sql')) { Copy-Item -LiteralPath (Join-Path $repo ('deployment/sql/' + $name)) -Destination (Join-Path $output ('sql/' + $name)) }
    foreach ($name in @('laptop-product-trial.md', 'prepare-trial-database.md', 'product-handoff.md', 'vps-07b-sql-migration.md', 'master-write-recovery.md', 'permission-cache-handoff.md', 'catalog-lookup-cache-handoff.md')) { Copy-PackageGuide $name }

    $files = @(Get-ChildItem -LiteralPath $output -Recurse -File -Force | ForEach-Object {
        [ordered]@{ path = $_.FullName.Substring($output.Length + 1).Replace('\', '/'); length = $_.Length.ToString([Globalization.CultureInfo]::InvariantCulture); sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant() }
    } | Sort-Object { $_.path } -CaseSensitive)
    [ordered]@{ schemaVersion = 1; packageKind = 'MyDmsVn.LaptopTrial'; sourceSha = $SourceSha; desktopFramework = 'net48'; desktopPlatform = 'x86'; serverFramework = 'net10.0'; databaseSchema = 23; files = $files } |
        ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $output 'package-manifest.json') -Encoding UTF8
    Import-Module (Join-Path $output 'LaptopTrial.Runtime.psm1') -Force
    $verified = Test-LaptopTrialPackage -PackageRoot $output
    [ordered]@{ status = 'PACKAGED'; sourceSha = $verified.SourceSha; manifestSha256 = $verified.ManifestHash; files = $verified.FileCount; outputDirectory = $output } | ConvertTo-Json
} finally {
    if ($null -ne $temporary -and (Test-Path -LiteralPath $temporary)) { Remove-Item -LiteralPath $temporary -Recurse -Force }
}
