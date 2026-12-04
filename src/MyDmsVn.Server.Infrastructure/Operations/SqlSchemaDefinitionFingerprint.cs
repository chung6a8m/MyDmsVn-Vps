using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
namespace MyDmsVn.Server.Infrastructure.Operations;
// Definition-only inventory: excludes IDs, row data, identity/sequence current values and principal grants.
// It complements the frozen schema9 per-artifact checks, including all schema10 additions.
public static class SqlSchemaDefinitionFingerprint
{
    public const string Schema9 = "F4DEEC00E8CE56F7B031F12A203A6F0B33A5991DE60E489DEE598E12AB0F412B";
    public const string Schema10 = "D8119C144DE35212FD495CF7F7BE7060A7FE6CAE55106ABD25AF795717BC0349";
    public const string Schema11 = "1B1CF2B760E4651A06D10F162E44418BB2A0DEF2E425EC9A901F55B71B03EC4F";
    public const string Schema12 = "50552E3ADC1AF4C68591D9C582B5340ED4744BB6883F085E8A7EC7053308BC87";
    // SQL2022 fresh schema17 observed in run 46557743045; candidate only.
    // Schema17 is an intermediate migration candidate, not a production Host admission.
    public const string Schema17Candidate = "BB47BE514AB4EE1035D6B644DDECA9F697C93735B4F310A319564AA885E38F2D";
    // Exact full schema19: fresh, upgrade and re-entry observed
    // on SQL2022 in run 46592975710, job 142455221447 (HEAD cd8740f).
    // Never derive the expected value from the target at admission.
    public const string Schema19 = "A00462D5AC834DCB80227DB185E424395D356F1463B51D7DAAA80D2691EE4D4A";
    public static async Task<string?> ReadSecurityAuthorizationGenerationSchemaAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        var full = await ReadAsync(connection, cancellationToken).ConfigureAwait(false);
        return string.Equals(full, Schema19, StringComparison.Ordinal) &&
            await ReadSecurityGenerationStateAsync(connection, cancellationToken).ConfigureAwait(false) ? full : null;
    }

    private static async Task<bool> ReadSecurityGenerationStateAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.CommandTimeout = 30;
        command.CommandText = @"SELECT CASE WHEN
(SELECT COUNT_BIG(*) FROM dbo.SecurityAuthorizationGeneration)=1
AND EXISTS(SELECT 1 FROM dbo.SecurityAuthorizationGeneration WHERE Id=1 AND Generation>=0)
AND EXISTS(SELECT 1 FROM sys.schemas WHERE name=N'dbo' AND principal_id=DATABASE_PRINCIPAL_ID(N'dbo'))
AND NOT EXISTS(SELECT 1 FROM sys.objects WHERE schema_id=SCHEMA_ID(N'dbo')
AND name IN(N'SecurityAuthorizationGeneration',N'Users',N'Roles',N'UserRoles',N'UserPermissions',N'RolePermissions',N'SystemSecuritySettings',
N'TR_Users_SecurityAuthorizationGeneration',N'TR_Roles_SecurityAuthorizationGeneration',N'TR_UserRoles_SecurityAuthorizationGeneration',
N'TR_UserPermissions_SecurityAuthorizationGeneration',N'TR_RolePermissions_SecurityAuthorizationGeneration',N'TR_SystemSecuritySettings_SecurityAuthorizationGeneration')
AND principal_id IS NOT NULL AND principal_id<>DATABASE_PRINCIPAL_ID(N'dbo'))
THEN 1 ELSE 0 END;";
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) == 1;
    }

    // Exact full schema20 observed independently on fresh, upgrade and re-entry:
    // run 46831973827, job 143291039041, raw artifact 15581540158 (HEAD 20a6932).
    // Neither the database under inspection nor an environment setting supplies the expected hash.
    public const string Schema20 = "C354F865C61A1DD1521AE94CD0DAC94D076BEF405904168ED70178ACB1FA1AC6";
    public static async Task<string?> ReadCatalogLookupProductGenerationSchemaAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        var full = await ReadAsync(connection, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(full, Schema20, StringComparison.Ordinal) ||
            !await ReadSecurityGenerationStateAsync(connection, cancellationToken).ConfigureAwait(false))
            return null;
        // The exact definition inventory already includes trigger text, parent, enabled state,
        // events, constraints, and the unchanged schema19 definitions. Row state and ownership
        // are checked separately; a forged seed or ownership change is not a valid capability.
        using var command = connection.CreateCommand();
        command.CommandTimeout = 30;
        command.CommandText = @"SELECT CASE WHEN
