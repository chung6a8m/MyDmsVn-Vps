using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using MyDmsVn.Server.Application.Security;
using MyDmsVn.Server.HttpHost.Security.Caching;
using MyDmsVn.Server.Infrastructure.Persistence;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

// Test-only, per-read observation. Production metrics retain low cardinality:
// no user, permission, connection string or other identifiers are metric tags.
internal sealed class PermissionCacheContentionTrace : IDisposable
{
    internal sealed record Stage(string Name, double Ms);
    internal sealed class Sample
    {
        public int Round { get; init; }
        public int Index { get; init; }
        public bool CacheEnabled { get; init; }
        public DateTimeOffset StartedUtc { get; set; }
        public DateTimeOffset EndedUtc { get; set; }
        public double ElapsedMs { get; set; }
        public bool Completed { get; set; }
        public List<Stage> Stages { get; } = new();
        public List<string> Outcomes { get; } = new();
        public List<long> Generations { get; } = new();
        public List<int> RawSessionIds { get; } = new();
    }

    internal sealed class Call
    {
        public int Ordinal { get; init; }
        public string Kind { get; init; } = "";
        public int? Round { get; init; }
        public int? ReadIndex { get; init; }
        public DateTimeOffset StartedUtc { get; init; }
        public DateTimeOffset EndedUtc { get; set; }
        public int? SessionId { get; set; }
        public string? Application { get; set; }
        public bool Completed { get; set; }
    }

    private readonly AsyncLocal<Sample?> _current = new();
    private readonly AsyncLocal<Call?> _currentCall = new();
    public List<Call> Calls { get; } = new();
    private readonly MeterListener _listener = new();
    public List<Sample> Samples { get; } = new();

