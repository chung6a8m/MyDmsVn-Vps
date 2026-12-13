# Prepare a database and private configuration for the Windows package

This is an explicit operator procedure for a designated non-production trial database. The published launcher consumes a **prepared schema23 database**. It does not create a database, migrate on startup, seed sample business records, reset credentials, or drop data. Use the same selected package throughout a requested trial. Publishing a package does not request a B session.

The examples below use `MyDmsVn_LaptopTrial`, `mydmsvn_trial_migration`, `mydmsvn_trial_runtime` and `trial_owner`. Choose the actual instance, unique trial database, identities and private paths deliberately. Existing customer databases are outside this procedure. Do not substitute `master`, `model`, `msdb` or `tempdb` for the application database.

## Prerequisites

- 64-bit Windows with Windows PowerShell 5.1 or later, .NET Framework 4.8, and both the x64 **.NET Runtime 10** (`Microsoft.NETCore.App`) and **ASP.NET Core Runtime 10** (`Microsoft.AspNetCore.App`) at **10.0.16 or a newer 10.0 servicing release**. Check `dotnet --list-runtimes` with the same x64 `dotnet.exe` selected for the package, as described in [runtime preparation](laptop-product-trial.md#select-and-prepare-once). The launcher checks framework presence without requiring an SDK; it does not enforce the servicing-patch minimum. .NET 10 Desktop Runtime does not replace .NET Framework 4.8.
- The existing SQL Server instance, a SQL administrative query client for the preparation commands, and authority to prepare only the selected trial database and its identities. The intended B engine is SQL Server 2017 Developer; record the actual engine version. SQL2022 CI is a different environment.
- Verified SQL TLS: use the hostname present in the SQL Server certificate, a trusted certificate chain, `Encrypt=True` and `TrustServerCertificate=False`. A newly installed SQL instance's automatically generated self-signed certificate is not sufficient unless its trust and identity have been deliberately configured. The package does not change shared instance network settings, certificates, authentication mode or Windows services.
- A restricted runtime identity distinct from the migration identity. The SQL-login examples require SQL authentication to have been configured on the instance. The Host independently refuses elevated or unlisted runtime privileges.
- A trusted TLS server certificate for the selected loopback origin with its private key exported as a password-protected PFX. The Host binds only the configured loopback HTTPS origin. No reverse proxy or IIS is required.

Microsoft's runtime installation reference distinguishes the core and ASP.NET shared frameworks: [Install .NET on Windows](https://learn.microsoft.com/dotnet/core/install/windows). SQL language prerequisites are described in [STRING_AGG](https://learn.microsoft.com/sql/t-sql/functions/string-agg-transact-sql) and [OPENJSON](https://learn.microsoft.com/sql/t-sql/functions/openjson-transact-sql): the product uses SQL2017 string aggregation and JSON operations that require database compatibility level 130 or higher. A fresh SQL2017 database below uses level 140.

## Fresh database

Use a SQL administrative client connected to the explicitly selected instance. Confirm its identity first:

```sql
SELECT SERVERPROPERTY('ServerName') AS ServerName,
       SERVERPROPERTY('ProductVersion') AS ProductVersion,
       SERVERPROPERTY('Edition') AS Edition;
```

Create a **new** named database. Refuse an existing name; do not replace or attach a database automatically. Historical schema fingerprints include column collations. Use the baseline collation for a fresh database instead of inheriting a different instance default:

```sql
USE [master];
IF DB_ID(N'MyDmsVn_LaptopTrial') IS NOT NULL
    THROW 51400, 'The selected database already exists; inspect it instead of recreating it.', 1;
CREATE DATABASE [MyDmsVn_LaptopTrial] COLLATE SQL_Latin1_General_CP1_CI_AS;
ALTER DATABASE [MyDmsVn_LaptopTrial] SET COMPATIBILITY_LEVEL = 140;
```

Create distinct SQL logins using unique private passwords and your normal administrative secret procedure. Do not save passwords in this document, source control, command-line arguments or shared logs. The following SQL shows the required names and scope; replace password placeholders privately before executing it:

```sql
USE [master];
CREATE LOGIN [mydmsvn_trial_migration] WITH PASSWORD=N'<private unique password>', CHECK_POLICY=ON;
CREATE LOGIN [mydmsvn_trial_runtime] WITH PASSWORD=N'<different private password>', CHECK_POLICY=ON;
USE [MyDmsVn_LaptopTrial];
CREATE USER [mydmsvn_trial_migration] FOR LOGIN [mydmsvn_trial_migration];
GRANT CONTROL TO [mydmsvn_trial_migration];
CREATE USER [mydmsvn_trial_runtime] FOR LOGIN [mydmsvn_trial_runtime];
```

Do not make the runtime login `sysadmin`, `db_owner`, `db_datareader`, `db_datawriter`, or a member of another broad role. The migration CLI refuses ordinary sysadmin use. Fresh installation uses the dedicated database CONTROL principal; it does not need a privileged runtime identity.

Take and verify a backup at a unique location readable/writable by the SQL Server service account. A SQL backup path is on the SQL Server machine, not necessarily the client. Never overwrite another database's backup:

```sql
BACKUP DATABASE [MyDmsVn_LaptopTrial]
TO DISK=N'<approved unique backup path>' WITH COPY_ONLY, CHECKSUM;
RESTORE VERIFYONLY FROM DISK=N'<same backup path>' WITH CHECKSUM;
```

Read the migration/recovery procedure and make an explicit maintenance/backup acknowledgement before invoking the shipped migrator. From the extracted package in PowerShell, inject the private **migration** connection through the current process environment. Its catalog must be the selected application database; its SQL TLS settings remain verified:

```powershell
# $privateMigrationConnection contains the connection obtained privately for this session.
$env:VPS07B_SQL_CONNECTION_STRING = $privateMigrationConnection
$env:VPS07B_OPERATOR_APPROVAL = 'approved-maintenance-and-verified-backup'
try {
    dotnet .\migrator\MyDmsVn.Server.FluentMigrator.Cli.dll migrate schema23
    if ($LASTEXITCODE -ne 0) { throw 'Migration refused or failed; preserve the database for inspection.' }
} finally {
    Remove-Item Env:VPS07B_SQL_CONNECTION_STRING, Env:VPS07B_OPERATOR_APPROVAL -ErrorAction SilentlyContinue
    $privateMigrationConnection = $null
}
```

`migrate schema23` is the current packaged target for a fresh database or verified exact schema22/23. It verifies both journals and the native schema. Exit 2 means invalid arguments/approval, 4 means preflight refusal and 1 means an unresolved failure. Stop on failure; never switch to the legacy DbUp migration commands or edit journal rows.

Next bootstrap the initial application superuser with the shipped security administration executable. Use this command only for an empty `Users` table and unbound `SystemSecuritySettings` table. In the SQL administrative client, select the application database on the intended instance and verify both returned names:

```sql
SELECT CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')) AS ServerName,
       DB_NAME() AS DatabaseName;
```

Use the returned instance name for `--server`. It may differ from the DNS alias, listener or port used in the private connection file. Use the exact database name for `--target`. If both migration environment settings are present, bootstrap refuses before opening SQL. Choose the intended source and clear any stale setting from the current PowerShell session before retrying.

```powershell
# Verify this shell has no direct migration setting before selecting a protected file.
if (-not [string]::IsNullOrWhiteSpace($env:MYDMSVN_MIGRATION_SQLSERVER_CONNECTION_STRING)) {
    throw 'Select the migration source and clear the stale direct setting before continuing.'
}
# This owner-protected file contains only the selected migration connection string.
$env:MYDMSVN_MIGRATION_SQLSERVER_CONNECTION_STRING_FILE = 'C:\private\migration.connection'
$env:Security__SuperuserUsername = 'trial_owner'
try {
    .\security-admin\MyDmsVn.Server.DbMigrator.exe security bootstrap-superuser --server 'LAPTOP\SQL2017' --target MyDmsVn_LaptopTrial
    if ($LASTEXITCODE -ne 0) { throw 'Bootstrap did not complete; inspect its safe error and retain the database.' }
} finally {
    Remove-Item Env:MYDMSVN_MIGRATION_SQLSERVER_CONNECTION_STRING_FILE, Env:Security__SuperuserUsername -ErrorAction SilentlyContinue
}
```

The executable reports the selected source (`EnvironmentFile` for this example) and verifies the live instance and database over the maintenance connection. Type the full displayed target, such as `LAPTOP\SQL2017 / MyDmsVn_LaptopTrial`, then enter a new password with masked console input. The verified SQL session is used for enrollment. A database-only target or confirmation and piped or redirected enrollment input are refused. Keep this application username consistent with `superuserUsername` in the trial configuration. No default application password is shipped.

Finally, in the SQL administrative client, enable **SQLCMD mode**, select the intended database and execute the two shipped scripts in order with these SQLCMD variables:

```sql
:setvar WebRuntimeUser "mydmsvn_trial_runtime"
:setvar MigrationUser "mydmsvn_trial_migration"
USE [MyDmsVn_LaptopTrial];
:r C:\absolute\package\sql\Provision-MyDmsVnWebPrincipals.sql
:r C:\absolute\package\sql\Provision-MyDmsVnDesktopApiGrants.sql
```

Use your client's quoting rules if the package path contains spaces. These scripts require existing users, establish the restricted Web and Desktop API grants, and refuse unsafe privileges. They do not create database users or replace authentication with test accounts. Reapply the maintained grants after upgrading, including the narrowly scoped execute grant for the Catalog and Security revision conflict terminal procedures and SELECT-only access to SecurityAuthorizationGeneration and CatalogLookupGeneration. The launcher selects exact schema23 (`MYDMSVN_CATALOG_LOOKUP_GENERATION_SCHEMA=schema23`); both caches remain disabled. Product/Warehouse empty-search opt-in remains available under its existing scoped qualification. Customer and Employee lookup and all searched lookups still use SQL. The Host checks effective privileges and exact schema23 before listening.

## Supported existing trial database

Keep the existing users, superuser binding and business data. Do not run fresh bootstrap on an existing user store. If the database is already a supported exact schema23 deployment, configure the existing bound superuser and restricted runtime identity.

For an earlier supported schema, first explicitly complete the verified preceding paths as applicable: exact schema20 (`migrate schema20`), then exact schema21 (`migrate schema21`) and exact schema22 (`migrate schema22`); reconcile both journals and the exact fingerprint before separately running `migrate schema23`. Use [the migration runbook](vps-07b-sql-migration.md). Supported admission is an exact verified DbUp schema9–13 or verified FluentMigrator state. Unknown/partial/future journals and altered schema definitions are refused. Migration/bridging of existing data requires writer drain, restricted-user maintenance, a tested protected backup/restore plan, and the original dedicated maintenance identity/visibility requirements. On SQL2017 the visibility grants are `VIEW SERVER STATE` and `VIEW ANY DEFINITION`; the extra `VIEW SERVER PERFORMANCE STATE` requirement applies to SQL2022 and later. The launcher does not grant these privileges, change database access mode, kill SQL sessions or select a recovery action.

An interrupted fresh installation at unsupported partial versions is not automatically retryable. Preserve it for operator assessment; use a different new database or a verified recovery procedure only after making that explicit decision. Keep the failure visible.

## Private certificate and configuration files

Copy `config\trial.example.json` to a private location **outside the package**. Replace the placeholders privately. The configuration has these fields:

| Field | Meaning |
| --- | --- |
| `schemaVersion` | `1` |
| `origin` | Canonical loopback HTTPS origin with `localhost` or `127.0.0.1`, for example `https://localhost:50443`. Omit trailing slash, path, credentials and query. |
| `sqlConnectionString` | Restricted runtime connection to the prepared application database, with verified SQL TLS |
| `superuserUsername` | Existing bound application superuser; no password is stored here |
| `certificatePath` | Absolute local path to the trusted HTTPS PFX |
| `certificatePassword` | PFX password, kept privately |
| `dotnetPath` (optional) | Absolute x64 `dotnet.exe` path when the desired runtime is not on PATH; no SDK is needed |

Protect the configuration file and PFX with current-user ownership and a protected DACL containing only current-user FullControl. Run this after creating your files, using their exact paths:

```powershell
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User
foreach ($path in @('C:\private\trial.json', 'C:\private\localhost.pfx')) {
    $acl = New-Object Security.AccessControl.FileSecurity
    $acl.SetOwner($sid)
    $acl.SetAccessRuleProtection($true, $false)
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
        $sid, [Security.AccessControl.FileSystemRights]::FullControl,
        [Security.AccessControl.AccessControlType]::Allow))
    Set-Acl -LiteralPath $path -AclObject $acl
}
```

The launcher refuses reparse points in these paths. Its new state directory and persisted configuration use current-user ACLs and DPAPI. Initialization copies the PFX into that protected state. Subsequent actions use the saved configuration, not changing plaintext input files.

The certificate must have a DNS subject alternative name (SAN) for `localhost` or an IP address SAN for `127.0.0.1`, according to the selected origin. The subject Common Name and a DNS SAN containing a numeric IP address do not satisfy the check. Use one of these two origins for compatibility with Windows PowerShell 5.1 and the .NET Framework Desktop URL handling.

If you do not already have a trusted localhost certificate, the following **explicit operator action** creates one using Windows certificate cmdlets. It changes only the current user's certificate stores; review the thumbprint and retain it for eventual manual removal. Choose private, initially absent export paths and a private PFX password:

```powershell
$certificate = New-SelfSignedCertificate -Type SSLServerAuthentication -DnsName 'localhost' `
    -CertStoreLocation 'Cert:\CurrentUser\My' -KeyAlgorithm RSA -KeyLength 3072 `
    -HashAlgorithm SHA256 -NotAfter (Get-Date).AddMonths(6)
$pfxPassword = Read-Host 'New localhost PFX password' -AsSecureString
Export-PfxCertificate -Cert $certificate -FilePath 'C:\private\localhost.pfx' -Password $pfxPassword | Out-Null
Export-Certificate -Cert $certificate -FilePath 'C:\private\localhost.cer' | Out-Null
Import-Certificate -FilePath 'C:\private\localhost.cer' -CertStoreLocation 'Cert:\CurrentUser\Root' | Out-Null
$certificate.Thumbprint
```

For `https://127.0.0.1:<port>`, create the certificate with `-Subject 'CN=MyDmsVn Laptop Trial' -TextExtension '2.5.29.17={text}IPAddress=127.0.0.1'` in place of `-DnsName 'localhost'`. Apply the private ACL above and put the same PFX password in your private configuration. This localhost certificate is for the Host; it does not automatically configure or authorize the SQL Server certificate. The launcher never installs certificates or changes a trust store and never disables chain/hostname validation.

## Initialize, run and preserve data

From the extracted package, choose a new canonical local state directory outside the package:

```powershell
.\Invoke-MyDmsVnLaptopTrial.ps1 -Action Initialize -ConfigurationPath C:\private\trial.json -StateRoot C:\private\trial-state
.\Invoke-MyDmsVnLaptopTrial.ps1 -Action Start -StateRoot C:\private\trial-state
.\Invoke-MyDmsVnLaptopTrial.ps1 -Action Verify -StateRoot C:\private\trial-state
.\Invoke-MyDmsVnLaptopTrial.ps1 -Action Stop -StateRoot C:\private\trial-state
.\Invoke-MyDmsVnLaptopTrial.ps1 -Action Resume -StateRoot C:\private\trial-state
```

`Initialize` validates configuration, runtime availability, the PFX and the actual SQL instance and database. Correct `CertificateInvalid` by checking the PFX password, private key and validity dates. For `CertificateServerAuthenticationRequired`, choose a TLS server certificate. For `CertificateOriginMismatch`, choose a PFX with the required DNS or IP SAN. For `CertificateNotTrusted`, verify the Windows trust chain for the selected certificate. These certificate refusals occur before a state directory or origin reservation is created.

`Start` then runs the actual Host's pre-listen schema, principal, superuser and protected-audit admission. It accepts readiness only when the verified Host process owns the loopback TCP listener and HTTPS health succeeds, then opens Desktop. Sign in with an existing application account.

`-NoDesktop` is available with Start/Resume for a bounded automated Host check. `Verify -DesktopSmoke` additionally renders the published Desktop login form and exits; that does not exercise login or business workflows. Ordinary Verify reads identity/health and does not insert trial business records.

Stop asks the owned Desktop to close before terminating the owned Host. Close any pending GUI dialog and retry if Desktop refuses to exit. An in-flight HTTP operation can have an UNKNOWN outcome when a Host is stopped; retain the normal protected pending-write state and follow the supplied recovery guidance. Stop never stops the SQL Server service, drops a database, clears audit or deletes pending writes. Resume retains the same selected package, data, signing key, certificate and audit files.

The saved state pins the package, origin and database identity/epoch. A private per-user origin reservation under `%LOCALAPPDATA%\MyDmsVn-Vps\LaptopTrialOrigins` survives Stop. Desktop pending-operation storage is scoped to the user and HTTPS authority, so a second state/database cannot silently reuse that origin. Choose a distinct loopback port for a separate trial database. Keep the reservation and pending files after a refusal. For a provably owned incomplete profile, retry Initialize with the same inputs after correcting storage access. See the [launcher recovery procedure](laptop-product-trial.md#retry-after-a-launcher-state-failure).

Useful logs are in the private state's `logs` directory; protected audit is in `audit\security.jsonl`. Keep the database, package identity, SQL version, safe failure code and requested-scenario result when reporting a defect. Preserve files after failure. No automatic database cleanup is offered. Manually removing a trial requires deliberate assessment of its pending operations, retained data and any certificate you installed; the package does not alter other trials or the shared SQL instance.
