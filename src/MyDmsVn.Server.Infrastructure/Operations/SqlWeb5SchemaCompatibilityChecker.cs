using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

namespace MyDmsVn.Server.Infrastructure.Operations;

public sealed class SqlWeb5SchemaCompatibilityChecker : ISchemaCompatibilityChecker
{
    public static readonly IReadOnlyList<string> Scripts = SqlWebSchemaCompatibilityChecker.Scripts.Concat(new[] { "013_WebOperationTerminalResolution.sql" }).ToArray();
    public static readonly IReadOnlyList<string> MasterWriteScripts = Scripts.Concat(new[] { "014_MasterWriteJournal.sql" }).ToArray();
    public static readonly IReadOnlyList<string> SecurityWriteScripts = MasterWriteScripts.Concat(new[] { "015_MasterWriteSecurity.sql" }).ToArray();
    public static readonly IReadOnlyList<string> TerminalWriteScripts = SecurityWriteScripts.Concat(new[] { "016_MasterWriteTerminal.sql" }).ToArray();
    public static readonly IReadOnlyList<string> CatalogRowVersionScripts = TerminalWriteScripts.Concat(new[] { "017_CatalogRowVersion.sql" }).ToArray();
    public static readonly IReadOnlyList<string> CatalogConflictScripts = CatalogRowVersionScripts.Concat(new[] { "018_CatalogConflictTerminal.sql" }).ToArray();
    public static readonly IReadOnlyList<string> PermissionGenerationScripts = CatalogConflictScripts.Concat(new[] { "019_SecurityAuthorizationGeneration.sql" }).ToArray();
    public static readonly IReadOnlyList<string> CatalogLookupProductGenerationScripts = PermissionGenerationScripts.Concat(new[] { "020_CatalogLookupProductGeneration.sql" }).ToArray();
    public static readonly IReadOnlyList<string> CatalogLookupWarehouseGenerationScripts = CatalogLookupProductGenerationScripts.Concat(new[] { "021_CatalogLookupWarehouseGeneration.sql" }).ToArray();
    public static readonly IReadOnlyList<string> CatalogLookupCustomerGenerationScripts = CatalogLookupWarehouseGenerationScripts.Concat(new[] { "022_CatalogLookupCustomerGeneration.sql" }).ToArray();
    public static readonly IReadOnlyList<string> SecurityConflictScripts = CatalogLookupCustomerGenerationScripts.Concat(new[] { "023_SecurityRevisionConflict.sql" }).ToArray();
    private readonly bool _requireSecurityConflict;
    private readonly bool _requireCustomerGeneration;
    private readonly bool _requireWarehouseGeneration;
    private readonly bool _requireCatalogLookupGeneration;
    private readonly bool _requirePermissionGeneration;
    private readonly bool _requireCatalogConflict;
    private readonly bool _requireCatalogRowVersion;
    private readonly string _connectionString;
    private readonly bool _acceptMasterWrites;
    private readonly bool _requireTerminalWrites;
    public SqlWeb5SchemaCompatibilityChecker(string connectionString, bool acceptMasterWrites = false, bool requireTerminalWrites = false, bool requireCatalogRowVersion = false, bool requireCatalogConflict = false, bool requirePermissionGeneration = false, bool requireCatalogLookupGeneration = false, bool requireWarehouseGeneration = false, bool requireCustomerGeneration = false, bool requireSecurityConflict = false)
    {
        _requireSecurityConflict = requireSecurityConflict;
        _requireCustomerGeneration = requireCustomerGeneration || requireSecurityConflict;
        _requireWarehouseGeneration = requireWarehouseGeneration || requireCustomerGeneration;
        _requireCatalogLookupGeneration = requireCatalogLookupGeneration || _requireWarehouseGeneration;
        _requirePermissionGeneration = requirePermissionGeneration || _requireCatalogLookupGeneration;
        _requireCatalogConflict = requireCatalogConflict;
        _requireCatalogRowVersion = requireCatalogRowVersion;
        _connectionString = connectionString;
        _acceptMasterWrites = acceptMasterWrites || requireTerminalWrites;
        _requireTerminalWrites = requireTerminalWrites;
    }
    public async Task<SchemaCompatibilityResult> CheckAsync(CancellationToken cancellationToken)
    {
        using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        return await CheckConnectionAsync(connection, cancellationToken, _acceptMasterWrites, _requireTerminalWrites, _requireCatalogRowVersion, _requireCatalogConflict, _requirePermissionGeneration, _requireCatalogLookupGeneration, _requireWarehouseGeneration, _requireCustomerGeneration, _requireSecurityConflict).ConfigureAwait(false);
    }
    public static async Task<SchemaCompatibilityResult> CheckConnectionAsync(SqlConnection connection, CancellationToken cancellationToken, bool acceptMasterWrites = false, bool requireTerminalWrites = false, bool requireCatalogRowVersion = false, bool requireCatalogConflict = false, bool requirePermissionGeneration = false, bool requireCatalogLookupGeneration = false, bool requireWarehouseGeneration = false, bool requireCustomerGeneration = false, bool requireSecurityConflict = false)
    {
        requireCustomerGeneration |= requireSecurityConflict;
        using var command = connection.CreateCommand(); command.CommandTimeout = 30;
        command.CommandText = "SELECT OBJECT_ID(N'dbo.SchemaVersions',N'U');";
        var journal = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (journal == null || journal == DBNull.Value)
        {
            if (requireCustomerGeneration || requireWarehouseGeneration || requireCatalogLookupGeneration || requirePermissionGeneration || requireCatalogConflict) return Result(SchemaCompatibilityStatus.TooOld);
            return await SqlWebSchemaCompatibilityChecker.CheckConnectionAsync(connection, cancellationToken).ConfigureAwait(false);
        }
        command.CommandText = "SELECT ScriptName FROM dbo.SchemaVersions ORDER BY Id;";
        var scripts = new List<string>();
        using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var name = reader.GetString(0); const string marker = ".Scripts.";
                if (requireWarehouseGeneration || requireCustomerGeneration)
                {
                    // Exact schema21 refuses aliases, whitespace and forged prefixes.
                    const string prefix = "MyDmsVn.Server.DbMigrator.Scripts.";
                    if (!name.StartsWith(prefix, StringComparison.Ordinal))
                        return Result(SchemaCompatibilityStatus.UnknownHistory);
                    scripts.Add(name.Substring(prefix.Length));
                    continue;
                }
                var index = name.LastIndexOf(marker, StringComparison.Ordinal);
                scripts.Add(index < 0 ? name.Trim() : name.Substring(index + marker.Length).Trim());
            }
        var allowed = requireSecurityConflict ? SecurityConflictScripts : requireCustomerGeneration ? CatalogLookupCustomerGenerationScripts : requireWarehouseGeneration ? CatalogLookupWarehouseGenerationScripts : requireCatalogLookupGeneration ? CatalogLookupProductGenerationScripts : requirePermissionGeneration ? PermissionGenerationScripts : requireCatalogConflict ? CatalogConflictScripts : requireCatalogRowVersion ? CatalogRowVersionScripts : acceptMasterWrites || requireTerminalWrites ? TerminalWriteScripts : Scripts;
        if (scripts.Distinct(StringComparer.Ordinal).Count() != scripts.Count ||
            !scripts.Take(allowed.Count).SequenceEqual(allowed.Take(scripts.Count), StringComparer.Ordinal))
            return Result(SchemaCompatibilityStatus.UnknownHistory);
        if (scripts.Count > allowed.Count) return Result(SchemaCompatibilityStatus.TooNew);
        if (scripts.Count < Scripts.Count)
        {
            var prior = await SqlWebSchemaCompatibilityChecker.CheckConnectionAsync(connection, cancellationToken).ConfigureAwait(false);
            return prior.IsCompatible ? Result(SchemaCompatibilityStatus.TooOld) : prior;
        }
        if (requireSecurityConflict)
        {
            if (scripts.Count != SecurityConflictScripts.Count) return Result(SchemaCompatibilityStatus.TooOld);
            return Result(await SqlSchemaDefinitionFingerprint.ReadSecurityConflictSchemaAsync(connection, cancellationToken).ConfigureAwait(false) != null
                ? SchemaCompatibilityStatus.Compatible : SchemaCompatibilityStatus.Partial);
        }
        if (requireCustomerGeneration)
        {
            if (scripts.Count != CatalogLookupCustomerGenerationScripts.Count) return Result(SchemaCompatibilityStatus.TooOld);
            return Result(await SqlSchemaDefinitionFingerprint.ReadCatalogLookupCustomerGenerationSchemaAsync(connection, cancellationToken).ConfigureAwait(false) != null
                ? SchemaCompatibilityStatus.Compatible : SchemaCompatibilityStatus.Partial);
        }
        if (requireWarehouseGeneration)
        {
            if (scripts.Count != CatalogLookupWarehouseGenerationScripts.Count) return Result(SchemaCompatibilityStatus.TooOld);
            return Result(await SqlSchemaDefinitionFingerprint.ReadCatalogLookupWarehouseGenerationSchemaAsync(connection, cancellationToken).ConfigureAwait(false) != null
                ? SchemaCompatibilityStatus.Compatible : SchemaCompatibilityStatus.Partial);
        }
        if (requireCatalogLookupGeneration)
        {
            if (scripts.Count != CatalogLookupProductGenerationScripts.Count) return Result(SchemaCompatibilityStatus.TooOld);
            return Result(await SqlSchemaDefinitionFingerprint.ReadCatalogLookupProductGenerationSchemaAsync(connection, cancellationToken).ConfigureAwait(false) != null
                ? SchemaCompatibilityStatus.Compatible : SchemaCompatibilityStatus.Partial);
        }
        if (requirePermissionGeneration)
        {
            if (scripts.Count != PermissionGenerationScripts.Count) return Result(SchemaCompatibilityStatus.TooOld);
            return Result(await SqlSchemaDefinitionFingerprint.ReadSecurityAuthorizationGenerationSchemaAsync(connection, cancellationToken).ConfigureAwait(false) != null
                ? SchemaCompatibilityStatus.Compatible : SchemaCompatibilityStatus.Partial);
        }
        if (requireCatalogConflict)
        {
            if (scripts.Count != CatalogConflictScripts.Count) return Result(SchemaCompatibilityStatus.TooOld);
            return Result(await SqlSchemaDefinitionFingerprint.ReadCatalogConflictSchemaAsync(connection, cancellationToken).ConfigureAwait(false) != null
                ? SchemaCompatibilityStatus.Compatible : SchemaCompatibilityStatus.Partial);
        }
        if (requireCatalogRowVersion && scripts.Count != CatalogRowVersionScripts.Count)
            return Result(SchemaCompatibilityStatus.TooOld);
        if (!requireCatalogRowVersion && requireTerminalWrites && scripts.Count != TerminalWriteScripts.Count)
            return Result(SchemaCompatibilityStatus.TooOld);
        var expectedFingerprint = scripts.Count switch
        {
            14 => SqlSchemaDefinitionFingerprint.Schema14,
            15 => SqlSchemaDefinitionFingerprint.Schema15,
            17 => SqlSchemaDefinitionFingerprint.Schema17Candidate,
            16 => SqlSchemaDefinitionFingerprint.Schema16,
            _ => SqlSchemaDefinitionFingerprint.Schema13
        };
        return string.Equals(await SqlSchemaDefinitionFingerprint.ReadAsync(connection, cancellationToken).ConfigureAwait(false),
            expectedFingerprint, StringComparison.Ordinal) ? Result(SchemaCompatibilityStatus.Compatible) : Result(SchemaCompatibilityStatus.Partial);
    }
    private static SchemaCompatibilityResult Result(SchemaCompatibilityStatus status) => new SchemaCompatibilityResult(status,
        "Schema." + status, status == SchemaCompatibilityStatus.Compatible ? "The selected web schema is compatible." : "Web schema13 admission refused: " + status + ".");
}