    public PermissionCacheContentionTrace()
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == "MyDmsVn.PermissionCache" &&
                instrument.Name is "permission_cache.operations" or "permission_cache.duration")
                listener.EnableMeasurementEvents(instrument);
        };
        _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            if (_current.Value is not { } sample || instrument.Name != "permission_cache.operations") return;
            foreach (var tag in tags)
                if (tag.Key == "outcome" && tag.Value is string name)
                    for (long i = 0; i < value; i++) sample.Outcomes.Add(name);
        });
        _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
        {
            if (_current.Value is not { } sample || instrument.Name != "permission_cache.duration") return;
            foreach (var tag in tags)
                if (tag.Key == "stage" && tag.Value is string name)
                    sample.Stages.Add(new(name, value));
        });
        _listener.Start();
    }

    public async Task<PermissionSnapshot> MeasureAsync(int round, int index, bool cacheEnabled,
        Func<Task<PermissionSnapshot>> read)
    {
        if (_current.Value != null) throw new InvalidOperationException("Nested reader tracing is not supported.");
        var sample = new Sample { Round = round, Index = index, CacheEnabled = cacheEnabled };
        Samples.Add(sample);
        _current.Value = sample;
        sample.StartedUtc = DateTimeOffset.UtcNow;
        var start = Stopwatch.GetTimestamp();
        try
        {
            var result = await read().ConfigureAwait(false);
            sample.Completed = true;
            return result;
        }
        finally
        {
            sample.ElapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            sample.EndedUtc = DateTimeOffset.UtcNow;
            _current.Value = null;
        }
    }

    public IDbConnectionFactory WrapFactory(IDbConnectionFactory factory) => new TimedFactory(this, factory);
    public IPermissionStore WrapRaw(IPermissionStore raw) => new TimedRaw(this, raw);
    public IPermissionGenerationReader WrapProbe(IPermissionGenerationReader probe) => new TimedProbe(this, probe);

    public IPermissionCheckSession WrapSession(IPermissionCheckSession session, string application)
        => new TimedSession(this, session, application);

    private sealed class TimedSession(PermissionCacheContentionTrace trace, IPermissionCheckSession inner, string application)
        : IPermissionCheckSession
    {
        public int? SessionId => inner.SessionId;
        public async Task<long> ReadCurrentAsync(CancellationToken token)
        {
            var call = trace.BeginCall("probe");
            var start = Stopwatch.GetTimestamp();
            try
            {
                var value = await inner.ReadCurrentAsync(token).ConfigureAwait(false);
                trace._current.Value?.Generations.Add(value);
                call.SessionId = inner.SessionId;
                call.Application = application;
                call.Completed = true;
                return value;
            }
            finally { trace.Record("probe_call", start); trace.EndCall(call); }
        }
        public async Task<PermissionSnapshot> GetSnapshotAsync(int id, string key, CancellationToken token)
        {
            var call = trace.BeginCall("raw");
            var start = Stopwatch.GetTimestamp();
            try
            {
                var value = await inner.GetSnapshotAsync(id, key, token).ConfigureAwait(false);
                var spid = inner.SessionId ?? throw new InvalidOperationException("Missing reused SQL session.");
                trace._current.Value?.RawSessionIds.Add(spid);
                call.SessionId = spid;
                call.Application = application;
                call.Completed = true;
                return value;
            }
            finally { trace.Record("raw_call", start); trace.EndCall(call); }
        }
        public ValueTask ReleaseConnectionAsync() => inner.ReleaseConnectionAsync();
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private Call BeginCall(string kind)
    {
        if (_currentCall.Value != null) throw new InvalidOperationException("Overlapping reader SQL calls.");
        var call = new Call
        {
            Ordinal = Calls.Count, Kind = kind, Round = _current.Value?.Round,
            ReadIndex = _current.Value?.Index, StartedUtc = DateTimeOffset.UtcNow
        };
        Calls.Add(call);
        _currentCall.Value = call;
        return call;
    }

    private void EndCall(Call call)
    {
        call.EndedUtc = DateTimeOffset.UtcNow;
        _currentCall.Value = null;
    }

    private void Record(string name, long start) =>
        _current.Value?.Stages.Add(new(name, Stopwatch.GetElapsedTime(start).TotalMilliseconds));

    private sealed class TimedFactory(PermissionCacheContentionTrace trace, IDbConnectionFactory inner) : IDbConnectionFactory
    {
        public IDbConnection OpenConnection() => inner.OpenConnection();

        public async Task<IDbConnection> OpenConnectionAsync(CancellationToken token)
        {
            var start = Stopwatch.GetTimestamp();
            try
            {
                var connection = await inner.OpenConnectionAsync(token).ConfigureAwait(false);
                if (connection is SqlConnection sql)
                {
                    trace._current.Value?.RawSessionIds.Add(sql.ServerProcessId);
                    if (trace._currentCall.Value is { } call) call.SessionId = sql.ServerProcessId;
                }
                return connection;
            }
            finally { trace.Record("raw_open", start); }
        }
    }

    private sealed class TimedRaw(PermissionCacheContentionTrace trace, IPermissionStore inner) : IPermissionStore
    {
        public async Task<PermissionSnapshot> GetSnapshotAsync(int userId, string permissionKey, CancellationToken token)
        {
            var call = trace.BeginCall("raw");
            var start = Stopwatch.GetTimestamp();
            try
            {
                var result = await inner.GetSnapshotAsync(userId, permissionKey, token).ConfigureAwait(false);
                call.Completed = true;
                return result;
            }
            finally
            {
                trace.Record("raw_call", start);
                trace.EndCall(call);
            }
        }
    }

    private sealed class TimedProbe(PermissionCacheContentionTrace trace, IPermissionGenerationReader inner) : IPermissionGenerationReader
    {
        public async Task<long> ReadCurrentAsync(CancellationToken token)
        {
            var call = trace.BeginCall("probe");
            var start = Stopwatch.GetTimestamp();
            try
            {
                var generation = await inner.ReadCurrentAsync(token).ConfigureAwait(false);
                trace._current.Value?.Generations.Add(generation);
                call.Completed = true;
                return generation;
            }
            finally
            {
                trace.Record("probe_call", start);
                trace.EndCall(call);
            }
        }
    }

    public void Dispose() => _listener.Dispose();
}

// XE is deliberately enabled ONLY in the separate diagnostic blocks.
// Use generated application names, capture reader statements and completed
// non-preemptive waits, and retain raw XML even if workload assertions fail.
internal sealed class PermissionCacheContentionXe(SqlConnection control, string session, string path, string stem) : IAsyncDisposable
{
    private bool _started;
    private bool _created;

