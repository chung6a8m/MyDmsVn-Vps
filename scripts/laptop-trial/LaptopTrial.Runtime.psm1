# Runtime-only Windows launcher. Database preparation is a separate, explicit operator action.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
# Windows PowerShell does not eagerly load the framework assembly containing DPAPI.
# Loading an installed runtime assembly does not compile a helper or require an SDK.
if ($PSVersionTable.PSEdition -eq 'Desktop') { Add-Type -AssemblyName System.Security }
$script:ManifestName = 'package-manifest.json'
$script:Entropy = [Text.Encoding]::UTF8.GetBytes('MyDmsVn.LaptopTrial.State.v1')

function Refuse-LaptopTrial([string] $Code) { throw [InvalidOperationException]::new('LaptopTrial.' + $Code) }
function Assert-LaptopTrialWindows {
    if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT -or -not [Environment]::Is64BitProcess) { Refuse-LaptopTrial 'WindowsX64Required' }
}
function Get-LaptopTrialHash([string] $Path) { return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant() }
function Get-LaptopTrialTextHash([string] $Value) {
    $hash = [Security.Cryptography.SHA256]::Create()
    try { return ([BitConverter]::ToString($hash.ComputeHash([Text.Encoding]::UTF8.GetBytes($Value)))).Replace('-', '').ToLowerInvariant() }
    finally { $hash.Dispose() }
}
function Assert-LaptopTrialNoReparse([string] $Path) {
    $current = [IO.Path]::GetFullPath($Path)
    while (-not [string]::IsNullOrEmpty($current)) {
        if (Test-Path -LiteralPath $current) {
            if (([IO.File]::GetAttributes($current) -band [IO.FileAttributes]::ReparsePoint) -ne 0) { Refuse-LaptopTrial 'ReparsePointRefused' }
        }
        $parent = [IO.Path]::GetDirectoryName($current)
        if ($parent -eq $current) { break }
        $current = $parent
    }
}
function Assert-LaptopTrialRelativePath([string] $Path) {
    if ([string]::IsNullOrWhiteSpace($Path) -or $Path.StartsWith('/') -or $Path.Contains('\') -or $Path -match '[\x00-\x1f<>:"|?*]') { Refuse-LaptopTrial 'ManifestPathInvalid' }
    foreach ($part in $Path.Split('/')) {
        if ($part -in @('', '.', '..') -or $part.EndsWith('.') -or $part.EndsWith(' ') -or
            $part -match '^(?i:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[1-9\u00b9\u00b2\u00b3]|LPT[1-9\u00b9\u00b2\u00b3])(?:\.|$)') { Refuse-LaptopTrial 'ManifestPathInvalid' }
    }
}
function Get-LaptopTrialPayload([string] $Root) {
    Assert-LaptopTrialNoReparse $Root
    $pending = [Collections.Generic.Stack[string]]::new(); $pending.Push($Root)
    $files = [Collections.Generic.List[object]]::new()
    while ($pending.Count -gt 0) {
        foreach ($item in @(Get-ChildItem -LiteralPath $pending.Pop() -Force)) {
            if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { Refuse-LaptopTrial 'ReparsePointRefused' }
            $relative = $item.FullName.Substring($Root.Length + 1).Replace('\', '/')
            Assert-LaptopTrialRelativePath $relative
            if ($item.PSIsContainer) { $pending.Push($item.FullName) } else { $files.Add([pscustomobject]@{ Path = $relative; File = $item }) }
        }
    }
    return $files.ToArray()
}
function Test-LaptopTrialPackage {
    [CmdletBinding()]
    param([Parameter(Mandatory)] [string] $PackageRoot, [string] $ExpectedManifestHash)
    try {
        $root = [IO.Path]::GetFullPath($PackageRoot).TrimEnd([IO.Path]::DirectorySeparatorChar)
        if (-not (Test-Path -LiteralPath $root -PathType Container)) { Refuse-LaptopTrial 'PackageMissing' }
        $payload = @(Get-LaptopTrialPayload $root)
        $manifestPath = Join-Path $root $script:ManifestName
        if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) { Refuse-LaptopTrial 'ManifestMissing' }
        $manifestHash = Get-LaptopTrialHash $manifestPath
        if ($ExpectedManifestHash -and $manifestHash -cne $ExpectedManifestHash) { Refuse-LaptopTrial 'PackageChanged' }
        $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
        if ($manifest.schemaVersion -ne 1 -or $manifest.packageKind -cne 'MyDmsVn.LaptopTrial' -or $manifest.sourceSha -cnotmatch '^[0-9a-f]{40}$' -or
            $manifest.desktopFramework -cne 'net48' -or $manifest.desktopPlatform -cne 'x86' -or $manifest.serverFramework -cne 'net10.0' -or $manifest.databaseSchema -ne 13) { Refuse-LaptopTrial 'ManifestInvalid' }
        $entries = @($manifest.files)
        if ($entries.Count -lt 17 -or $entries.Count -gt 2000 -or $payload.Count -ne $entries.Count + 1) { Refuse-LaptopTrial 'ManifestInventoryMismatch' }
        $listed = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($entry in $entries) {
            Assert-LaptopTrialRelativePath $entry.path
            if ($entry.path -ieq $script:ManifestName -or -not $listed.Add($entry.path) -or $entry.sha256 -cnotmatch '^[0-9a-f]{64}$' -or
                $entry.length -isnot [string] -or $entry.length -cnotmatch '^(0|[1-9][0-9]*)$') { Refuse-LaptopTrial 'ManifestInvalid' }
            $file = @($payload | Where-Object { $_.Path -ceq $entry.path })
            if ($file.Count -ne 1 -or $file[0].File.Length.ToString([Globalization.CultureInfo]::InvariantCulture) -cne $entry.length -or
                (Get-LaptopTrialHash $file[0].File.FullName) -cne $entry.sha256) { Refuse-LaptopTrial 'ManifestHashMismatch' }
        }
        foreach ($required in @(
            'Invoke-MyDmsVnLaptopTrial.ps1', 'LaptopTrial.Runtime.psm1', 'config/trial.example.json',
            'desktop/MyDmsVn.Desktop.App.exe', 'host/MyDmsVn.Server.AspNetCoreHost.dll',
            'host/MyDmsVn.Server.AspNetCoreHost.deps.json', 'host/MyDmsVn.Server.AspNetCoreHost.runtimeconfig.json',
            'migrator/MyDmsVn.Server.FluentMigrator.Cli.dll', 'migrator/MyDmsVn.Server.FluentMigrator.Cli.deps.json',
            'migrator/MyDmsVn.Server.FluentMigrator.Cli.runtimeconfig.json', 'security-admin/MyDmsVn.Server.DbMigrator.exe',
            'sql/Provision-MyDmsVnWebPrincipals.sql', 'sql/Provision-MyDmsVnDesktopApiGrants.sql',
            'docs/laptop-product-trial.md', 'docs/prepare-trial-database.md', 'docs/product-handoff.md', 'docs/vps-07b-sql-migration.md'
        )) { if (-not $listed.Contains($required)) { Refuse-LaptopTrial 'PackageComponentMissing' } }
        return [pscustomobject]@{ Root = $root; ManifestHash = $manifestHash; SourceSha = $manifest.sourceSha; FileCount = $entries.Count }
    } catch {
        if ($_.Exception.Message -match '^LaptopTrial\.[A-Za-z0-9]+$') { throw }
        Refuse-LaptopTrial 'PackageInvalid'
    }
}
function Assert-LaptopTrialConfiguration {
    param([Parameter(Mandatory)] $Configuration)
    try {
        $allowed = @('schemaVersion', 'origin', 'sqlConnectionString', 'superuserUsername', 'certificatePath', 'certificatePassword', 'dotnetPath')
        foreach ($property in $Configuration.PSObject.Properties.Name) { if ($property -cnotin $allowed) { Refuse-LaptopTrial 'ConfigurationInvalid' } }
        $uri = $null
        if ($Configuration.schemaVersion -ne 1 -or -not [Uri]::TryCreate($Configuration.origin, [UriKind]::Absolute, [ref] $uri) -or
            $uri.Scheme -cne 'https' -or $uri.Host -notin @('localhost', '127.0.0.1') -or $uri.UserInfo.Length -ne 0 -or
            $Configuration.origin -cne $uri.GetLeftPart([UriPartial]::Authority) -or ($uri.IsDefaultPort -and $Configuration.origin.EndsWith(':443'))) { Refuse-LaptopTrial 'OriginInvalid' }
        if ([string]::IsNullOrWhiteSpace($Configuration.superuserUsername) -or $Configuration.superuserUsername.Length -gt 100 -or
            [string]::IsNullOrWhiteSpace($Configuration.certificatePath) -or [string]::IsNullOrWhiteSpace($Configuration.certificatePassword)) { Refuse-LaptopTrial 'ConfigurationInvalid' }
        $sql = [Data.SqlClient.SqlConnectionStringBuilder]::new([string] $Configuration.sqlConnectionString)
        if ([string]::IsNullOrWhiteSpace($sql.DataSource) -or [string]::IsNullOrWhiteSpace($sql.InitialCatalog) -or
            $sql.InitialCatalog.Trim() -in @('master', 'model', 'msdb', 'tempdb') -or -not $sql.Encrypt -or $sql.TrustServerCertificate -or
            -not [string]::IsNullOrEmpty($sql.AttachDBFilename) -or $sql.UserInstance -or
            ($null -ne $sql.PSObject.Properties['ContextConnection'] -and $sql.ContextConnection) -or -not [string]::IsNullOrEmpty($sql.FailoverPartner)) { Refuse-LaptopTrial 'SqlConfigurationRefused' }
    } catch {
        if ($_.Exception.Message -match '^LaptopTrial\.[A-Za-z0-9]+$') { throw }
        Refuse-LaptopTrial 'ConfigurationInvalid'
    }
}
function Assert-LaptopTrialRuntimeInventory([string[]] $Lines) {
    if (@($Lines | Where-Object { $_ -cmatch '^Microsoft\.NETCore\.App 10\.0\.[0-9]+ \[' }).Count -eq 0 -or
        @($Lines | Where-Object { $_ -cmatch '^Microsoft\.AspNetCore\.App 10\.0\.[0-9]+ \[' }).Count -eq 0) { Refuse-LaptopTrial 'Net10RuntimesRequired' }
}
function Get-LaptopTrialDotNet($Configuration) {
    Assert-LaptopTrialWindows
    $release = Get-ItemPropertyValue -LiteralPath 'HKLM:\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full' -Name Release -ErrorAction SilentlyContinue
    if ($null -eq $release -or $release -lt 528040) { Refuse-LaptopTrial 'NetFramework48Required' }
    $configured = $Configuration.PSObject.Properties['dotnetPath']
    $path = if ($null -ne $configured -and -not [string]::IsNullOrWhiteSpace($configured.Value)) { [string] $configured.Value } else { (Get-Command dotnet.exe -CommandType Application -ErrorAction Stop).Source }
    if (-not [IO.Path]::IsPathRooted($path) -or -not (Test-Path -LiteralPath $path -PathType Leaf)) { Refuse-LaptopTrial 'DotNetExecutableRequired' }
    Assert-LaptopTrialNoReparse $path
    $lines = @(& $path --list-runtimes 2>&1)
    if ($LASTEXITCODE -ne 0) { Refuse-LaptopTrial 'Net10RuntimesRequired' }
    Assert-LaptopTrialRuntimeInventory $lines
    return [IO.Path]::GetFullPath($path)
}
function New-LaptopTrialProcessStartInfo {
    param([string] $Executable, [string[]] $Arguments, [string] $WorkingDirectory, [hashtable] $Settings)
    $info = [Diagnostics.ProcessStartInfo]::new()
    $info.FileName = $Executable; $info.WorkingDirectory = $WorkingDirectory; $info.UseShellExecute = $false
    # CommandLineToArgvW quoting, including trailing backslashes. No shell executes these arguments.
    $quoted = @($Arguments | ForEach-Object { '"' + ([regex]::Replace([regex]::Replace($_, '(\\*)"', '${1}${1}\"'), '(\\+)$', '$1$1')) + '"' })
    $info.Arguments = $quoted -join ' '
    foreach ($key in @($info.EnvironmentVariables.Keys)) {
        if ($key -imatch '^(MYDMSVN_|ASPNETCORE_|DOTNET_|VPS07B_|VPS04A_|Security__|CORECLR_|COR_|COMPLUS_|Kestrel(?::|__))' -or
            $key -iin @('URLS', 'HTTP_PORTS', 'HTTPS_PORTS')) { $info.EnvironmentVariables.Remove($key) }
    }
    foreach ($key in $Settings.Keys) { $info.EnvironmentVariables[$key] = [string] $Settings[$key] }
    return $info
}
function Test-LaptopTrialProcessIdentity($Recorded, $Observed) {
    if ($null -eq $Recorded -or $null -eq $Observed) { return $false }
    foreach ($field in @('pid', 'startTimeUtcTicks', 'ownerSid', 'executablePath', 'commandLine', 'packageHash')) {
        if ([string] $Recorded.$field -cne [string] $Observed.$field) { return $false }
    }
    return $true
}
function Assert-LaptopTrialBindingMatch($Expected, $Actual) {
    foreach ($field in @('stateRoot', 'ownerSid', 'origin', 'packageHash', 'server', 'database', 'databaseId', 'created', 'deploymentEpoch')) {
        if ([string] $Expected.$field -cne [string] $Actual.$field) { Refuse-LaptopTrial 'OriginDatabaseBindingMismatch' }
    }
}
function Assert-LaptopTrialListenerOwner([object[]] $Connections, [string] $Origin, [int] $HostProcessId) {
    $port = ([Uri] $Origin).Port
    $listeners = @($Connections | Where-Object { [string] $_.State -eq 'Listen' -and ($_.LocalPort -eq $port -or [int] $_.OwningProcess -eq $HostProcessId) })
    if (@($listeners | Where-Object LocalPort -eq $port).Count -eq 0) { Refuse-LaptopTrial 'HostListenerNotOwned' }
    foreach ($listener in $listeners) {
        if ([int] $listener.OwningProcess -ne $HostProcessId -or $listener.LocalPort -ne $port -or $listener.LocalAddress -notin @('127.0.0.1', '::1')) { Refuse-LaptopTrial 'HostListenerNotOwned' }
    }
}

function Set-LaptopTrialPrivateAcl([string] $Path, [bool] $Directory) {
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User
    $acl = if ($Directory) { [Security.AccessControl.DirectorySecurity]::new() } else { [Security.AccessControl.FileSecurity]::new() }
    $acl.SetOwner($sid); $acl.SetAccessRuleProtection($true, $false)
    $inherit = if ($Directory) { [Security.AccessControl.InheritanceFlags]'ContainerInherit, ObjectInherit' } else { [Security.AccessControl.InheritanceFlags]::None }
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid, [Security.AccessControl.FileSystemRights]::FullControl, $inherit, [Security.AccessControl.PropagationFlags]::None, [Security.AccessControl.AccessControlType]::Allow))
    Set-Acl -LiteralPath $Path -AclObject $acl
}
function Assert-LaptopTrialPrivatePath([string] $Path) {
    Assert-LaptopTrialWindows
    Assert-LaptopTrialNoReparse $Path
    try {
        $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User
        $acl = Get-Acl -LiteralPath $Path
        $rules = @($acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]))
        if ($acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -cne $sid.Value -or -not $acl.AreAccessRulesProtected -or $rules.Count -ne 1 -or
            $rules[0].IdentityReference.Value -cne $sid.Value -or $rules[0].AccessControlType -ne 'Allow' -or $rules[0].IsInherited -or
            $rules[0].FileSystemRights -ne [Security.AccessControl.FileSystemRights]::FullControl) { Refuse-LaptopTrial 'PrivateAclRequired' }
    } catch { Refuse-LaptopTrial 'PrivateAclRequired' }
}
function New-LaptopTrialPrivateDirectory([string] $Path) {
    Assert-LaptopTrialWindows
    Assert-LaptopTrialNoReparse $Path
    if (Test-Path -LiteralPath $Path) { Refuse-LaptopTrial 'StateAlreadyExists' }
    [IO.Directory]::CreateDirectory($Path) | Out-Null
    Set-LaptopTrialPrivateAcl $Path $true
    Assert-LaptopTrialPrivatePath $Path
}
function Write-LaptopTrialProtectedJson([string] $Path, $Value, [switch] $CreateOnly) {
    Assert-LaptopTrialPrivatePath (Split-Path -Parent $Path)
    if (Test-Path -LiteralPath $Path) {
        if ($CreateOnly) { Refuse-LaptopTrial 'OriginAlreadyReserved' }
        Assert-LaptopTrialPrivatePath $Path
    }
    $plain = [Text.Encoding]::UTF8.GetBytes(($Value | ConvertTo-Json -Depth 12 -Compress))
    try { $bytes = [Security.Cryptography.ProtectedData]::Protect($plain, $script:Entropy, [Security.Cryptography.DataProtectionScope]::CurrentUser) }
    finally { [Array]::Clear($plain, 0, $plain.Length) }
    $temporary = Join-Path (Split-Path -Parent $Path) ([Guid]::NewGuid().ToString('N') + '.tmp')
    try {
        $stream = [IO.FileStream]::new($temporary, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None, 4096, [IO.FileOptions]::WriteThrough)
        try { $stream.Write($bytes, 0, $bytes.Length); $stream.Flush($true) } finally { $stream.Dispose() }
        Set-LaptopTrialPrivateAcl $temporary $false
        # PowerShell converts $null to an empty string for this .NET string
        # parameter; .NET Framework requires a true null to omit the backup.
        if (Test-Path -LiteralPath $Path) { [IO.File]::Replace($temporary, $Path, [NullString]::Value) } else { [IO.File]::Move($temporary, $Path) }
        Assert-LaptopTrialPrivatePath $Path
    } finally { if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary -Force } }
}
function Read-LaptopTrialProtectedJson([string] $Path) {
    Assert-LaptopTrialPrivatePath (Split-Path -Parent $Path)
    Assert-LaptopTrialPrivatePath $Path
    try {
        $plain = [Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($Path), $script:Entropy, [Security.Cryptography.DataProtectionScope]::CurrentUser)
        try { return ([Text.Encoding]::UTF8.GetString($plain) | ConvertFrom-Json) } finally { [Array]::Clear($plain, 0, $plain.Length) }
    } catch { Refuse-LaptopTrial 'PrivateStateInvalid' }
}
function Get-LaptopTrialDatabaseIdentity($Configuration) {
    $builder = [Data.SqlClient.SqlConnectionStringBuilder]::new([string] $Configuration.sqlConnectionString)
    $builder.Pooling = $false; $builder.ConnectTimeout = 8
    $connection = [Data.SqlClient.SqlConnection]::new($builder.ConnectionString)
    try {
        $connection.Open()
        $command = $connection.CreateCommand(); $command.CommandTimeout = 15
        $command.CommandText = @'
SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ServerName')),CONVERT(nvarchar(128),SERVERPROPERTY('ProductVersion')),
CONVERT(nvarchar(128),SERVERPROPERTY('Edition')),CONVERT(int,SERVERPROPERTY('ProductMajorVersion')),
d.name,d.database_id,CONVERT(nvarchar(33),d.create_date,126),d.compatibility_level,
(SELECT CONVERT(nvarchar(36),DeploymentEpoch) FROM dbo.WebDeploymentState WHERE Id=1)
FROM sys.databases AS d WHERE d.database_id=DB_ID();
'@
        $reader = $command.ExecuteReader()
        try {
            if (-not $reader.Read() -or $reader.GetInt32(3) -lt 14 -or [int] $reader.GetByte(7) -lt 130 -or $reader.IsDBNull(8)) { Refuse-LaptopTrial 'DatabaseNotPrepared' }
            return [pscustomobject]@{ server = $reader.GetString(0); version = $reader.GetString(1); edition = $reader.GetString(2); database = $reader.GetString(4); databaseId = $reader.GetInt32(5).ToString(); created = $reader.GetString(6); deploymentEpoch = $reader.GetString(8) }
        } finally { $reader.Dispose(); $command.Dispose() }
    } catch { Refuse-LaptopTrial 'DatabaseNotPrepared' } finally { $connection.Dispose() }
}
function Get-LaptopTrialBinding($State, $Database) {
    return [pscustomobject]@{ stateRoot = $State.stateRoot; ownerSid = $State.ownerSid; origin = $State.configuration.origin; packageHash = $State.packageHash; server = $Database.server; database = $Database.database; databaseId = $Database.databaseId; created = $Database.created; deploymentEpoch = $Database.deploymentEpoch }
}
function Get-LaptopTrialOriginPath([string] $Origin) {
    $root = Join-Path $env:LOCALAPPDATA 'MyDmsVn-Vps\LaptopTrialOrigins'
    if (-not (Test-Path -LiteralPath $root)) { New-LaptopTrialPrivateDirectory $root }
    Assert-LaptopTrialPrivatePath $root
    return (Join-Path $root ((Get-LaptopTrialTextHash $Origin) + '.bin'))
}
function Read-LaptopTrialState([string] $PackageRoot, [string] $StateRoot, [switch] $CheckDatabase) {
    Assert-LaptopTrialWindows
    $state = Read-LaptopTrialProtectedJson (Join-Path $StateRoot 'state.bin')
    $package = Test-LaptopTrialPackage -PackageRoot $PackageRoot -ExpectedManifestHash $state.packageHash
    if ($state.schemaVersion -ne 1 -or $state.stateRoot -cne [IO.Path]::GetFullPath($StateRoot) -or
        $state.ownerSid -cne [Security.Principal.WindowsIdentity]::GetCurrent().User.Value -or $state.packageRoot -cne $package.Root) { Refuse-LaptopTrial 'StateBindingMismatch' }
    Assert-LaptopTrialConfiguration $state.configuration
    $binding = Get-LaptopTrialBinding $state $state.database
    Assert-LaptopTrialBindingMatch $binding (Read-LaptopTrialProtectedJson (Get-LaptopTrialOriginPath $state.configuration.origin))
    if ($CheckDatabase) { Assert-LaptopTrialBindingMatch $binding (Get-LaptopTrialBinding $state (Get-LaptopTrialDatabaseIdentity $state.configuration)) }
    return $state
}

