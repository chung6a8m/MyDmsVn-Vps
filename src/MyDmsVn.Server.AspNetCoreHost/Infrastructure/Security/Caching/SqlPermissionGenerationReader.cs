using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using MyDmsVn.Server.Application.Security;
using MyDmsVn.Server.Infrastructure.Identity;
using System.Transactions;

namespace MyDmsVn.Server.HttpHost.Security.Caching;

internal interface IPermissionGenerationReader
{
    Task<long> ReadCurrentAsync(CancellationToken cancellationToken);
}

// One instance per permission check, never shared between requests or tasks.
internal interface IPermissionCheckSession : IAsyncDisposable
{
    Task<long> ReadCurrentAsync(CancellationToken token);
    Task<PermissionSnapshot> GetSnapshotAsync(int id, string key, CancellationToken token);
    ValueTask ReleaseConnectionAsync();
    // Test attribution only; never emitted as a production metric tag.
    int? SessionId { get; }
}

internal sealed class SeparatePermissionCheckSession(IPermissionStore raw, IPermissionGenerationReader reader)
    : IPermissionCheckSession
{
    public int? SessionId => null;
    public Task<long> ReadCurrentAsync(CancellationToken token) => reader.ReadCurrentAsync(token);
    public Task<PermissionSnapshot> GetSnapshotAsync(int id, string key, CancellationToken token)
        => raw.GetSnapshotAsync(id, key, token);
    public ValueTask ReleaseConnectionAsync() => ValueTask.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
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
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        return await ReadOnConnectionAsync(connection, cancellationToken).ConfigureAwait(false);
    }

    internal IPermissionCheckSession CreateCheckSession(SqlIdentityStore raw)
        // Do not change the pre-existing raw store's enlistment behavior for
        // ambient transactions. The probes remain independent in that case.
        => Transaction.Current != null
            ? new SeparatePermissionCheckSession(raw, this)
            : new ReusedConnectionSession(this);

    private async Task<SqlConnection> OpenAsync(CancellationToken token)
    {
        var connection = new SqlConnection(_connectionString);
        var opened = Stopwatch.GetTimestamp();
        try
        {
            try { await connection.OpenAsync(token).ConfigureAwait(false); }
            finally { CachedPermissionStore.Observe("probe_open", opened); }
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<long> ReadOnConnectionAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        // The preceding raw SERIALIZABLE transaction (if any) is already
        // committed/disposed. READCOMMITTEDLOCK overrides session isolation
        // on this table; the autocommit statement ends before the next read.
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

    private sealed class ReusedConnectionSession(SqlPermissionGenerationReader owner) : IPermissionCheckSession
    {
        private SqlConnection? _connection;
        public int? SessionId => _connection?.ServerProcessId;

        private async Task<SqlConnection> ConnectionAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return _connection ??= await owner.OpenAsync(token).ConfigureAwait(false);
        }

        public async Task<long> ReadCurrentAsync(CancellationToken token)
            => await ReadOnConnectionAsync(await ConnectionAsync(token).ConfigureAwait(false), token).ConfigureAwait(false);

        public async Task<PermissionSnapshot> GetSnapshotAsync(int id, string key, CancellationToken token)
            => await SqlIdentityStore.ReadSnapshotOnOpenConnectionAsync(
                await ConnectionAsync(token).ConfigureAwait(false), id, key, token).ConfigureAwait(false);

        public async ValueTask ReleaseConnectionAsync()
        {
            var connection = _connection;
            _connection = null;
            if (connection != null) await connection.DisposeAsync().ConfigureAwait(false);
        }

        public ValueTask DisposeAsync() => ReleaseConnectionAsync();
    }
}
