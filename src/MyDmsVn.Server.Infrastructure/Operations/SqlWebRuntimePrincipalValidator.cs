using System;
using System.Threading;
using System.Threading.Tasks;
using MyDmsVn.Server.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;

namespace MyDmsVn.Server.Infrastructure.Operations;

public sealed class SqlWebRuntimePrincipalValidator : IRuntimeSqlPrincipalValidator
{
    private readonly bool _requireJournal;
    private readonly bool _requireResolution;
    private readonly bool _requireDesktopApi;
    private readonly bool _requireCatalogLookupGeneration;
    private readonly bool _requireSecurityConflict;
    private readonly bool _requirePermissionGeneration;
    public SqlWebRuntimePrincipalValidator(bool requireJournal = true, bool requireResolution = false, bool requireDesktopApi = false, bool requirePermissionGeneration = false, bool requireCatalogLookupGeneration = false, bool requireSecurityConflict = false)
    { _requireSecurityConflict = requireSecurityConflict; _requireCatalogLookupGeneration = requireCatalogLookupGeneration; _requirePermissionGeneration = requirePermissionGeneration || requireCatalogLookupGeneration; _requireJournal = requireJournal || requireResolution; _requireResolution = requireResolution; _requireDesktopApi = requireDesktopApi; }
    private const string MissingPermissionSql = @"SELECT CASE WHEN ISNULL(HAS_PERMS_BY_NAME(DB_NAME(),N'DATABASE',N'VIEW DEFINITION'),0)<>1 OR EXISTS (
SELECT 1 FROM (VALUES (N'Users',N'SELECT'),
(N'Roles',N'SELECT'),
(N'UserRoles',N'SELECT'),
(N'RolePermissions',N'SELECT'),
(N'UserPermissions',N'SELECT'),
(N'Products',N'SELECT'),
(N'Warehouses',N'SELECT'),
(N'Employees',N'SELECT'),
(N'Customers',N'SELECT'),
(N'GoodsReceipts',N'SELECT'),
(N'GoodsReceipts',N'INSERT'),
(N'GoodsReceipts',N'UPDATE'),
(N'GoodsReceiptLines',N'SELECT'),
(N'GoodsReceiptLines',N'INSERT'),
(N'GoodsReceiptLines',N'DELETE'),
(N'GoodsReceiptNumberSequence',N'UPDATE'),
(N'SalesReceipts',N'SELECT'),
(N'SalesReceiptLines',N'SELECT'),
(N'StockValuationEntries',N'SELECT'),
(N'StockLedger',N'SELECT'),
(N'StockBalances',N'SELECT'),
(N'SchemaVersions',N'SELECT'),
(N'SystemSecuritySettings',N'SELECT'),
(N'WebAuthSessions',N'SELECT'),
(N'WebRefreshTokens',N'SELECT'),
(N'SalesReceipts',N'INSERT'),
(N'SalesReceiptLines',N'INSERT'),
(N'StockValuationEntries',N'INSERT'),
(N'StockLedger',N'INSERT'),
(N'StockBalances',N'INSERT'),
(N'WebAuthSessions',N'INSERT'),
(N'WebRefreshTokens',N'INSERT'),
(N'SalesReceipts',N'UPDATE'),
(N'SalesReceiptLines',N'UPDATE'),
(N'SalesReceiptNumberSequence',N'UPDATE'),
(N'StockBalances',N'UPDATE'),
(N'WebAuthSessions',N'UPDATE'),
(N'WebRefreshTokens',N'UPDATE'),
(N'SalesReceiptLines',N'DELETE'),
(N'WebDeploymentState',N'SELECT'),
(N'WebOperationJournal',N'SELECT'),
(N'WebOperationJournal',N'INSERT') ) required(object_name,permission_name)
WHERE (@journal=1 OR required.object_name NOT IN(N'WebDeploymentState',N'WebOperationJournal')) AND
(ISNULL(HAS_PERMS_BY_NAME(N'dbo.'+required.object_name,N'OBJECT',required.permission_name),0)<>1 OR
(required.permission_name IN(N'SELECT',N'UPDATE') AND EXISTS(SELECT 1 FROM sys.columns c WHERE c.object_id=OBJECT_ID(N'dbo.'+required.object_name)
AND ISNULL(HAS_PERMS_BY_NAME(N'dbo.'+required.object_name,N'OBJECT',required.permission_name,c.name,N'COLUMN'),0)<>1))))
OR EXISTS(SELECT 1 FROM (VALUES(N'PasswordHash'),(N'PasswordSalt'),(N'PasswordAlgorithm'),(N'UpdatedAtUtc'),(N'UpdatedByUserId')) required(column_name)
WHERE ISNULL(HAS_PERMS_BY_NAME(N'dbo.Users',N'OBJECT',N'UPDATE',required.column_name,N'COLUMN'),0)<>1) THEN 1 ELSE 0 END;";

    // SQL Server 2022 exposes VIEW SECURITY/PERFORMANCE DEFINITION as permissions
    // implied by the existing required VIEW DEFINITION. Neither is a new grant;
    // still reject all other database-, schema-, object- or role-wide authority.
    internal const string ElevatedPermissionSql = @"SELECT CASE WHEN ISNULL(IS_SRVROLEMEMBER(N'sysadmin'), 0) = 1 OR ISNULL(IS_SRVROLEMEMBER(N'securityadmin'), 0) = 1 OR ISNULL(IS_SRVROLEMEMBER(N'serveradmin'), 0) = 1 OR ISNULL(IS_SRVROLEMEMBER(N'setupadmin'), 0) = 1 OR ISNULL(IS_SRVROLEMEMBER(N'processadmin'), 0) = 1 OR ISNULL(IS_SRVROLEMEMBER(N'diskadmin'), 0) = 1 OR ISNULL(IS_SRVROLEMEMBER(N'dbcreator'), 0) = 1 OR ISNULL(IS_SRVROLEMEMBER(N'bulkadmin'), 0) = 1 OR ISNULL(IS_ROLEMEMBER(N'db_owner'), 0) = 1 OR ISNULL(IS_ROLEMEMBER(N'db_ddladmin'), 0) = 1 OR ISNULL(IS_ROLEMEMBER(N'db_securityadmin'), 0) = 1 OR ISNULL(IS_ROLEMEMBER(N'db_accessadmin'), 0) = 1 OR ISNULL(IS_ROLEMEMBER(N'db_backupoperator'), 0) = 1 OR ISNULL(IS_ROLEMEMBER(N'db_datareader'), 0) = 1 OR ISNULL(IS_ROLEMEMBER(N'db_datawriter'), 0) = 1 OR ISNULL(IS_ROLEMEMBER(N'db_denydatareader'), 0) = 1 OR ISNULL(IS_ROLEMEMBER(N'db_denydatawriter'), 0) = 1 OR ISNULL(HAS_PERMS_BY_NAME(NULL, NULL, N'CONTROL SERVER'), 0) = 1 OR ISNULL(HAS_PERMS_BY_NAME(DB_NAME(), N'DATABASE', N'CONTROL'), 0) = 1 OR ISNULL(HAS_PERMS_BY_NAME(DB_NAME(), N'DATABASE', N'ALTER'), 0) = 1 OR ISNULL(HAS_PERMS_BY_NAME(N'dbo', N'SCHEMA', N'CONTROL'), 0) = 1 OR ISNULL(HAS_PERMS_BY_NAME(N'dbo', N'SCHEMA', N'ALTER'), 0) = 1