function Get-LaptopTrialObservedProcess([int] $ProcessId, [string] $PackageHash) {
    try { $process = [Diagnostics.Process]::GetProcessById($ProcessId) } catch [ArgumentException] { return $null }
    try {
        [void] $process.Handle # Pin the kernel process before comparing identity and later terminating it.
        $cim = Get-CimInstance -ClassName Win32_Process -Filter ('ProcessId = ' + $ProcessId)
        if ($null -eq $cim) { $process.Dispose(); return $null }
        $owner = Invoke-CimMethod -InputObject $cim -MethodName GetOwnerSid
        if ($owner.ReturnValue -ne 0 -or [string]::IsNullOrWhiteSpace($cim.CommandLine)) { Refuse-LaptopTrial 'ProcessIdentityUnavailable' }
        return [pscustomobject]@{ pid = $ProcessId; startTimeUtcTicks = $process.StartTime.ToUniversalTime().Ticks.ToString(); ownerSid = $owner.Sid; executablePath = $process.MainModule.FileName; commandLine = $cim.CommandLine; packageHash = $PackageHash; process = $process }
    } catch { $process.Dispose(); Refuse-LaptopTrial 'ProcessIdentityUnavailable' }
}
function Get-LaptopTrialOwnedProcess($Recorded, [string] $PackageHash) {
    if ($null -eq $Recorded) { return $null }
    $observed = Get-LaptopTrialObservedProcess ([int] $Recorded.pid) $PackageHash
    if ($null -eq $observed) { return $null }
    if (-not (Test-LaptopTrialProcessIdentity $Recorded $observed)) { $observed.process.Dispose(); Refuse-LaptopTrial 'ProcessOwnershipMismatch' }
    return $observed
}
function Start-LaptopTrialProcess($Info, [string] $PackageHash, [string] $LogPrefix) {
    # Windows PowerShell 5.1 Start-Process supports durable file redirection but not
    # per-child -Environment. Scope the already-sanitized environment and restore it.
    $old = [Environment]::GetEnvironmentVariables('Process')
    try {
        foreach ($key in @($old.Keys)) { if (-not $Info.EnvironmentVariables.ContainsKey($key)) { [Environment]::SetEnvironmentVariable($key, $null, 'Process') } }
        foreach ($key in $Info.EnvironmentVariables.Keys) { [Environment]::SetEnvironmentVariable($key, $Info.EnvironmentVariables[$key], 'Process') }
        $arguments = @{ FilePath = $Info.FileName; WorkingDirectory = $Info.WorkingDirectory; PassThru = $true }
        if ($Info.Arguments) { $arguments.ArgumentList = $Info.Arguments }
        if ($LogPrefix) { $arguments.RedirectStandardOutput = $LogPrefix + '.stdout.log'; $arguments.RedirectStandardError = $LogPrefix + '.stderr.log' }
        $started = Start-Process @arguments
        try {
            [void] $started.Handle
            try { $observed = Get-LaptopTrialObservedProcess $started.Id $PackageHash }
            catch {
                # This is the original handle returned by our own CreateProcess,
                # not a later lookup of an unverified PID. Preserve the log files.
                if ($LogPrefix -and -not $started.HasExited) { $started.Kill(); [void] $started.WaitForExit(5000) }
                throw
            }
        } finally { $started.Dispose() }
        if ($null -eq $observed) { Refuse-LaptopTrial 'ProcessExitedBeforeAdmission' }
        try { return ($observed | Select-Object pid, startTimeUtcTicks, ownerSid, executablePath, commandLine, packageHash) }
        finally { $observed.process.Dispose() }
    } finally {
        foreach ($key in @([Environment]::GetEnvironmentVariables('Process').Keys)) { if (-not $old.Contains($key)) { [Environment]::SetEnvironmentVariable($key, $null, 'Process') } }
        foreach ($key in $old.Keys) { [Environment]::SetEnvironmentVariable($key, [string] $old[$key], 'Process') }
    }
}
function Stop-LaptopTrialOwnedProcesses([object[]] $Processes, [string] $PackageHash) {
    foreach ($entry in $Processes) {
        if ($null -eq $entry) { continue }
        $observed = Get-LaptopTrialOwnedProcess $entry.identity $PackageHash
        if ($null -eq $observed) { continue }
        try {
            if ($entry.kind -eq 'desktop') {
                if (-not $observed.process.CloseMainWindow() -or -not $observed.process.WaitForExit(15000)) { Refuse-LaptopTrial 'CloseDesktopBeforeStopping' }
            } else {
                $observed.process.Kill()
                if (-not $observed.process.WaitForExit(15000)) { Refuse-LaptopTrial 'HostDidNotStop' }
            }
        } finally { $observed.process.Dispose() }
    }
}
function Stop-LaptopTrialFailedStart([bool] $CreatedHere, $Identity, [string] $PackageHash) {
    if ($CreatedHere) {
        Stop-LaptopTrialOwnedProcesses -Processes @([pscustomobject]@{ kind = 'host'; identity = $Identity }) -PackageHash $PackageHash
    }
}
function Assert-LaptopTrialHealth($State) {
    $hostProcess = Get-LaptopTrialOwnedProcess $State.hostProcess $State.packageHash
    if ($null -eq $hostProcess) { Refuse-LaptopTrial 'HostNotRunning' }
    try {
        $connections = @(Get-NetTCPConnection -State Listen -ErrorAction SilentlyContinue)
        Assert-LaptopTrialListenerOwner $connections $State.configuration.origin ([int] $hostProcess.pid)
        # Normal Windows TLS chain/name validation remains enabled. No custom callback.
        $response = Invoke-WebRequest -UseBasicParsing -Uri ($State.configuration.origin + '/api/v1/health') -TimeoutSec 5
        $body = $response.Content | ConvertFrom-Json
        if ([int] $response.StatusCode -ne 200 -or $body.data.status -cne 'ok' -or $hostProcess.process.HasExited) { Refuse-LaptopTrial 'HealthNotReady' }
        $connections = @(Get-NetTCPConnection -State Listen -ErrorAction SilentlyContinue)
        Assert-LaptopTrialListenerOwner $connections $State.configuration.origin ([int] $hostProcess.pid)
    } catch {
        if ($_.Exception.Message -match '^LaptopTrial\.[A-Za-z0-9]+$') { throw }
        Refuse-LaptopTrial 'HttpsHealthRefused'
    } finally { $hostProcess.process.Dispose() }
}
function Read-LaptopTrialDerLength([byte[]] $Bytes, [ref] $Offset) {
    if ($Offset.Value -ge $Bytes.Length) { Refuse-LaptopTrial 'CertificateInvalid' }
    $length = [long] $Bytes[$Offset.Value]
    $Offset.Value++
    if ($length -lt 128) { return $length }

    $octets = $length -band 0x7f
    if ($octets -eq 0 -or $octets -gt 4 -or $Offset.Value + $octets -gt $Bytes.Length -or
        $Bytes[$Offset.Value] -eq 0) { Refuse-LaptopTrial 'CertificateInvalid' }
    $length = 0L
    for ($i = 0; $i -lt $octets; $i++) {
        $length = ($length -shl 8) -bor $Bytes[$Offset.Value]
        $Offset.Value++
    }
    if ($length -lt 128) { Refuse-LaptopTrial 'CertificateInvalid' }
    return $length
}
function Test-LaptopTrialCertificateName($Certificate, [Uri] $Origin) {
    # The SAN is a DER SEQUENCE of GeneralName values. Compare dNSName [2]
    # and iPAddress [7] separately, without subject/CN or text formatting.
    $extension = @($Certificate.Extensions | Where-Object { $_.Oid.Value -eq '2.5.29.17' })
    if ($extension.Count -ne 1) { return $false }
    $bytes = $extension[0].RawData
    if ($bytes.Length -lt 2 -or $bytes[0] -ne 0x30) { Refuse-LaptopTrial 'CertificateInvalid' }
    $offset = 1
    $length = Read-LaptopTrialDerLength $bytes ([ref] $offset)
    if ($length -ne $bytes.Length - $offset) { Refuse-LaptopTrial 'CertificateInvalid' }

    $dns = $Origin.HostNameType -eq [UriHostNameType]::Dns
    $expectedIp = if (-not $dns) { [BitConverter]::ToString([Net.IPAddress]::Parse($Origin.DnsSafeHost).GetAddressBytes()) }
    $matched = $false
    while ($offset -lt $bytes.Length) {
        $tag = $bytes[$offset]; $offset++
        $length = Read-LaptopTrialDerLength $bytes ([ref] $offset)
        if ($length -gt $bytes.Length - $offset) { Refuse-LaptopTrial 'CertificateInvalid' }
        if ($dns -and $tag -eq 0x82) {
            $name = [Text.Encoding]::ASCII.GetString($bytes, $offset, $length)
            if ([string]::Equals($name, $Origin.DnsSafeHost, [StringComparison]::OrdinalIgnoreCase)) { $matched = $true }
        } elseif (-not $dns -and $tag -eq 0x87 -and $length -in @(4, 16)) {
            if ([BitConverter]::ToString($bytes, $offset, $length) -ceq $expectedIp) { $matched = $true }
        }
        $offset += $length
    }
    return $matched
}
function Read-LaptopTrialServerCertificate($Configuration) {
    Assert-LaptopTrialPrivatePath $Configuration.certificatePath
    $certificate = $null
    try {
        $bytes = [IO.File]::ReadAllBytes($Configuration.certificatePath)
        if ([Security.Cryptography.X509Certificates.X509Certificate2]::GetCertContentType($bytes) -ne 'Pfx') { Refuse-LaptopTrial 'CertificateInvalid' }
        $certificate = [Security.Cryptography.X509Certificates.X509Certificate2]::new(
            $bytes, $Configuration.certificatePassword, [Security.Cryptography.X509Certificates.X509KeyStorageFlags]::EphemeralKeySet)
        $now = [DateTime]::UtcNow
        if (-not $certificate.HasPrivateKey -or $certificate.NotAfter.ToUniversalTime() -le $now -or
            $certificate.NotBefore.ToUniversalTime() -gt $now) { Refuse-LaptopTrial 'CertificateInvalid' }

        $serverAuth = '1.3.6.1.5.5.7.3.1'
        foreach ($extension in $certificate.Extensions) {
            if ($extension -is [Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension] -and
                @($extension.EnhancedKeyUsages | Where-Object Value -eq $serverAuth).Count -eq 0) {
                Refuse-LaptopTrial 'CertificateServerAuthenticationRequired'
            }
            if ($extension -is [Security.Cryptography.X509Certificates.X509KeyUsageExtension] -and
                ($extension.KeyUsages -band [Security.Cryptography.X509Certificates.X509KeyUsageFlags]'DigitalSignature, KeyEncipherment, KeyAgreement') -eq 0) {
                Refuse-LaptopTrial 'CertificateServerAuthenticationRequired'
            }
        }
        if (-not (Test-LaptopTrialCertificateName $certificate ([Uri] $Configuration.origin))) {
            Refuse-LaptopTrial 'CertificateOriginMismatch'
        }

        $chain = [Security.Cryptography.X509Certificates.X509Chain]::new()
        try {
            [void] $chain.ChainPolicy.ApplicationPolicy.Add([Security.Cryptography.Oid]::new($serverAuth))
            if (-not $chain.Build($certificate)) {
                foreach ($status in $chain.ChainStatus) {
                    if (($status.Status -band [Security.Cryptography.X509Certificates.X509ChainStatusFlags]::NotValidForUsage) -ne 0) {
                        Refuse-LaptopTrial 'CertificateServerAuthenticationRequired'
                    }
                }
                Refuse-LaptopTrial 'CertificateNotTrusted'
            }
        } finally { $chain.Dispose() }
        # Persist the same bytes that were checked, even if the input changes.
        return ,$bytes
    } catch {
        if ($_.Exception.Message -match '^LaptopTrial\.[A-Za-z0-9]+$') { throw }
        Refuse-LaptopTrial 'CertificateInvalid'
    } finally { if ($null -ne $certificate) { $certificate.Dispose() } }
}