(SELECT COUNT_BIG(*) FROM dbo.CatalogLookupGeneration)=1
AND EXISTS(SELECT 1 FROM dbo.CatalogLookupGeneration WHERE Family COLLATE Latin1_General_100_BIN2='products' AND DATALENGTH(Family)=8 AND Generation>=0)
AND NOT EXISTS(SELECT 1 FROM sys.objects WHERE object_id IN
    (OBJECT_ID(N'dbo.Products'), OBJECT_ID(N'dbo.CatalogLookupGeneration'), OBJECT_ID(N'dbo.TR_Products_CatalogLookupGeneration'))
    AND principal_id IS NOT NULL AND principal_id<>DATABASE_PRINCIPAL_ID(N'dbo'))
THEN 1 ELSE 0 END;";
        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) == 1 ? full : null;
    }

    // Exact full schema21 independently observed on fresh, populated upgrade,
    // re-entry and performance DB in run 46918352973, artifact 15628385891.
    // Preserve exact prior projection, trigger definition and marker ownership.
    public const string Schema21 = "306D35438763717A5DBD66FCC1304E184B736B72CC03505F4BB4D773D12C03A9";
    public static async Task<string?> ReadCatalogLookupWarehouseGenerationSchemaAsync(
        SqlConnection connection, CancellationToken cancellationToken)
    {
        using var resource = typeof(SqlSchemaDefinitionFingerprint).Assembly.GetManifestResourceStream(
            "MyDmsVn.SchemaProof.021_CatalogLookupWarehouseGeneration.sql")
            ?? throw new InvalidOperationException("Schema.CatalogLookupWarehouseProofMissing");
        using var reader = new System.IO.StreamReader(resource, System.Text.Encoding.UTF8, true);
        var source = reader.ReadToEnd().Replace("\r\n", "\n");
        var boundary = source.IndexOf("\nGO\n", StringComparison.Ordinal);
        if (boundary <= 0) throw new InvalidOperationException("Schema.CatalogLookupWarehouseProofInvalid");
        var expected = source.Substring(boundary + 4).Trim('\r', '\n');
        using var command = connection.CreateCommand();
        command.CommandTimeout = 30;
        command.CommandText = @"
SELECT m.definition FROM sys.objects o
JOIN sys.sql_modules m ON m.object_id=o.object_id
JOIN sys.triggers t ON t.object_id=o.object_id
WHERE o.object_id=OBJECT_ID(N'dbo.TR_Warehouses_CatalogLookupGeneration',N'TR')
AND o.name COLLATE Latin1_General_100_BIN2=N'TR_Warehouses_CatalogLookupGeneration'
AND o.schema_id=SCHEMA_ID(N'dbo') AND o.type=N'TR' AND o.is_ms_shipped=0
AND o.parent_object_id=OBJECT_ID(N'dbo.Warehouses',N'U')
AND t.parent_class=1 AND t.parent_id=o.parent_object_id AND t.is_disabled=0
AND t.is_instead_of_trigger=0 AND t.is_not_for_replication=0
AND m.uses_ansi_nulls=1 AND m.uses_quoted_identifier=1 AND m.is_schema_bound=0
AND m.uses_database_collation=0 AND m.is_recompiled=0 AND m.null_on_null_input=0
AND m.execute_as_principal_id IS NULL
AND (SELECT COUNT(*) FROM sys.trigger_events e WHERE e.object_id=o.object_id)=3
AND (SELECT COUNT(*) FROM sys.trigger_events e WHERE e.object_id=o.object_id
    AND e.type_desc IN(N'INSERT',N'UPDATE',N'DELETE') AND e.is_first=0 AND e.is_last=0)=3;";
        var actual = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        if (actual == null || !string.Equals(actual.Replace("\r\n", "\n"), expected, StringComparison.Ordinal) ||
            !string.Equals(await ReadCoreAsync(connection, 30, cancellationToken, false, projectWarehouseTrigger: true).ConfigureAwait(false),
                Schema20, StringComparison.Ordinal) ||
            !await ReadSecurityGenerationStateAsync(connection, cancellationToken).ConfigureAwait(false))
            return null;
        command.CommandText = @"SELECT CASE WHEN
(SELECT COUNT_BIG(*) FROM dbo.CatalogLookupGeneration)=2
AND OBJECT_ID(N'dbo.FluentMigratorVersionInfo',N'U') IS NOT NULL
AND EXISTS(SELECT 1 FROM dbo.CatalogLookupGeneration WHERE Family COLLATE Latin1_General_100_BIN2='products' AND DATALENGTH(Family)=8 AND Generation>=0)
AND EXISTS(SELECT 1 FROM dbo.CatalogLookupGeneration WHERE Family COLLATE Latin1_General_100_BIN2='warehouses' AND DATALENGTH(Family)=10 AND Generation>=0)
AND EXISTS(SELECT 1 FROM sys.schemas WHERE name=N'dbo' AND principal_id=DATABASE_PRINCIPAL_ID(N'dbo'))
AND NOT EXISTS(SELECT 1 FROM sys.objects WHERE object_id IN
    (OBJECT_ID(N'dbo.Products'),OBJECT_ID(N'dbo.Warehouses'),OBJECT_ID(N'dbo.CatalogLookupGeneration'),
     OBJECT_ID(N'dbo.TR_Products_CatalogLookupGeneration'),OBJECT_ID(N'dbo.TR_Warehouses_CatalogLookupGeneration'))
    AND principal_id IS NOT NULL AND principal_id<>DATABASE_PRINCIPAL_ID(N'dbo'))
THEN 1 ELSE 0 END;";
        if (Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 1)
            return null;
        var full = await ReadCoreAsync(connection, 30, cancellationToken, false).ConfigureAwait(false);
        return string.Equals(full, Schema21, StringComparison.Ordinal) ? full : null;
    }

    // Full candidate fingerprint observed in SQL2022 run 47053149875,
    // artifact 15695416920, HEAD f905e84 (independent raw ZIP review).
    // Exact prior projection and pinned full hash are both required.
    public const string Schema22 = "A77406B75FB049E1FEB0BE51555AF80AB4B7184F4214DD85AA9D741046E5CC53";

    // Observed on guarded fresh SQL2022, populated schema22 upgrade and schema23 re-entry.
    public const string Schema23 = "1E33ECF44A7C1B5709022AF00B42EE9649D8C59B3AB868C87DB2F192964AE03F";
    public static async Task<string?> ReadSecurityConflictSchemaAsync(SqlConnection connection, CancellationToken token)
    {
        if (await ReadCatalogLookupCustomerGenerationSchemaAsync(connection, token, true).ConfigureAwait(false) == null) return null;
        using var owner = connection.CreateCommand();
        owner.CommandText = "SELECT COUNT(*) FROM sys.procedures WHERE object_id=OBJECT_ID(N'dbo.RecordSecurityRevisionConflict',N'P') AND (principal_id IS NULL OR principal_id=DATABASE_PRINCIPAL_ID(N'dbo'));";
        if (!Equals(await owner.ExecuteScalarAsync(token).ConfigureAwait(false), 1)) return null;
        var full = await ReadCoreAsync(connection, 30, token, false).ConfigureAwait(false);
        return full == Schema23 ? full : null;
    }

    public static Task<string?> ReadCatalogLookupCustomerGenerationSchemaAsync(SqlConnection connection, CancellationToken cancellationToken) =>
        ReadCatalogLookupCustomerGenerationSchemaAsync(connection, cancellationToken, false);

    private static async Task<string?> ReadCatalogLookupCustomerGenerationSchemaAsync(
        SqlConnection connection, CancellationToken cancellationToken, bool projectSecurityConflict)
    {
        using var resource = typeof(SqlSchemaDefinitionFingerprint).Assembly.GetManifestResourceStream(
            "MyDmsVn.SchemaProof.022_CatalogLookupCustomerGeneration.sql")
            ?? throw new InvalidOperationException("Schema.CatalogLookupCustomerProofMissing");
        using var reader = new System.IO.StreamReader(resource, System.Text.Encoding.UTF8, true);
        var source = reader.ReadToEnd().Replace("\r\n", "\n");
        var boundary = source.IndexOf("\nGO\n", StringComparison.Ordinal);
        if (boundary <= 0) throw new InvalidOperationException("Schema.CatalogLookupCustomerProofInvalid");
        var expected = source.Substring(boundary + 4).Trim('\r', '\n');
        using var command = connection.CreateCommand();
        command.CommandTimeout = 30;
        command.CommandText = @"
SELECT m.definition FROM sys.objects o
JOIN sys.sql_modules m ON m.object_id=o.object_id
JOIN sys.triggers t ON t.object_id=o.object_id
WHERE o.object_id=OBJECT_ID(N'dbo.TR_Customers_CatalogLookupGeneration',N'TR')
AND o.name COLLATE Latin1_General_100_BIN2=N'TR_Customers_CatalogLookupGeneration'
AND o.schema_id=SCHEMA_ID(N'dbo') AND o.type=N'TR' AND o.is_ms_shipped=0
AND o.parent_object_id=OBJECT_ID(N'dbo.Customers',N'U')
AND t.parent_class=1 AND t.parent_id=o.parent_object_id AND t.is_disabled=0
AND t.is_instead_of_trigger=0 AND t.is_not_for_replication=0
AND m.uses_ansi_nulls=1 AND m.uses_quoted_identifier=1 AND m.is_schema_bound=0
AND m.uses_database_collation=0 AND m.is_recompiled=0 AND m.null_on_null_input=0
AND m.execute_as_principal_id IS NULL
AND (SELECT COUNT(*) FROM sys.trigger_events e WHERE e.object_id=o.object_id)=3
AND (SELECT COUNT(*) FROM sys.trigger_events e WHERE e.object_id=o.object_id
    AND e.type_desc IN(N'INSERT',N'UPDATE',N'DELETE') AND e.is_first=0 AND e.is_last=0)=3;";
        var actual = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        if (actual == null || !string.Equals(actual.Replace("\r\n", "\n"), expected, StringComparison.Ordinal) ||
            !string.Equals(await ReadCoreAsync(connection, 30, cancellationToken, false, projectCustomerTrigger: true, projectSecurityConflict: projectSecurityConflict).ConfigureAwait(false),
                Schema21, StringComparison.Ordinal) ||
            !await ReadSecurityGenerationStateAsync(connection, cancellationToken).ConfigureAwait(false))
            return null;
        command.CommandText = @"SELECT CASE WHEN
(SELECT COUNT_BIG(*) FROM dbo.CatalogLookupGeneration)=3
AND OBJECT_ID(N'dbo.FluentMigratorVersionInfo',N'U') IS NOT NULL
AND EXISTS(SELECT 1 FROM dbo.CatalogLookupGeneration WHERE Family COLLATE Latin1_General_100_BIN2='products' AND DATALENGTH(Family)=8 AND Generation>=0)
AND EXISTS(SELECT 1 FROM dbo.CatalogLookupGeneration WHERE Family COLLATE Latin1_General_100_BIN2='warehouses' AND DATALENGTH(Family)=10 AND Generation>=0)
AND EXISTS(SELECT 1 FROM dbo.CatalogLookupGeneration WHERE Family COLLATE Latin1_General_100_BIN2='customers' AND DATALENGTH(Family)=9 AND Generation>=0)
AND EXISTS(SELECT 1 FROM sys.schemas WHERE name=N'dbo' AND principal_id=DATABASE_PRINCIPAL_ID(N'dbo'))
AND NOT EXISTS(SELECT 1 FROM sys.objects WHERE object_id IN
    (OBJECT_ID(N'dbo.Products'),OBJECT_ID(N'dbo.Warehouses'),OBJECT_ID(N'dbo.Customers'),OBJECT_ID(N'dbo.CatalogLookupGeneration'),
     OBJECT_ID(N'dbo.TR_Products_CatalogLookupGeneration'),OBJECT_ID(N'dbo.TR_Warehouses_CatalogLookupGeneration'),OBJECT_ID(N'dbo.TR_Customers_CatalogLookupGeneration'))
    AND principal_id IS NOT NULL AND principal_id<>DATABASE_PRINCIPAL_ID(N'dbo'))
THEN 1 ELSE 0 END;";
        if (Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 1)
            return null;
        var full = await ReadCoreAsync(connection, 30, cancellationToken, false, projectSecurityConflict: projectSecurityConflict).ConfigureAwait(false);
        return string.Equals(full, Schema22, StringComparison.Ordinal) ? full : null;
    }

    // Full native fingerprint observed on SQL2022 fresh, upgrade and re-entry
    // in run 46564910125, job 142361375259 (HEAD 410d236).
    public const string Schema18 = "5F3D0B4A2CD9B904B8A48A1F6C3F2BBAEFC2918D4E0AF7D4B679E9716568451C";
    public const string Schema16 = "ABBB0E30D9A5CFA78EC21862ED86979283DA59964217C465D5419CA4C880139D";
    public const string Schema15 = "434B3A3B6C2A123C0B9CEF827525AD30E759BFDA1E4BD414A6714BF4B20544D1";
    public const string Schema14 = "DA520B463F837483A61842510EC159B995BBCBE5245DA158B7801B57823EA817";
    public const string Schema13 = "D0A86EA0CACAB3D68F1188A1166227DFA5DE452572D1719CD55A3FA3C16F02C9";
    public static Task<string> ReadAsync(SqlConnection connection, CancellationToken cancellationToken) => ReadAsync(connection, 30, cancellationToken);
    public static Task<string> ReadAsync(SqlConnection connection, int commandTimeout, CancellationToken cancellationToken)
        => ReadCoreAsync(connection, commandTimeout, cancellationToken, false);

    // A-increment discovery only: do not use this as Host schema admission.
    // Validate the exact four added columns and all the remaining schema16
    // signatures before emitting the FULL fingerprint for independent review.
    public static async Task<string> ReadCatalogRowVersionCandidateAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        using var command = connection.CreateCommand();
        command.CommandTimeout = 30;
        command.CommandText = @"