OR EXISTS (SELECT 1 FROM sys.schemas AS candidate
CROSS APPLY sys.fn_my_permissions(QUOTENAME(candidate.name), N'SCHEMA') AS schemaPermission WHERE schemaPermission.permission_name IN (N'SELECT', N'INSERT', N'UPDATE', N'DELETE', N'EXECUTE', N'REFERENCES'))
OR EXISTS (SELECT 1 FROM sys.objects AS candidate
INNER JOIN sys.schemas AS ownerSchema ON ownerSchema.schema_id = candidate.schema_id
CROSS APPLY sys.fn_my_permissions(QUOTENAME(ownerSchema.name) + N'.' + QUOTENAME(candidate.name), N'OBJECT') AS objectPermission WHERE candidate.is_ms_shipped = 0 AND candidate.parent_object_id = 0 AND objectPermission.permission_name IN (N'SELECT', N'INSERT', N'UPDATE', N'DELETE')
AND NOT (ownerSchema.name = N'dbo' AND ((objectPermission.permission_name = N'SELECT' AND candidate.name IN (N'Users', N'Roles', N'UserRoles', N'RolePermissions', N'UserPermissions', N'Products', N'Warehouses', N'Employees', N'Customers', N'GoodsReceipts', N'GoodsReceiptLines', N'SalesReceipts', N'SalesReceiptLines', N'StockValuationEntries', N'StockLedger', N'StockBalances', N'SchemaVersions', N'SystemSecuritySettings', N'WebAuthSessions', N'WebRefreshTokens', N'WebDeploymentState', N'WebOperationJournal')) OR (objectPermission.permission_name = N'INSERT' AND candidate.name IN (N'GoodsReceipts', N'GoodsReceiptLines', N'SalesReceipts', N'SalesReceiptLines', N'StockValuationEntries', N'StockLedger', N'StockBalances', N'WebAuthSessions', N'WebRefreshTokens', N'WebOperationJournal')) OR (objectPermission.permission_name = N'UPDATE' AND candidate.name IN (N'Users', N'GoodsReceipts', N'GoodsReceiptNumberSequence', N'SalesReceipts', N'SalesReceiptLines', N'SalesReceiptNumberSequence', N'StockBalances', N'WebAuthSessions', N'WebRefreshTokens')) OR (objectPermission.permission_name = N'DELETE' AND candidate.name IN (N'GoodsReceiptLines', N'SalesReceiptLines')))))
OR EXISTS (SELECT 1 FROM sys.tables AS ownerTable
INNER JOIN sys.schemas AS ownerSchema ON ownerSchema.schema_id = ownerTable.schema_id
INNER JOIN sys.columns AS candidate ON candidate.object_id = ownerTable.object_id
CROSS APPLY (VALUES (N'SELECT'), (N'UPDATE')) AS checkedPermission(permission_name) WHERE ownerTable.is_ms_shipped = 0 AND ISNULL(HAS_PERMS_BY_NAME(QUOTENAME(ownerSchema.name) + N'.' + QUOTENAME(ownerTable.name), N'OBJECT', checkedPermission.permission_name, candidate.name, N'COLUMN'), 0) = 1
AND NOT (ownerSchema.name = N'dbo' AND ((checkedPermission.permission_name = N'SELECT' AND ownerTable.name IN (N'Users', N'Roles', N'UserRoles', N'RolePermissions', N'UserPermissions', N'Products', N'Warehouses', N'Employees', N'Customers', N'GoodsReceipts', N'GoodsReceiptLines', N'SalesReceipts', N'SalesReceiptLines', N'StockValuationEntries', N'StockLedger', N'StockBalances', N'SchemaVersions', N'SystemSecuritySettings', N'WebAuthSessions', N'WebRefreshTokens', N'WebDeploymentState', N'WebOperationJournal')) OR (checkedPermission.permission_name = N'UPDATE' AND (ownerTable.name IN (N'GoodsReceipts', N'SalesReceipts', N'SalesReceiptLines', N'StockBalances', N'WebAuthSessions', N'WebRefreshTokens') OR (ownerTable.name = N'Users' AND candidate.name IN (N'PasswordHash', N'PasswordSalt', N'PasswordAlgorithm', N'UpdatedAtUtc', N'UpdatedByUserId')))))))
OR EXISTS (SELECT 1 FROM sys.objects AS candidate
INNER JOIN sys.schemas AS ownerSchema ON ownerSchema.schema_id = candidate.schema_id
CROSS APPLY sys.fn_my_permissions(QUOTENAME(ownerSchema.name) + N'.' + QUOTENAME(candidate.name), N'OBJECT') AS objectPermission WHERE candidate.is_ms_shipped = 0 AND objectPermission.permission_name IN (N'ALTER', N'CONTROL', N'TAKE OWNERSHIP'))
OR EXISTS (SELECT 1 FROM sys.database_principals AS candidate WHERE candidate.name <> USER_NAME() AND candidate.type <> N'R' AND (ISNULL(HAS_PERMS_BY_NAME(candidate.name, N'USER', N'IMPERSONATE'), 0) = 1 OR ISNULL(HAS_PERMS_BY_NAME(candidate.name, N'USER', N'CONTROL'), 0) = 1 OR ISNULL(HAS_PERMS_BY_NAME(candidate.name, N'USER', N'ALTER'), 0) = 1 OR ISNULL(HAS_PERMS_BY_NAME(candidate.name, N'USER', N'TAKE OWNERSHIP'), 0) = 1))
OR EXISTS (SELECT 1 FROM sys.database_principals AS candidate WHERE candidate.name <> USER_NAME() AND candidate.type = N'R' AND (ISNULL(HAS_PERMS_BY_NAME(candidate.name, N'ROLE', N'CONTROL'), 0) = 1 OR ISNULL(HAS_PERMS_BY_NAME(candidate.name, N'ROLE', N'ALTER'), 0) = 1 OR ISNULL(HAS_PERMS_BY_NAME(candidate.name, N'ROLE', N'TAKE OWNERSHIP'), 0) = 1))
OR EXISTS (SELECT 1 FROM sys.server_principals AS candidate WHERE candidate.name <> ORIGINAL_LOGIN() AND candidate.type <> N'R' AND (ISNULL(HAS_PERMS_BY_NAME(candidate.name, N'LOGIN', N'IMPERSONATE'), 0) = 1 OR ISNULL(HAS_PERMS_BY_NAME(candidate.name, N'LOGIN', N'CONTROL'), 0) = 1 OR ISNULL(HAS_PERMS_BY_NAME(candidate.name, N'LOGIN', N'ALTER'), 0) = 1 OR ISNULL(HAS_PERMS_BY_NAME(candidate.name, N'LOGIN', N'TAKE OWNERSHIP'), 0) = 1))
OR EXISTS (SELECT 1 FROM sys.server_principals AS candidate WHERE candidate.name <> ORIGINAL_LOGIN() AND candidate.type = N'R' AND (ISNULL(HAS_PERMS_BY_NAME(candidate.name, N'SERVER ROLE', N'CONTROL'), 0) = 1 OR ISNULL(HAS_PERMS_BY_NAME(candidate.name, N'SERVER ROLE', N'ALTER'), 0) = 1 OR ISNULL(HAS_PERMS_BY_NAME(candidate.name, N'SERVER ROLE', N'TAKE OWNERSHIP'), 0) = 1))
OR EXISTS (SELECT 1 FROM sys.database_permissions p JOIN sys.user_token t ON t.principal_id=p.grantee_principal_id WHERE p.state='W')
OR EXISTS (SELECT 1 FROM sys.fn_my_permissions(NULL, N'DATABASE') WHERE permission_name NOT IN (N'CONNECT', N'VIEW DEFINITION', N'VIEW ANY COLUMN ENCRYPTION KEY DEFINITION', N'VIEW ANY COLUMN MASTER KEY DEFINITION', N'VIEW SECURITY DEFINITION', N'VIEW PERFORMANCE DEFINITION'))
OR EXISTS (SELECT 1 FROM sys.objects o
CROSS APPLY sys.fn_my_permissions(QUOTENAME(OBJECT_SCHEMA_NAME(o.object_id))+N'.'+QUOTENAME(o.name),N'OBJECT') p WHERE o.is_ms_shipped=0 AND p.permission_name IN (N'EXECUTE',N'REFERENCES')) THEN 1 ELSE 0 END;";


    // The Desktop API must never run with a broad db_datawriter or security DML role.
    // These are the only extra privileges the feature requires.
    internal const string MissingDesktopApiPermissionsSql = @"SELECT CASE