function Initialize-LaptopTrialCore([string] $PackageRoot, [string] $StateRoot, [string] $ConfigurationPath) {
    Assert-LaptopTrialWindows
    $package = Test-LaptopTrialPackage $PackageRoot
    $root = [IO.Path]::GetFullPath($StateRoot)
    if ($root -cnotmatch '^[A-Za-z]:\\' -or $root.Length -lt 4 -or $root.StartsWith($package.Root + '\', [StringComparison]::OrdinalIgnoreCase) -or $package.Root.StartsWith($root.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase) -or $root -ieq $package.Root) { Refuse-LaptopTrial 'StatePathInvalid' }
    Assert-LaptopTrialPrivatePath $ConfigurationPath
    try { $config = Get-Content -LiteralPath $ConfigurationPath -Raw | ConvertFrom-Json } catch { Refuse-LaptopTrial 'ConfigurationInvalid' }
    Assert-LaptopTrialConfiguration $config
    $dotnet = Get-LaptopTrialDotNet $config
    $certificateBytes = Read-LaptopTrialServerCertificate $config
    $database = Get-LaptopTrialDatabaseIdentity $config
    $state = [pscustomobject]@{ schemaVersion = 1; instanceId = [Guid]::NewGuid().ToString('N'); ownerSid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value; stateRoot = $root; packageRoot = $package.Root; packageHash = $package.ManifestHash; sourceSha = $package.SourceSha; configuration = $config; database = $database; jwtKey = ''; dotnetPath = $dotnet; certificateHash = ''; hostProcess = $null; desktopProcess = $null }
    $binding = Get-LaptopTrialBinding $state $database
    $originPath = Get-LaptopTrialOriginPath $config.origin
    $originMutex = [Threading.Mutex]::new($false, ('Local\MyDmsVn.LaptopTrial.Origin.' + (Get-LaptopTrialTextHash $config.origin)))
    $locked = $false
    try {
        try { $locked = $originMutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $locked = $true }
        if (-not $locked) { Refuse-LaptopTrial 'OriginBusy' }
        if (Test-Path -LiteralPath $originPath) { Assert-LaptopTrialBindingMatch $binding (Read-LaptopTrialProtectedJson $originPath) }
        if (Test-Path -LiteralPath $root) { Refuse-LaptopTrial 'StateAlreadyExists' }
        New-LaptopTrialPrivateDirectory $root
        foreach ($name in @('audit', 'logs')) { New-LaptopTrialPrivateDirectory (Join-Path $root $name) }
        $audit = Join-Path $root 'audit\security.jsonl'; [IO.File]::WriteAllBytes($audit, [byte[]] @()); Set-LaptopTrialPrivateAcl $audit $false
        $pfx = Join-Path $root 'host.pfx'
        $pfxStream = [IO.File]::Open($pfx, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        try { $pfxStream.Write($certificateBytes, 0, $certificateBytes.Length) } finally { $pfxStream.Dispose() }
        Set-LaptopTrialPrivateAcl $pfx $false
        $state.configuration.certificatePath = $pfx; $state.certificateHash = Get-LaptopTrialHash $pfx
        $random = [Security.Cryptography.RandomNumberGenerator]::Create(); $bytes = New-Object byte[] 32
        try { $random.GetBytes($bytes); $state.jwtKey = [Convert]::ToBase64String($bytes) } finally { $random.Dispose(); [Array]::Clear($bytes, 0, $bytes.Length) }
        if (-not (Test-Path -LiteralPath $originPath)) { Write-LaptopTrialProtectedJson -Path $originPath -Value $binding -CreateOnly }
        Write-LaptopTrialProtectedJson -Path (Join-Path $root 'state.bin') -Value $state -CreateOnly
        return [ordered]@{ action = 'Initialize'; status = 'PREPARED'; sourceSha = $state.sourceSha; origin = $config.origin; sqlVersion = $database.version; sqlEdition = $database.edition; notice = 'Host schema, principal and audit admission occurs on Start. Database and recovery data are retained.' }
    } finally { if ($locked) { $originMutex.ReleaseMutex() }; $originMutex.Dispose() }
}
function Start-LaptopTrialCore([string] $PackageRoot, [string] $StateRoot, [switch] $NoDesktop) {
    $state = Read-LaptopTrialState $PackageRoot $StateRoot -CheckDatabase
    $dotnet = Get-LaptopTrialDotNet $state.configuration
    Assert-LaptopTrialPrivatePath $state.configuration.certificatePath
    if ((Get-LaptopTrialHash $state.configuration.certificatePath) -cne $state.certificateHash) { Refuse-LaptopTrial 'CertificateChanged' }
    foreach ($path in @((Join-Path $StateRoot 'audit'), (Join-Path $StateRoot 'audit\security.jsonl'), (Join-Path $StateRoot 'logs'))) { Assert-LaptopTrialPrivatePath $path }
    $createdHere = $false
    try {
    $existing = Get-LaptopTrialOwnedProcess $state.hostProcess $state.packageHash
    if ($null -ne $existing) { $existing.process.Dispose() } else {
        $settings = @{
            DOTNET_ROOT = (Split-Path -Parent $dotnet); DOTNET_MULTILEVEL_LOOKUP = '0'; ASPNETCORE_ENVIRONMENT = 'Production'
            ASPNETCORE_URLS = $state.configuration.origin
            ASPNETCORE_Kestrel__Certificates__Default__Path = $state.configuration.certificatePath
            ASPNETCORE_Kestrel__Certificates__Default__Password = $state.configuration.certificatePassword
            MYDMSVN_WEB_ORIGIN = $state.configuration.origin; MYDMSVN_WEB_JWT_ISSUER = $state.configuration.origin
            MYDMSVN_WEB_JWT_AUDIENCE = ('mydmsvn-trial-' + $state.instanceId); MYDMSVN_WEB_JWT_ACTIVE_KID = 'trial-v1'; MYDMSVN_WEB_JWT_KEYS = ('trial-v1:' + $state.jwtKey)
            MYDMSVN_WEB_OPERATION_MODE = 'web5'; MYDMSVN_WEB_DESKTOP_API = 'enabled'; MYDMSVN_WEB_SUPERUSER_USERNAME = $state.configuration.superuserUsername
            MYDMSVN_WEB_SQL_CONNECTION_STRING = $state.configuration.sqlConnectionString; MYDMSVN_WEB6_RESEND_ELIGIBILITY = 'receipt-v1'
            MYDMSVN_WEB6_CANDIDATE_ID = ('trial-' + $state.instanceId); MYDMSVN_WEB6_CANDIDATE_ROOT = (Join-Path $StateRoot 'audit')
            MYDMSVN_WEB_SECURITY_AUDIT_PATH = (Join-Path $StateRoot 'audit\security.jsonl')
        }
        $info = New-LaptopTrialProcessStartInfo $dotnet @((Join-Path $state.packageRoot 'host\MyDmsVn.Server.AspNetCoreHost.dll')) (Join-Path $state.packageRoot 'host') $settings
        $log = Join-Path $StateRoot ('logs\host-' + [DateTime]::UtcNow.ToString('yyyyMMddTHHmmssfff') + '-' + [Guid]::NewGuid().ToString('N'))
        $state.hostProcess = Start-LaptopTrialProcess $info $state.packageHash $log
        $createdHere = $true
        Write-LaptopTrialProtectedJson (Join-Path $StateRoot 'state.bin') $state
    }
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    while ($true) {
        try { Assert-LaptopTrialHealth $state; break } catch { if ([DateTime]::UtcNow -ge $deadline) { throw }; Start-Sleep -Milliseconds 500 }
    }
    if (-not $NoDesktop) {
        $desktop = Get-LaptopTrialOwnedProcess $state.desktopProcess $state.packageHash
        if ($null -ne $desktop) { $desktop.process.Dispose() } else {
            $info = New-LaptopTrialProcessStartInfo (Join-Path $state.packageRoot 'desktop\MyDmsVn.Desktop.App.exe') @() (Join-Path $state.packageRoot 'desktop') @{ MYDMSVN_DESKTOP_API_ORIGIN = $state.configuration.origin; MYDMSVN_DESKTOP_OPERATION_MODE = 'web5' }
            $state.desktopProcess = Start-LaptopTrialProcess $info $state.packageHash $null
            Write-LaptopTrialProtectedJson (Join-Path $StateRoot 'state.bin') $state
        }
    }
    return [ordered]@{ action = 'Start'; status = 'READY'; sourceSha = $state.sourceSha; origin = $state.configuration.origin; desktopStarted = -not $NoDesktop; sqlVersion = $state.database.version }
    } catch {
        $failure = $_
        try { Stop-LaptopTrialFailedStart $createdHere $state.hostProcess $state.packageHash }
        catch { Refuse-LaptopTrial 'FailedStartCleanupRefused' }
        if ($createdHere) {
            $state.hostProcess = $null
            # A disk/ACL failure can also prevent this receipt update. The
            # previous receipt/logs remain, and the stopped PID is never trusted.
            try { Write-LaptopTrialProtectedJson (Join-Path $StateRoot 'state.bin') $state } catch { }
        }
        throw $failure
    }
}
function Stop-LaptopTrialCore([string] $PackageRoot, [string] $StateRoot) {
    $state = Read-LaptopTrialState $PackageRoot $StateRoot
    Stop-LaptopTrialOwnedProcesses -Processes @([pscustomobject]@{ kind = 'desktop'; identity = $state.desktopProcess }, [pscustomobject]@{ kind = 'host'; identity = $state.hostProcess }) -PackageHash $state.packageHash
    $state.desktopProcess = $null; $state.hostProcess = $null
    Write-LaptopTrialProtectedJson (Join-Path $StateRoot 'state.bin') $state
    return [ordered]@{ action = 'Stop'; status = 'STOPPED'; dataRetained = $true; sourceSha = $state.sourceSha }
}
function Test-LaptopTrialCore([string] $PackageRoot, [string] $StateRoot, [switch] $DesktopSmoke) {
    $state = Read-LaptopTrialState $PackageRoot $StateRoot -CheckDatabase
    Assert-LaptopTrialHealth $state
    if ($DesktopSmoke) {
        $info = New-LaptopTrialProcessStartInfo (Join-Path $state.packageRoot 'desktop\MyDmsVn.Desktop.App.exe') @('--smoke-test') (Join-Path $state.packageRoot 'desktop') @{ MYDMSVN_DESKTOP_API_ORIGIN = $state.configuration.origin; MYDMSVN_DESKTOP_OPERATION_MODE = 'web5' }
        $process = [Diagnostics.Process]::Start($info)
        try {
            [void] $process.Handle
            if (-not $process.WaitForExit(30000)) { $process.Kill(); $process.WaitForExit(); Refuse-LaptopTrial 'DesktopSmokeFailed' }
            if ($process.ExitCode -ne 0) { Refuse-LaptopTrial 'DesktopSmokeFailed' }
        } finally { $process.Dispose() }
    }
    return [ordered]@{ action = 'Verify'; status = 'PASS'; sourceSha = $state.sourceSha; origin = $state.configuration.origin; sqlVersion = $state.database.version; sqlEdition = $state.database.edition; desktopSmoke = $DesktopSmoke.IsPresent; scope = 'Package, process, SQL identity, verified HTTPS and audit readiness; selected business/attended scenarios are separate.' }
}

function Invoke-LaptopTrialStateAction([string] $StateRoot, [scriptblock] $Action) {
    Assert-LaptopTrialWindows
    $root = [IO.Path]::GetFullPath($StateRoot).TrimEnd('\')
    $mutex = [Threading.Mutex]::new($false, ('Local\MyDmsVn.LaptopTrial.State.' + (Get-LaptopTrialTextHash $root.ToUpperInvariant())))
    $locked = $false
    try {
        try { $locked = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $locked = $true }
        if (-not $locked) { Refuse-LaptopTrial 'StateBusy' }
        & $Action $root
    } finally { if ($locked) { $mutex.ReleaseMutex() }; $mutex.Dispose() }
}
function Initialize-LaptopTrial([string] $PackageRoot, [string] $StateRoot, [string] $ConfigurationPath) {
    Invoke-LaptopTrialStateAction $StateRoot { param($canonicalRoot) Initialize-LaptopTrialCore $PackageRoot $canonicalRoot $ConfigurationPath }
}
function Start-LaptopTrial([string] $PackageRoot, [string] $StateRoot, [switch] $NoDesktop) {
    Invoke-LaptopTrialStateAction $StateRoot { param($canonicalRoot) Start-LaptopTrialCore $PackageRoot $canonicalRoot -NoDesktop:$NoDesktop }
}
function Stop-LaptopTrial([string] $PackageRoot, [string] $StateRoot) {
    Invoke-LaptopTrialStateAction $StateRoot { param($canonicalRoot) Stop-LaptopTrialCore $PackageRoot $canonicalRoot }
}
function Test-LaptopTrial([string] $PackageRoot, [string] $StateRoot, [switch] $DesktopSmoke) {
    Invoke-LaptopTrialStateAction $StateRoot { param($canonicalRoot) Test-LaptopTrialCore $PackageRoot $canonicalRoot -DesktopSmoke:$DesktopSmoke }
}

Export-ModuleMember -Function Test-LaptopTrialPackage,Assert-LaptopTrialConfiguration,Assert-LaptopTrialRuntimeInventory,New-LaptopTrialProcessStartInfo,Test-LaptopTrialProcessIdentity,Assert-LaptopTrialBindingMatch,Assert-LaptopTrialListenerOwner,New-LaptopTrialPrivateDirectory,Assert-LaptopTrialPrivatePath,Write-LaptopTrialProtectedJson,Read-LaptopTrialProtectedJson,Stop-LaptopTrialOwnedProcesses,Initialize-LaptopTrial,Start-LaptopTrial,Stop-LaptopTrial,Test-LaptopTrial