SELECT COUNT(*)
FROM (VALUES(N'Products'),(N'Warehouses'),(N'Employees'),(N'Customers')) AS expected(TableName)
JOIN sys.tables t ON t.object_id=OBJECT_ID(N'dbo.'+expected.TableName,N'U')
JOIN sys.columns c ON c.object_id=t.object_id
WHERE c.name COLLATE Latin1_General_100_BIN2=N'RowVersion'
AND c.system_type_id=189 AND c.user_type_id=189
AND c.max_length=8 AND c.precision=0 AND c.scale=0 AND c.is_nullable=0
AND c.is_identity=0 AND c.is_computed=0 AND c.is_rowguidcol=0
AND c.is_filestream=0 AND c.is_replicated=0 AND c.is_sparse=0 AND c.is_column_set=0
AND c.generated_always_type=0 AND c.encryption_type IS NULL AND c.collation_name IS NULL
AND c.default_object_id=0 AND c.rule_object_id=0
AND c.column_id=(SELECT MAX(other.column_id) FROM sys.columns other WHERE other.object_id=t.object_id);";
        if (Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) != 4 ||
            !string.Equals(await ReadCoreAsync(connection, 30, cancellationToken, true).ConfigureAwait(false), Schema16, StringComparison.Ordinal))
            throw new InvalidOperationException("Schema.CatalogRowVersionCandidateDefinitionMismatch");
        return await ReadCoreAsync(connection, 30, cancellationToken, false).ConfigureAwait(false);
    }

    // Exact schema18 admission: the entire prior definition fingerprint plus
    // the only new object/module with its reviewed, immutable definition.
    // No wildcard exclusion of other procedures or SQL definitions.
    public static async Task<string?> ReadCatalogConflictSchemaAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        using var resource = typeof(SqlSchemaDefinitionFingerprint).Assembly.GetManifestResourceStream(
            "MyDmsVn.SchemaProof.018_CatalogConflictTerminal.sql")
            ?? throw new InvalidOperationException("Schema.CatalogConflictProofMissing");
        using var reader = new System.IO.StreamReader(resource, System.Text.Encoding.UTF8, true);
        var source = reader.ReadToEnd().Replace("\r\n", "\n");
        var boundary = source.IndexOf("\nGO\n", StringComparison.Ordinal);
        if (boundary <= 0) throw new InvalidOperationException("Schema.CatalogConflictProofInvalid");
        var expected = source.Substring(0, boundary).Trim('\r', '\n');
        using var command = connection.CreateCommand();
        command.CommandTimeout = 30;
        command.CommandText = @"
