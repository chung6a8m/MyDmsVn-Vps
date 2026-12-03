using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using Xunit;

namespace MyDmsVn.Server.AspNetCoreHost.Tests;

// Only used by the disposable SQL suite. Synthetic Product writes, no session,
// credentials, or customer payloads. The unique application tag attributes
// server-observed LINQ-to-DB commands instead of inferring SQL from C# source.
internal sealed class CatalogLookupProductWriterTrace : IAsyncDisposable
{
    private readonly SqlConnection _oracle;
    private readonly string _name = "cache02_" + Guid.NewGuid().ToString("N");
    private readonly string _directory;
    private bool _created;
    private bool _started;
    private XElement? _capture;
    internal string ApplicationName => _name + "_writer";
    private string Target => "/var/opt/mssql/log/" + _name;

    private readonly string _table;
    private CatalogLookupProductWriterTrace(SqlConnection oracle, string table, string directory)
    {
        _oracle = oracle;
        if (table != "Products" && table != "Warehouses" && table != "Customers") throw new ArgumentOutOfRangeException(nameof(table));
        _table = table;
        _directory = Path.Combine(Environment.GetEnvironmentVariable("GITHUB_WORKSPACE")
            ?? throw new InvalidOperationException("Missing disposable CI workspace."), directory);
        Directory.CreateDirectory(_directory);
    }

    internal static async Task<CatalogLookupProductWriterTrace> StartAsync(SqlConnection oracle, CancellationToken token,
        string table = "Products", string directory = "cache02-writer-xe")
    {
        var trace = new CatalogLookupProductWriterTrace(oracle, table, directory);
        var ddl = $@"CREATE EVENT SESSION [{trace._name}] ON SERVER
ADD EVENT sqlserver.sql_statement_completed(
    ACTION(sqlserver.client_app_name,sqlserver.session_id,package0.event_sequence)
    WHERE ([sqlserver].[client_app_name]=N'{trace.ApplicationName}')),
ADD EVENT sqlserver.sp_statement_completed(
    ACTION(sqlserver.client_app_name,sqlserver.session_id,package0.event_sequence)
    WHERE ([sqlserver].[client_app_name]=N'{trace.ApplicationName}')),
ADD EVENT sqlserver.rpc_completed(
    ACTION(sqlserver.client_app_name,sqlserver.session_id,package0.event_sequence)
    WHERE ([sqlserver].[client_app_name]=N'{trace.ApplicationName}'))
ADD TARGET package0.event_file(SET filename=N'{trace.Target}.xel',max_file_size=(8),max_rollover_files=(2))
WITH (MAX_MEMORY=4096 KB,EVENT_RETENTION_MODE=NO_EVENT_LOSS,MAX_DISPATCH_LATENCY=1 SECONDS,STARTUP_STATE=OFF);";
        await File.WriteAllTextAsync(Path.Combine(trace._directory, "writer-session.sql"), ddl, token);
        try
        {
            await CatalogLookupCacheGenerationSqlTests.Execute(oracle, ddl, token);
            trace._created = true;
            await CatalogLookupCacheGenerationSqlTests.Execute(oracle, $"ALTER EVENT SESSION [{trace._name}] ON SERVER STATE=START;", token);
            trace._started = true;
            return trace;
        }
        catch { await trace.DisposeAsync(); throw; }
    }

    private async Task<XElement> CaptureAsync(CancellationToken token)
    {
        if (_capture != null) return _capture;
        var result = new XElement("xeRecords", new XAttribute("session", _name), new XAttribute("application", ApplicationName));
        try
        {
            if (_started)
            {
                using (var health = new SqlCommand("SELECT dropped_event_count,dropped_buffer_count FROM sys.dm_xe_sessions WHERE name=@name;", _oracle))
                {
                    health.Parameters.AddWithValue("@name", _name);
                    using var status = await health.ExecuteReaderAsync(token);
                    Assert.True(await status.ReadAsync(token));
                    result.SetAttributeValue("droppedEvents", Convert.ToInt64(status.GetValue(0)));
                    result.SetAttributeValue("droppedBuffers", Convert.ToInt64(status.GetValue(1)));
                    Assert.False(await status.ReadAsync(token));
                }
                await CatalogLookupCacheGenerationSqlTests.Execute(_oracle, $"ALTER EVENT SESSION [{_name}] ON SERVER STATE=STOP;", token);
                _started = false;
                using var cmd = new SqlCommand("SELECT file_name,file_offset,event_data FROM sys.fn_xe_file_target_read_file(@path,NULL,NULL,NULL);", _oracle) { CommandTimeout = 15 };
                cmd.Parameters.AddWithValue("@path", Target + "*.xel");
                using var reader = await cmd.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token))
                    result.Add(new XElement("record", new XAttribute("fileName", reader.GetString(0)),
                        new XAttribute("fileOffset", reader.GetInt64(1)), XElement.Parse(reader.GetString(2))));
            }
        }
        finally
        {
            await File.WriteAllTextAsync(Path.Combine(_directory, "writer-events.xml"), result.ToString(), CancellationToken.None);
        }
        _capture = result;
        return result;
    }

    internal async Task AssertWriterCommandsAsync(CancellationToken token)
    {
        var capture = await CaptureAsync(token);
        Assert.Equal("0", (string?)capture.Attribute("droppedEvents"));
        Assert.Equal("0", (string?)capture.Attribute("droppedBuffers"));
        var events = capture.Descendants("event").ToArray();
        Assert.NotEmpty(events);
        Assert.All(events, item => Assert.Equal(ApplicationName,
            item.Elements("action").Single(x => (string?)x.Attribute("name") == "client_app_name").Element("value")?.Value));
        var statements = events.SelectMany(x => x.Elements("data"))
            .Where(x => (string?)x.Attribute("name") is "statement" or "batch_text")
            .Select(x => (x.Element("value")?.Value ?? "").Replace("[", "").Replace("]", ""))
            .ToArray();
        var insert = new Regex(@"\bINSERT\s+(?:INTO\s+)?(?:dbo\.)?" + _table + @"\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var update = new Regex(@"\bUPDATE\b[\s\S]*\b" + _table + @"\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        Assert.Contains(statements, s => insert.IsMatch(s));
        Assert.True(statements.Count(s => update.IsMatch(s)) >= 2);
        Assert.DoesNotContain(statements, s => s.Contains("@@IDENTITY", StringComparison.OrdinalIgnoreCase));
        Assert.True(statements.Any(s => s.Contains("SCOPE_IDENTITY", StringComparison.OrdinalIgnoreCase)) ||
            statements.Any(s => insert.IsMatch(s) && Regex.IsMatch(s, @"\bOUTPUT\b[\s\S]*\bINTO\b", RegexOptions.IgnoreCase)));
    }

    public async ValueTask DisposeAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        try { if (_started) await CaptureAsync(deadline.Token); }
        finally
        {
            if (_created)
                await CatalogLookupCacheGenerationSqlTests.Execute(_oracle, $"DROP EVENT SESSION [{_name}] ON SERVER;", deadline.Token);
        }
    }
}