WHEN ISNULL(IS_ROLEMEMBER(N'MyDmsVnDesktopApiRuntimeRole'),0) <> 1
OR EXISTS(SELECT 1 FROM (VALUES
 (N'Products',N'INSERT'),(N'Products',N'UPDATE'),
 (N'Warehouses',N'INSERT'),(N'Warehouses',N'UPDATE'),
 (N'Employees',N'INSERT'),(N'Employees',N'UPDATE'),
 (N'Customers',N'INSERT'),(N'Customers',N'UPDATE')
) required(object_name,permission_name)
WHERE ISNULL(HAS_PERMS_BY_NAME(N'dbo.'+required.object_name,N'OBJECT',required.permission_name),0)<>1)
OR EXISTS(SELECT 1 FROM (VALUES
 (N'ApplySecurityAdministration'),
 (N'ReadSecurityPermissionImportTarget'),
 (N'ApplySecurityPermissionImport')
) required(object_name)
WHERE ISNULL(HAS_PERMS_BY_NAME(N'dbo.'+required.object_name,N'OBJECT',N'EXECUTE'),0)<>1)
THEN 1 ELSE 0 END;";

    // Match one and only one known SQL fragment; a drift is a startup failure.
    private static string ReplaceExactlyOnce(string sql, string from, string to)
    {
        var index = sql.IndexOf(from, StringComparison.Ordinal);
        if (index < 0 || sql.IndexOf(from, index + from.Length, StringComparison.Ordinal) >= 0)
            throw new InvalidOperationException("The Desktop HTTP SQL privilege allowlist drifted.");
        return sql.Substring(0, index) + to + sql.Substring(index + from.Length);
    }

    internal static string EffectiveElevatedPermissionSql(bool requireResolution, bool requireDesktopApi)
    {
        var sql = requireResolution ? ElevatedPermissionSql.Replace(
            "N'WebDeploymentState', N'WebOperationJournal'",
            "N'WebDeploymentState', N'WebOperationJournal', N'WebOperationTerminalAudit'") : ElevatedPermissionSql;
        if (!requireDesktopApi) return sql;
        // Exact, bounded allowlist extensions; every other object/schema right remains forbidden.
        sql = ReplaceExactlyOnce(sql, 
            "(objectPermission.permission_name = N'INSERT' AND candidate.name IN (N'GoodsReceipts'",
            "(objectPermission.permission_name = N'INSERT' AND candidate.name IN (N'Products', N'Warehouses', N'Employees', N'Customers', N'GoodsReceipts'");
        sql = ReplaceExactlyOnce(sql, 
            "(objectPermission.permission_name = N'UPDATE' AND candidate.name IN (N'Users'",
            "(objectPermission.permission_name = N'UPDATE' AND candidate.name IN (N'Products', N'Warehouses', N'Employees', N'Customers', N'Users'");
        sql = ReplaceExactlyOnce(sql, 
            "(checkedPermission.permission_name = N'UPDATE' AND (ownerTable.name IN (N'GoodsReceipts'",
            "(checkedPermission.permission_name = N'UPDATE' AND (ownerTable.name IN (N'Products', N'Warehouses', N'Employees', N'Customers', N'GoodsReceipts'");
        sql = ReplaceExactlyOnce(sql, 
            "WHERE o.is_ms_shipped=0 AND p.permission_name IN (N'EXECUTE',N'REFERENCES')",
            "WHERE o.is_ms_shipped=0 AND (p.permission_name=N'REFERENCES' OR (p.permission_name=N'EXECUTE' AND NOT (OBJECT_SCHEMA_NAME(o.object_id)=N'dbo' AND o.name IN (N'ApplySecurityAdministration',N'ReadSecurityPermissionImportTarget',N'ApplySecurityPermissionImport'))))");
        return sql;
    }

    public async Task ValidateAsync(
        string connectionString,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new ArgumentException(
                "A SQL Server connection string is required.",
                nameof(connectionString));
        }

        using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await ValidateConnectionAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    public async Task ValidateConnectionAsync(
        SqlConnection connection,
        CancellationToken cancellationToken)
    {
        if (connection == null)
        {
            throw new ArgumentNullException(nameof(connection));
        }

        if (connection.State != System.Data.ConnectionState.Open)
        {
            throw new ArgumentException("The SQL connection must be open.", nameof(connection));
        }

        var elevated = EffectiveElevatedPermissionSql(_requireResolution, _requireDesktopApi);
        if (_requirePermissionGeneration)
        {
            // Only the exact marker's SELECT is allowed. UPDATE/INSERT/DELETE, ALTER,
            // column-level mutation and all existing broad-privilege prohibitions remain.
            elevated = elevated.Replace("N'SchemaVersions', N'SystemSecuritySettings', N'WebAuthSessions',",
                "N'SchemaVersions', N'SystemSecuritySettings', N'SecurityAuthorizationGeneration', N'WebAuthSessions',");
            using var markerGrant = SqlRead.Command(connection, null, @"
SELECT CASE WHEN OBJECT_ID(N'dbo.SecurityAuthorizationGeneration',N'U') IS NOT NULL
AND ISNULL(HAS_PERMS_BY_NAME(N'dbo.SecurityAuthorizationGeneration',N'OBJECT',N'SELECT'),0)=1
AND NOT EXISTS(SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID(N'dbo.SecurityAuthorizationGeneration')
AND ISNULL(HAS_PERMS_BY_NAME(N'dbo.SecurityAuthorizationGeneration',N'OBJECT',N'SELECT',name,N'COLUMN'),0)<>1)
THEN 1 ELSE 0 END;");
            if (Convert.ToInt32(await markerGrant.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 1)
                throw new DesktopStartupException("Security.WebRuntimePrincipalUnderprivileged", "Permission generation requires restricted read authority.");
        }
        if (_requireCatalogLookupGeneration)
        {
            elevated = elevated.Replace("N'SecurityAuthorizationGeneration', N'WebAuthSessions',",
                "N'SecurityAuthorizationGeneration', N'CatalogLookupGeneration', N'WebAuthSessions',");
            using var markerGrant = SqlRead.Command(connection, null, @"
SELECT CASE WHEN OBJECT_ID(N'dbo.CatalogLookupGeneration',N'U') IS NOT NULL
AND ISNULL(HAS_PERMS_BY_NAME(N'dbo.CatalogLookupGeneration',N'OBJECT',N'SELECT'),0)=1
AND NOT EXISTS(SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID(N'dbo.CatalogLookupGeneration')
AND ISNULL(HAS_PERMS_BY_NAME(N'dbo.CatalogLookupGeneration',N'OBJECT',N'SELECT',name,N'COLUMN'),0)<>1)
THEN 1 ELSE 0 END;");
            if (Convert.ToInt32(await markerGrant.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 1)
                throw new DesktopStartupException("Security.WebRuntimePrincipalUnderprivileged", "Catalog lookup generation requires restricted read authority.");
        }
        if (_requireResolution && _requireDesktopApi)
        {
            using var availability = SqlRead.Command(connection, null, "SELECT OBJECT_ID(N'dbo.MasterWriteJournal',N'U');");
            if (await availability.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is int)
            {
                elevated = elevated.Replace("N'WebOperationTerminalAudit'", "N'WebOperationTerminalAudit', N'MasterWriteJournal'");
                elevated = ReplaceExactlyOnce(elevated, "N'ApplySecurityPermissionImport'))))",
                    "N'ApplySecurityPermissionImport',N'CommitMasterWrite'))))");
                using var permissions = SqlRead.Command(connection, null, @"
SELECT CASE WHEN ISNULL(HAS_PERMS_BY_NAME(N'dbo.MasterWriteJournal',N'OBJECT',N'SELECT'),0)<>1
OR EXISTS(SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID(N'dbo.MasterWriteJournal')
AND ISNULL(HAS_PERMS_BY_NAME(N'dbo.MasterWriteJournal',N'OBJECT',N'SELECT',name,N'COLUMN'),0)<>1)
OR ISNULL(HAS_PERMS_BY_NAME(N'dbo.CommitMasterWrite',N'OBJECT',N'EXECUTE'),0)<>1 THEN 1 ELSE 0 END;");
                if (Convert.ToInt32(await permissions.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 0)
                    throw new DesktopStartupException("Security.WebRuntimePrincipalUnderprivileged",
                        "Master write journal requires restricted SQL grants.");
                using var terminal = SqlRead.Command(connection, null, "SELECT OBJECT_ID(N'dbo.MasterWriteTerminalAudit',N'U');");
                if (await terminal.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is int)
                {
                    elevated = elevated.Replace("N'MasterWriteJournal'", "N'MasterWriteJournal',N'MasterWriteTerminalAudit'");
                    using var terminalRead = SqlRead.Command(connection, null, @"
SELECT CASE WHEN ISNULL(HAS_PERMS_BY_NAME(N'dbo.MasterWriteTerminalAudit',N'OBJECT',N'SELECT'),0)<>1
OR EXISTS(SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID(N'dbo.MasterWriteTerminalAudit')
AND ISNULL(HAS_PERMS_BY_NAME(N'dbo.MasterWriteTerminalAudit',N'OBJECT',N'SELECT',name,N'COLUMN'),0)<>1)
THEN 1 ELSE 0 END;");
                    if (Convert.ToInt32(await terminalRead.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 0)
                        throw new DesktopStartupException("Security.WebRuntimePrincipalUnderprivileged",
                            "Master write terminal audit requires restricted read authority.");
                }
                using var catalogConflict = SqlRead.Command(connection, null, "SELECT OBJECT_ID(N'dbo.RecordCatalogVersionConflict',N'P');");
                if (await catalogConflict.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is int)
                {
                    elevated = ReplaceExactlyOnce(elevated, "N'CommitMasterWrite'))))",
                        "N'RecordCatalogVersionConflict',N'CommitMasterWrite'))))");
                    using var conflictGrant = SqlRead.Command(connection, null,
                        "SELECT ISNULL(HAS_PERMS_BY_NAME(N'dbo.RecordCatalogVersionConflict',N'OBJECT',N'EXECUTE'),0);");
                    if (Convert.ToInt32(await conflictGrant.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 1)
                        throw new DesktopStartupException("Security.WebRuntimePrincipalUnderprivileged",
                            "Catalog conflict terminal procedure requires restricted execute authority.");
                }
                if (_requireSecurityConflict)
                {
                    elevated = ReplaceExactlyOnce(elevated, "N'CommitMasterWrite'))))",
                        "N'RecordSecurityRevisionConflict',N'CommitMasterWrite'))))");
                    using var conflictGrant = SqlRead.Command(connection, null,
                        "SELECT ISNULL(HAS_PERMS_BY_NAME(N'dbo.RecordSecurityRevisionConflict',N'OBJECT',N'EXECUTE'),0);");
                    if (Convert.ToInt32(await conflictGrant.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 1)
                        throw new DesktopStartupException("Security.WebRuntimePrincipalUnderprivileged",
                            "Security conflict terminal procedure requires restricted execute authority.");
                }
                using var secure = SqlRead.Command(connection, null, "SELECT OBJECT_ID(N'dbo.CommitMasterWriteSecurity',N'P');");
                if (await secure.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is int)
                {
                    elevated = elevated.Replace("N'MasterWriteJournal'", "N'MasterWriteJournal',N'MasterWriteSecurityResult'");
                    elevated = ReplaceExactlyOnce(elevated, "N'CommitMasterWrite'))))",
                        "N'CommitMasterWrite',N'CommitMasterWriteSecurity'))))");
                    using var securityPermissions = SqlRead.Command(connection, null, @"
SELECT CASE WHEN EXISTS(SELECT 1 FROM (VALUES(N'MasterWriteSecurityResult')) AS required(Name)
WHERE ISNULL(HAS_PERMS_BY_NAME(N'dbo.'+required.Name,N'OBJECT',N'SELECT'),0)<>1
OR EXISTS(SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID(N'dbo.'+required.Name)
AND ISNULL(HAS_PERMS_BY_NAME(N'dbo.'+required.Name,N'OBJECT',N'SELECT',name,N'COLUMN'),0)<>1))
OR ISNULL(HAS_PERMS_BY_NAME(N'dbo.CommitMasterWriteSecurity',N'OBJECT',N'EXECUTE'),0)<>1 THEN 1 ELSE 0 END;");
                    if (Convert.ToInt32(await securityPermissions.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 0)
                        throw new DesktopStartupException("Security.WebRuntimePrincipalUnderprivileged",
                            "Security journal requires restricted SQL grants.");
                }
            }
        }
        using var command = SqlRead.Command(connection, null, elevated);
        var hasElevatedPermissions = await SqlRead.SingleAsync(command, reader => reader.GetInt32(0), cancellationToken).ConfigureAwait(false);
        if (hasElevatedPermissions == 1)
        {
            throw new DesktopStartupException(
                "Security.WebRuntimePrincipalOverprivileged",
                "Tài khoản kết nối runtime có quyền quản trị không được phép. Hãy cấu hình đúng tài khoản runtime giới hạn quyền.");
        }
        using var minimum = SqlRead.Command(connection, null, MissingPermissionSql,
            SqlRead.P("@journal", System.Data.SqlDbType.Bit, _requireJournal));
        if (Convert.ToInt32(await minimum.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 0)
            throw new DesktopStartupException("Security.WebRuntimePrincipalUnderprivileged", "Web runtime is missing required effective permissions.");
        if (_requireDesktopApi)
        {
            using var extra = SqlRead.Command(connection, null, MissingDesktopApiPermissionsSql);
            if (Convert.ToInt32(await extra.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 0)
                throw new DesktopStartupException("Security.WebRuntimePrincipalUnderprivileged",
                    "Desktop HTTP parity requires a separate restricted SQL grant role.");
        }
        if (_requireResolution)
        {
            using var resolution = SqlRead.Command(connection, null, @"
SELECT CASE WHEN ISNULL(HAS_PERMS_BY_NAME(N'dbo.WebOperationTerminalAudit',N'OBJECT',N'SELECT'),0)<>1
OR EXISTS(SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID(N'dbo.WebOperationTerminalAudit')
AND ISNULL(HAS_PERMS_BY_NAME(N'dbo.WebOperationTerminalAudit',N'OBJECT',N'SELECT',name,N'COLUMN'),0)<>1)
THEN 1 ELSE 0 END;");
            if (Convert.ToInt32(await resolution.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 0)
                throw new DesktopStartupException("Security.WebRuntimePrincipalUnderprivileged", "Web resolution read authority is required.");
        }
    }
}