SELECT m.definition FROM sys.objects o JOIN sys.sql_modules m ON o.object_id=m.object_id
WHERE o.object_id=OBJECT_ID(N'dbo.RecordCatalogVersionConflict',N'P')
AND o.name COLLATE Latin1_General_100_BIN2=N'RecordCatalogVersionConflict'
AND o.schema_id=SCHEMA_ID(N'dbo') AND o.type=N'P' AND o.parent_object_id=0 AND o.is_ms_shipped=0
AND m.uses_ansi_nulls=1 AND m.uses_quoted_identifier=1 AND m.is_schema_bound=0
AND m.uses_database_collation=0 AND m.is_recompiled=0 AND m.null_on_null_input=0
AND m.execute_as_principal_id IS NULL;";
        var actual = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        if (actual == null || !string.Equals(actual.Replace("\r\n", "\n"), expected, StringComparison.Ordinal) ||
            !string.Equals(await ReadCoreAsync(connection, 30, cancellationToken, false, true).ConfigureAwait(false),
                Schema17Candidate, StringComparison.Ordinal))
            return null;
        var full = await ReadCoreAsync(connection, 30, cancellationToken, false).ConfigureAwait(false);
        return string.Equals(full, Schema18, StringComparison.Ordinal) ? full : null;
    }

    private static async Task<string> ReadCoreAsync(SqlConnection connection, int commandTimeout, CancellationToken cancellationToken,
        bool projectCandidateColumns, bool projectCatalogConflict = false, bool projectWarehouseTrigger = false, bool projectCustomerTrigger = false, bool projectSecurityConflict = false)
    {
        if (commandTimeout <= 0 || commandTimeout > 30) throw new ArgumentOutOfRangeException(nameof(commandTimeout));
        cancellationToken.ThrowIfCancellationRequested();
        // Permit only the exact FM journal shape; never waive other SQL definitions.
        await SqlFluentMigratorVersionTableProof.VerifyAsync(connection, cancellationToken).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandTimeout = commandTimeout;
        command.CommandText = @"
DECLARE @s nvarchar(max);
WITH signatures AS (
SELECT CONCAT(N'O|',SCHEMA_NAME(schema_id),N'|',name,N'|',type) AS signature FROM sys.objects WHERE is_ms_shipped=0
AND (@projectWarehouseTrigger=0 OR object_id<>ISNULL(OBJECT_ID(N'dbo.TR_Warehouses_CatalogLookupGeneration',N'TR'),-1))
AND (@projectCustomerTrigger=0 OR object_id<>ISNULL(OBJECT_ID(N'dbo.TR_Customers_CatalogLookupGeneration',N'TR'),-1))
UNION ALL SELECT CONCAT(N'C|',OBJECT_SCHEMA_NAME(object_id),N'|',OBJECT_NAME(object_id),N'|',column_id,N'|',name,N'|',TYPE_NAME(user_type_id),N'|',max_length,N'|',precision,N'|',scale,N'|',is_nullable,N'|',is_identity,N'|',is_computed,N'|',is_ansi_padded,N'|',is_rowguidcol,N'|',is_filestream,N'|',is_replicated,N'|',is_sparse,N'|',is_column_set,N'|',generated_always_type,N'|',ISNULL(encryption_type,0),N'|',collation_name) FROM sys.columns WHERE OBJECTPROPERTY(object_id,'IsMSShipped')=0
AND (@projectCandidateColumns=0 OR NOT (OBJECT_SCHEMA_NAME(object_id)=N'dbo' AND OBJECT_NAME(object_id) IN (N'Products',N'Warehouses',N'Employees',N'Customers') AND name COLLATE Latin1_General_100_BIN2=N'RowVersion'))
UNION ALL SELECT CONCAT(N'D|',OBJECT_SCHEMA_NAME(parent_object_id),N'|',OBJECT_NAME(parent_object_id),N'|',name,N'|',parent_column_id,N'|',definition) FROM sys.default_constraints WHERE is_ms_shipped=0
UNION ALL SELECT CONCAT(N'K|',OBJECT_SCHEMA_NAME(parent_object_id),N'|',OBJECT_NAME(parent_object_id),N'|',name,N'|',is_disabled,N'|',is_not_trusted,N'|',is_not_for_replication,N'|',definition) FROM sys.check_constraints WHERE is_ms_shipped=0
UNION ALL SELECT CONCAT(N'F|',OBJECT_SCHEMA_NAME(parent_object_id),N'|',OBJECT_NAME(parent_object_id),N'|',name,N'|',OBJECT_SCHEMA_NAME(referenced_object_id),N'|',OBJECT_NAME(referenced_object_id),N'|',is_disabled,N'|',is_not_trusted,N'|',is_not_for_replication,N'|',delete_referential_action,N'|',update_referential_action) FROM sys.foreign_keys WHERE is_ms_shipped=0
UNION ALL SELECT CONCAT(N'FC|',OBJECT_NAME(f.constraint_object_id),N'|',f.constraint_column_id,N'|',COL_NAME(f.parent_object_id,f.parent_column_id),N'|',COL_NAME(f.referenced_object_id,f.referenced_column_id)) FROM sys.foreign_key_columns AS f
UNION ALL SELECT CONCAT(N'I|',OBJECT_SCHEMA_NAME(object_id),N'|',OBJECT_NAME(object_id),N'|',name,N'|',type,N'|',is_unique,N'|',is_primary_key,N'|',is_unique_constraint,N'|',is_disabled,N'|',is_hypothetical,N'|',has_filter,N'|',filter_definition,N'|',ignore_dup_key,N'|',allow_row_locks,N'|',allow_page_locks) FROM sys.indexes WHERE OBJECTPROPERTY(object_id,'IsMSShipped')=0
UNION ALL SELECT CONCAT(N'IC|',OBJECT_SCHEMA_NAME(c.object_id),N'|',OBJECT_NAME(c.object_id),N'|',i.name,N'|',c.index_column_id,N'|',COL_NAME(c.object_id,c.column_id),N'|',c.key_ordinal,N'|',c.is_descending_key,N'|',c.is_included_column) FROM sys.index_columns AS c JOIN sys.indexes AS i ON i.object_id=c.object_id AND i.index_id=c.index_id WHERE OBJECTPROPERTY(c.object_id,'IsMSShipped')=0
UNION ALL SELECT CONCAT(N'M|',OBJECT_SCHEMA_NAME(object_id),N'|',OBJECT_NAME(object_id),N'|',uses_ansi_nulls,N'|',uses_quoted_identifier,N'|',is_schema_bound,N'|',uses_database_collation,N'|',is_recompiled,N'|',null_on_null_input,N'|',CASE WHEN execute_as_principal_id>0 THEN USER_NAME(execute_as_principal_id) ELSE CONVERT(nvarchar(20),execute_as_principal_id) END,N'|',REPLACE(definition,CHAR(13)+CHAR(10),CHAR(10))) FROM sys.sql_modules WHERE OBJECTPROPERTY(object_id,'IsMSShipped')=0
AND (@projectWarehouseTrigger=0 OR object_id<>ISNULL(OBJECT_ID(N'dbo.TR_Warehouses_CatalogLookupGeneration',N'TR'),-1))
AND (@projectCustomerTrigger=0 OR object_id<>ISNULL(OBJECT_ID(N'dbo.TR_Customers_CatalogLookupGeneration',N'TR'),-1))
UNION ALL SELECT CONCAT(N'T|',OBJECT_SCHEMA_NAME(object_id),N'|',name,N'|',parent_class,N'|',OBJECT_NAME(parent_id),N'|',is_disabled,N'|',is_instead_of_trigger,N'|',is_not_for_replication) FROM sys.triggers WHERE is_ms_shipped=0
AND (@projectWarehouseTrigger=0 OR object_id<>ISNULL(OBJECT_ID(N'dbo.TR_Warehouses_CatalogLookupGeneration',N'TR'),-1))
AND (@projectCustomerTrigger=0 OR object_id<>ISNULL(OBJECT_ID(N'dbo.TR_Customers_CatalogLookupGeneration',N'TR'),-1))
UNION ALL SELECT CONCAT(N'TE|',OBJECT_NAME(object_id),N'|',type,N'|',is_first,N'|',is_last) FROM sys.trigger_events WHERE (@projectWarehouseTrigger=0 OR object_id<>ISNULL(OBJECT_ID(N'dbo.TR_Warehouses_CatalogLookupGeneration',N'TR'),-1))
AND (@projectCustomerTrigger=0 OR object_id<>ISNULL(OBJECT_ID(N'dbo.TR_Customers_CatalogLookupGeneration',N'TR'),-1))
UNION ALL SELECT CONCAT(N'S|',SCHEMA_NAME(schema_id),N'|',name,N'|',TYPE_NAME(user_type_id),N'|',CONVERT(nvarchar(100),start_value),N'|',CONVERT(nvarchar(100),increment),N'|',CONVERT(nvarchar(100),minimum_value),N'|',CONVERT(nvarchar(100),maximum_value),N'|',is_cycling) FROM sys.sequences WHERE is_ms_shipped=0
UNION ALL SELECT CONCAT(N'ID|',OBJECT_NAME(object_id),N'|',name,N'|',CONVERT(nvarchar(100),seed_value),N'|',CONVERT(nvarchar(100),increment_value),N'|',is_not_for_replication) FROM sys.identity_columns WHERE OBJECTPROPERTY(object_id,'IsMSShipped')=0
UNION ALL SELECT CONCAT(N'CC|',OBJECT_NAME(object_id),N'|',name,N'|',definition,N'|',is_persisted) FROM sys.computed_columns WHERE OBJECTPROPERTY(object_id,'IsMSShipped')=0
UNION ALL SELECT CONCAT(N'UT|',SCHEMA_NAME(schema_id),N'|',name) FROM sys.types WHERE is_user_defined=1
)
SELECT @s=STRING_AGG(CONVERT(nvarchar(max),signature) COLLATE Latin1_General_100_BIN2,N';') WITHIN GROUP(ORDER BY signature COLLATE Latin1_General_100_BIN2) FROM signatures WHERE NOT (
(@projectSecurityConflict=1 AND (signature COLLATE Latin1_General_100_BIN2=N'O|dbo|RecordSecurityRevisionConflict|P' OR signature COLLATE Latin1_General_100_BIN2 LIKE N'M|dbo|RecordSecurityRevisionConflict|%')) OR
(@projectCatalogConflict=1 AND (signature COLLATE Latin1_General_100_BIN2=N'O|dbo|RecordCatalogVersionConflict|P' OR signature COLLATE Latin1_General_100_BIN2 LIKE N'M|dbo|RecordCatalogVersionConflict|%')) OR
signature COLLATE Latin1_General_100_BIN2 LIKE N'O|dbo|FluentMigratorVersionInfo|%' OR
signature COLLATE Latin1_General_100_BIN2 LIKE N'C|dbo|FluentMigratorVersionInfo|%' OR
signature COLLATE Latin1_General_100_BIN2 LIKE N'D|dbo|FluentMigratorVersionInfo|%' OR
signature COLLATE Latin1_General_100_BIN2 LIKE N'K|dbo|FluentMigratorVersionInfo|%' OR
signature COLLATE Latin1_General_100_BIN2 LIKE N'F|dbo|FluentMigratorVersionInfo|%' OR
signature COLLATE Latin1_General_100_BIN2 LIKE N'I|dbo|FluentMigratorVersionInfo|%' OR
signature COLLATE Latin1_General_100_BIN2 LIKE N'IC|dbo|FluentMigratorVersionInfo|%' OR
signature COLLATE Latin1_General_100_BIN2 LIKE N'ID|FluentMigratorVersionInfo|%'
);
SELECT CONVERT(varchar(64),HASHBYTES('SHA2_256',@s),2);";
        command.Parameters.Add("@projectCandidateColumns", System.Data.SqlDbType.Bit).Value = projectCandidateColumns;
        command.Parameters.Add("@projectSecurityConflict", System.Data.SqlDbType.Bit).Value = projectSecurityConflict;
        command.Parameters.Add("@projectCatalogConflict", System.Data.SqlDbType.Bit).Value = projectCatalogConflict;
        command.Parameters.Add("@projectWarehouseTrigger", System.Data.SqlDbType.Bit).Value = projectWarehouseTrigger;
        command.Parameters.Add("@projectCustomerTrigger", System.Data.SqlDbType.Bit).Value = projectCustomerTrigger;
        return (string)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
    }
}