    public static async Task<PermissionCacheContentionXe> StartAsync(SqlConnection control, string rawApp,
        string probeApp, string stem, CancellationToken token)
    {
        var session = "cache01mix_" + Guid.NewGuid().ToString("N");
        var path = "/var/opt/mssql/log/" + session;
        var capture = new PermissionCacheContentionXe(control, session, path, stem);
        var appFilter = $"([sqlserver].[client_app_name]=N'{rawApp}' OR [sqlserver].[client_app_name]=N'{probeApp}')";
        var action = "ACTION(sqlserver.client_app_name,sqlserver.session_id,package0.event_sequence)";
        var ddl = $@"CREATE EVENT SESSION [{session}] ON SERVER
ADD EVENT sqlserver.sql_statement_completed({action} WHERE {appFilter}),
ADD EVENT sqlserver.sp_statement_completed({action} WHERE {appFilter}),
ADD EVENT sqlos.wait_info({action} WHERE ([opcode]=(1) AND [duration]>(0) AND {appFilter}))
ADD TARGET package0.event_file(SET filename=N'{path}.xel',max_file_size=(16),max_rollover_files=(2))
WITH (MAX_MEMORY=8192 KB,EVENT_RETENTION_MODE=ALLOW_SINGLE_EVENT_LOSS,MAX_DISPATCH_LATENCY=1 SECONDS,STARTUP_STATE=OFF);";
        // SQL2022 refuses wait_info in a NO_EVENT_LOSS session. A loss-capable
        // session is admitted only with zero observed dropped events/buffers
        // AND exact statement reconciliation; the original marker XE gate is unchanged.
        await File.WriteAllTextAsync(stem + "-xe.sql", ddl, token);
        try
        {
            await capture.Execute(ddl, token);
            capture._created = true;
            await capture.Execute($"ALTER EVENT SESSION [{session}] ON SERVER STATE=START;", token);
            capture._started = true;
            return capture;
        }
        catch
        {
            await capture.DisposeAsync();
            throw;
        }
    }

    private async Task Execute(string sql, CancellationToken token)
    {
        using var command = new SqlCommand(sql, control) { CommandTimeout = 15 };
        await command.ExecuteNonQueryAsync(token);
    }

    public async ValueTask DisposeAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var token = deadline.Token;
        var records = new XElement("xeRecords", new XAttribute("session", session));
        long droppedEvents = -1, droppedBuffers = -1;
        string? error = null;
        Exception? captureFailure = null;
        try
        {
            if (_started)
            {
                try
                {
                using (var count = new SqlCommand(@"SELECT CONVERT(bigint,dropped_event_count),CONVERT(bigint,dropped_buffer_count)
FROM sys.dm_xe_sessions WHERE name=@session;", control) { CommandTimeout = 15 })
                {
                    count.Parameters.AddWithValue("@session", session);
                    using var reader = await count.ExecuteReaderAsync(token);
                    if (!await reader.ReadAsync(token)) throw new InvalidOperationException("Missing running XE session.");
                    droppedEvents = reader.GetInt64(0);
                    droppedBuffers = reader.GetInt64(1);
                }
                }
                catch (Exception ex)
                {
                    // A missing status receipt fails validation, but still
                    // attempt to preserve whatever raw stream was captured.
                    captureFailure = ex;
                    error = ex.GetType().Name;
                }
                await Execute($"ALTER EVENT SESSION [{session}] ON SERVER STATE=STOP;", token);
                using var command = new SqlCommand("SELECT file_name,file_offset,event_data FROM sys.fn_xe_file_target_read_file(@path,NULL,NULL,NULL);", control) { CommandTimeout = 15 };
                command.Parameters.AddWithValue("@path", path + "*.xel");
                using var events = await command.ExecuteReaderAsync(token);
                while (await events.ReadAsync(token))
                    records.Add(new XElement("record", new XAttribute("fileName", events.GetString(0)),
                        new XAttribute("fileOffset", events.GetInt64(1)), XElement.Parse(events.GetString(2))));
            }
            if (captureFailure != null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captureFailure).Throw();
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name;
            throw;
        }
        finally
        {
            try
            {
                await File.WriteAllTextAsync(stem + "-xe.xml", records.ToString(), CancellationToken.None);
                await File.WriteAllTextAsync(stem + "-xe-status.json",
                    JsonSerializer.Serialize(new { droppedEvents, droppedBuffers, error }, new JsonSerializerOptions { WriteIndented = true }),
                    CancellationToken.None);
            }
            finally
            {
                if (_created)
                {
                    using var cleanupDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    await Execute($"DROP EVENT SESSION [{session}] ON SERVER;", cleanupDeadline.Token);
                }
            }
        }
    }
}
