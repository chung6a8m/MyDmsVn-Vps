using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

namespace MyDmsVn.Server.HttpHost.Security.Caching;

internal interface IPermissionGenerationReader
{
    Task<long> ReadCurrentAsync(CancellationToken cancellationToken);
}

internal sealed class SqlPermissionGenerationReader : IPermissionGenerationReader
{
    private readonly string _connectionString;

    internal SqlPermissionGenerationReader(string connectionString)
    {
        // Each probe observes the primary independently of any ambient transaction.
        _connectionString = new SqlConnectionStringBuilder(connectionString)
        {
            Enlist = false,
            ApplicationIntent = ApplicationIntent.ReadWrite
        }.ConnectionString;
    }

    public async Task<long> ReadCurrentAsync(CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(_connectionString);
        var opened = Stopwatch.GetTimestamp();
        try { await connection.OpenAsync(cancellationToken).ConfigureAwait(false); }
        finally { CachedPermissionStore.Observe("probe_open", opened); }
        var queried = Stopwatch.GetTimestamp();
        try
        {
            using var command = new SqlCommand(
                "SELECT Generation FROM dbo.SecurityAuthorizationGeneration WITH (READCOMMITTEDLOCK) WHERE Id=1;",
                connection);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ||
                reader.IsDBNull(0))
                throw new InvalidOperationException("Permission generation marker is missing or invalid.");
            var generation = reader.GetInt64(0);
            if (generation < 0 || await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException("Permission generation marker is invalid.");
            return generation;
        }
        finally { CachedPermissionStore.Observe("probe_sql", queried); }
    }
}
