using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

namespace MyDmsVn.Server.Infrastructure.Catalog.Caching;

internal sealed class SqlCatalogLookupGenerationReader : ICatalogLookupGenerationReader
{
    private readonly string _connectionString;

    internal SqlCatalogLookupGenerationReader(string connectionString)
    {
        _connectionString = new SqlConnectionStringBuilder(connectionString)
        {
            Enlist = false,
            ApplicationIntent = ApplicationIntent.ReadWrite
        }.ConnectionString;
    }

    public async Task<long> ReadCurrentAsync(CatalogLookupFamily family, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        using var command = new SqlCommand(
            "SELECT Generation FROM dbo.CatalogLookupGeneration WITH (READCOMMITTEDLOCK) WHERE Family=@family;",
            connection) { CommandTimeout = 30 };
        command.Parameters.Add("@family", SqlDbType.VarChar, 16).Value = family.Token();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false) || reader.IsDBNull(0))
            throw new InvalidOperationException("Catalog lookup generation marker is missing or invalid.");
        var generation = reader.GetInt64(0);
        if (generation < 0 || await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("Catalog lookup generation marker is invalid.");
        return generation;
    }
}
