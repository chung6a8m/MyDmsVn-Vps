using System;
using System.Data;
using System.Linq;
using Microsoft.Data.SqlClient;
using MyDmsVn.Contracts;
using System.Threading;
using System.Threading.Tasks;
using MyDmsVn.Server.Application.Identity;
using MyDmsVn.Server.Application.Operations;
using MyDmsVn.Server.Application.Security;
using MyDmsVn.Server.Infrastructure.Persistence;

namespace MyDmsVn.Server.Infrastructure.Operations;

public sealed class SqlMasterWriteJournal(
    ISqlExecutionContext context, ICurrentUserAccessor current, IPermissionRegistry registry,
    SuperuserIdentityPolicy? superuser = null) : IMasterWriteJournal, ICatalogConflictJournal, ISecurityConflictJournal
{
    private MasterWriteIntent? _admitted;
    private int _actor;
    private byte[]? _intentDigest;

    public async Task<bool> IsAvailableAsync(CancellationToken token)
    {
        using var command = SqlRead.Command(context.Connection, context.Transaction,
            "SELECT OBJECT_ID(N'dbo.CommitMasterWrite',N'P');");
        return await command.ExecuteScalarAsync(token).ConfigureAwait(false) is int;
    }

    public async Task<bool> IsSecurityAvailableAsync(CancellationToken token)
    {
        using var command = SqlRead.Command(context.Connection, context.Transaction,
            "SELECT OBJECT_ID(N'dbo.CommitMasterWriteSecurity',N'P');");
        return await command.ExecuteScalarAsync(token).ConfigureAwait(false) is int;
    }

    public async Task<bool> IsTerminalAvailableAsync(CancellationToken token)
    {
        using var command = SqlRead.Command(context.Connection, context.Transaction,
            "SELECT OBJECT_ID(N'dbo.MasterWriteTerminalAudit',N'U');");
        return await command.ExecuteScalarAsync(token).ConfigureAwait(false) is int;
    }

    public async Task AdmitAsync(MasterWriteIntent intent, int actor, CancellationToken token)
    {
        if (_admitted != null) throw new InvalidOperationException("One journal intent per transaction is required.");
        var identity = intent.Identity;
        if (!await IsAvailableAsync(token).ConfigureAwait(false))
            throw new WebOperationException("Operation.Unavailable");
        var secure = SecurityWriteProtocol.Scope(identity.Kind) != null;
        await FenceAndAuthorizeSessionAsync(identity.OperationId, identity.Epoch, actor, intent.SessionId, token, secure).ConfigureAwait(false);
        // Security's stored procedures recheck grants in this same transaction.
        // Leave the grant lock order to them, especially when editing a granting role.
        if (!secure) await AuthorizeAsync(actor, identity.Kind, token).ConfigureAwait(false);
        if (secure)
        {
            if (!await IsSecurityAvailableAsync(token).ConfigureAwait(false))
                throw new WebOperationException("Operation.Unavailable");
            _intentDigest = intent.ServerDigest is { Length: 32 } digest ? digest :
                throw new WebOperationException("Operation.Unavailable");
        }
        if (await IsTerminalAvailableAsync(token).ConfigureAwait(false))
        {
            using var terminal = SqlRead.Command(context.Connection, context.Transaction,
                "SELECT OperationId FROM dbo.MasterWriteTerminalAudit WHERE OperationId=@operation;",
                SqlRead.P("@operation", SqlDbType.UniqueIdentifier, identity.OperationId));
            if (await terminal.ExecuteScalarAsync(token).ConfigureAwait(false) is Guid)
                throw new WebOperationException("Idempotency.KeyConflict");
        }
        var row = await FindAsync(identity.OperationId, token).ConfigureAwait(false);
        if (row != null)
        {
            if (row.Actor != actor || row.Epoch != identity.Epoch || row.Kind != identity.Kind ||
                row.Target != identity.TargetId || !row.Proof.SequenceEqual(identity.Proof))
                throw new WebOperationException("Idempotency.KeyConflict");
            if (secure)
            {
                using var command = SqlRead.Command(context.Connection, context.Transaction,
                    "SELECT IntentDigest FROM dbo.MasterWriteSecurityResult WHERE OperationId=@operation;",
                    SqlRead.P("@operation", SqlDbType.UniqueIdentifier, identity.OperationId));
                var digest = await command.ExecuteScalarAsync(token).ConfigureAwait(false) as byte[];
                if (digest == null || !SameDigest(digest, _intentDigest!))
                    throw new WebOperationException("Idempotency.KeyConflict");
                // Use the same response as a collision to avoid reporting a secret match.
                throw new WebOperationException("Idempotency.KeyConflict");
            }
            // The recovery endpoint is the only way to read retained outcomes.
            throw new WebOperationException(row.Expired ? "Operation.ResultExpired" : "Idempotency.KeyConflict");
        }
        _admitted = intent;
        _actor = actor;
    }

    public async Task CompleteAsync(MasterWriteIntent intent, int actor, int resultId, CancellationToken token)
    {
        if (_intentDigest != null) throw new WebOperationException("Operation.ResultUnavailable");
        using var command = SqlRead.Command(context.Connection, context.Transaction,
            "EXEC dbo.CommitMasterWrite @operation,@epoch,@actor,@kind,@target,@proof,@result;",
            CompletionParameters(intent, actor, resultId));
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        _admitted = null;
    }

    public async Task<bool> TryCompleteCatalogConflictAsync(MasterWriteIntent intent, int actor, byte[] expected, CancellationToken token)
    {
        if (_intentDigest != null || !CatalogRowVersion.IsVersionedMutation(intent.Identity.Kind) ||
            intent.Identity.TargetId is not int target || target <= 0 || expected.Length != 8)
            throw new WebOperationException("Operation.ResultUnavailable");
        // CompletionParameters enforces the exact admitted in-memory intent/actor.
        var identity = CompletionParameters(intent, actor, target).Where(p => p.ParameterName != "@result");
        using (var available = SqlRead.Command(context.Connection, context.Transaction,
            "SELECT OBJECT_ID(N'dbo.RecordCatalogVersionConflict',N'P');"))
            if (await available.ExecuteScalarAsync(token).ConfigureAwait(false) is not int)
                return false; // historical schema17 test/runtime boundary
        var parameters = identity.Concat(new[]
        {
            SqlRead.P("@expected", SqlDbType.VarBinary, expected),
            SqlRead.P("@decision", SqlDbType.UniqueIdentifier, Guid.NewGuid())
        }).ToArray();
        using var command = SqlRead.Command(context.Connection, context.Transaction,
            "EXEC dbo.RecordCatalogVersionConflict @operation,@epoch,@actor,@kind,@target,@proof,@expected,@decision;",
            parameters);
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        _admitted = null;
        return true;
    }

    public async Task<bool> TryRecordConflictAsync(MasterWriteIntent intent, int actor, long expected,
        int? related, long? relatedExpected, CancellationToken token)
    {
        using (var available = SqlRead.Command(context.Connection, context.Transaction,
            "SELECT OBJECT_ID(N'dbo.RecordSecurityRevisionConflict',N'P');"))
            if (await available.ExecuteScalarAsync(token).ConfigureAwait(false) is not int) return false;
        await AdmitAsync(intent, actor, token).ConfigureAwait(false);
        await AuthorizeAsync(actor, intent.Identity.Kind, token).ConfigureAwait(false);
        var parameters = CompletionParameters(intent, actor, intent.Identity.TargetId!.Value)
            .Where(p => p.ParameterName != "@result").Concat(new[]
            {
                SqlRead.P("@expected", SqlDbType.BigInt, expected),
                SqlRead.P("@related", SqlDbType.Int, related),
                SqlRead.P("@relatedExpected", SqlDbType.BigInt, relatedExpected),
                SqlRead.P("@session", SqlDbType.UniqueIdentifier, intent.SessionId),
                SqlRead.P("@decision", SqlDbType.UniqueIdentifier, Guid.NewGuid())
            }).ToArray();
        using var command = SqlRead.Command(context.Connection, context.Transaction,
            "EXEC dbo.RecordSecurityRevisionConflict @operation,@epoch,@actor,@kind,@target,@proof,@expected,@related,@relatedExpected,@session,@decision;", parameters);
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        return true;
    }

    public async Task CompleteSecurityAsync(MasterWriteIntent intent, int actor, int resultId, MasterWriteSecurityResult result, CancellationToken token)
    {
        if (_intentDigest == null) throw new WebOperationException("Operation.ResultUnavailable");
        var parameters = CompletionParameters(intent, actor, resultId).Concat(new[]
        {
            SqlRead.P("@digest", SqlDbType.Binary, _intentDigest),
            SqlRead.P("@revision", SqlDbType.BigInt, result.Revision),
            SqlRead.P("@relatedRevision", SqlDbType.BigInt, result.RelatedRevision),
            SqlRead.P("@changed", SqlDbType.Bit, result.Changed),
            SqlRead.P("@addedCount", SqlDbType.Int, result.AddedCount)
        }).ToArray();
        using var command = SqlRead.Command(context.Connection, context.Transaction,
            "EXEC dbo.CommitMasterWriteSecurity @operation,@epoch,@actor,@kind,@target,@proof,@result,@digest,@revision,@relatedRevision,@changed,@addedCount;",
            parameters);
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        _admitted = null;
        _intentDigest = null;
    }

    private SqlParameter[] CompletionParameters(MasterWriteIntent intent, int actor, int resultId)
    {
        if (!ReferenceEquals(_admitted, intent) || _actor != actor || resultId <= 0 ||
            (intent.Identity.TargetId is int target && target != resultId))
            throw new WebOperationException("Operation.ResultUnavailable");
        var identity = intent.Identity;
        return new[]
        {
            SqlRead.P("@operation", SqlDbType.UniqueIdentifier, identity.OperationId),
            SqlRead.P("@epoch", SqlDbType.UniqueIdentifier, identity.Epoch),
            SqlRead.P("@actor", SqlDbType.Int, actor),
            SqlRead.Text("@kind", identity.Kind),
            SqlRead.P("@target", SqlDbType.Int, (object?)identity.TargetId ?? DBNull.Value),
            SqlRead.P("@proof", SqlDbType.Binary, identity.Proof),
            SqlRead.P("@result", SqlDbType.Int, resultId)
        };
    }

    private static bool SameDigest(byte[] left, byte[] right)
    {
        if (left.Length != 32 || right.Length != 32) return false;
        var difference = 0;
        for (var i = 0; i < 32; i++) difference |= left[i] ^ right[i];
        return difference == 0;
    }

    public async Task<MasterWriteResult> ReadAsync(Guid operationId, Guid epoch, byte[] proof, int actor, Guid session, CancellationToken token)
    {
        await FenceAndAuthorizeSessionAsync(operationId, epoch, actor, session, token).ConfigureAwait(false);
        var row = await FindAsync(operationId, token).ConfigureAwait(false);
        if (row == null) return await ReadTerminalAsync(operationId, epoch, actor, proof, token).ConfigureAwait(false);
        if (row.Actor != actor || row.Epoch != epoch || !row.Proof.SequenceEqual(proof))
            throw new WebOperationException("Operation.NotObserved");
        await AuthorizeAsync(actor, row.Kind, token).ConfigureAwait(false);
        if (row.Expired) throw new WebOperationException("Operation.ResultExpired");
        var security = SecurityWriteProtocol.Scope(row.Kind) == null ? null :
            await ReadSecurityResultAsync(operationId, token).ConfigureAwait(false);
        return new MasterWriteResult(row.Kind, row.Target, row.ResultId, security);
    }

    private async Task<MasterWriteResult> ReadTerminalAsync(Guid id, Guid epoch, int actor, byte[] proof, CancellationToken token)
    {
        if (!await IsTerminalAvailableAsync(token).ConfigureAwait(false))
            throw new WebOperationException("Operation.NotObserved");
        using var command = SqlRead.Command(context.Connection, context.Transaction, @"
SELECT OperationKind, RequestTargetId, DecisionId, CaseId, DecidedAtUtc, ReasonCode
FROM dbo.MasterWriteTerminalAudit
WHERE OperationId=@operation AND DeploymentEpoch=@epoch AND ActorUserId=@actor AND PublicProof=@proof;",
            SqlRead.P("@operation", SqlDbType.UniqueIdentifier, id),
            SqlRead.P("@epoch", SqlDbType.UniqueIdentifier, epoch),
            SqlRead.P("@actor", SqlDbType.Int, actor),
            SqlRead.P("@proof", SqlDbType.Binary, proof));
        var result = await SqlRead.SingleOrDefaultAsync(command, r => new MasterWriteResult(r.GetString(0),
            r.IsDBNull(1) ? (int?)null : r.GetInt32(1), null, terminal: new WebOperationTerminalDecision(
                r.GetGuid(2), r.GetString(3), DateTime.SpecifyKind(r.GetDateTime(4), DateTimeKind.Utc)),
                catalogConflict: r.GetString(5) == CatalogRowVersion.TerminalReason &&
                    CatalogRowVersion.IsVersionedMutation(r.GetString(0)) && !r.IsDBNull(1) &&
                    r.GetString(3) == "rv-conflict-" + id.ToString("D"),
                securityConflict: r.GetString(5) == SecurityWriteProtocol.ConflictCode &&
                    SecurityWriteProtocol.IsVersionedMutation(r.GetString(0)) && !r.IsDBNull(1) &&
                    r.GetString(3) == SecurityWriteProtocol.ConflictCasePrefix + id.ToString("D")),
            token).ConfigureAwait(false);
        if (result == null) throw new WebOperationException("Operation.NotObserved");
        await AuthorizeAsync(actor, result.Kind, token).ConfigureAwait(false);
        return result;
    }

    private async Task<MasterWriteSecurityResult> ReadSecurityResultAsync(Guid id, CancellationToken token)
    {
        using var command = SqlRead.Command(context.Connection, context.Transaction, @"
SELECT AssignmentRevision,RelatedRevision,Changed,AddedCount FROM dbo.MasterWriteSecurityResult WHERE OperationId=@operation;",
            SqlRead.P("@operation", SqlDbType.UniqueIdentifier, id));
        return await SqlRead.SingleOrDefaultAsync(command, r => new MasterWriteSecurityResult(r.GetInt64(0),
            r.IsDBNull(1) ? (long?)null : r.GetInt64(1), r.GetBoolean(2), r.IsDBNull(3) ? (int?)null : r.GetInt32(3)),
            token).ConfigureAwait(false) ?? throw new WebOperationException("Operation.ResultUnavailable");
    }

    private async Task FenceAndAuthorizeSessionAsync(Guid id, Guid epoch, int actor, Guid session, CancellationToken token, bool lockSecurityWriter = false)
    {
        SqlWebOperationJournal.RequireCurrentActor(current, actor);
        if (context.Transaction == null)
            throw new InvalidOperationException("Master write journal requires an explicit transaction.");
        using (var command = SqlRead.Command(context.Connection, context.Transaction,
            "SELECT DeploymentEpoch FROM dbo.WebDeploymentState WITH (HOLDLOCK) WHERE Id=1;"))
            if (!Equals(await command.ExecuteScalarAsync(token).ConfigureAwait(false), epoch))
                throw new WebOperationException("Deployment.EpochMismatch");
        using (var command = SqlRead.Command(context.Connection, context.Transaction,
            "DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource=@key,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000; SELECT @r;",
            SqlRead.Text("@key", "MyDmsVn.MasterWrite:" + id.ToString("D"))))
            if (Convert.ToInt32(await command.ExecuteScalarAsync(token).ConfigureAwait(false)) < 0)
                throw new WebOperationException("Operation.Unavailable");
        await SqlWebOperationJournal.AuthorizeSessionAsync(context, actor, session, token, lockSecurityWriter).ConfigureAwait(false);
    }

    private Task AuthorizeAsync(int actor, string kind, CancellationToken token) =>
        SqlWebOperationJournal.AuthorizePermissionAsync(context, current, registry, superuser,
            actor, MasterWriteJournal.Permission(kind), token);

    private async Task<Row?> FindAsync(Guid id, CancellationToken token)
    {
        using var command = SqlRead.Command(context.Connection, context.Transaction, @"
SELECT ActorUserId,DeploymentEpoch,OperationKind,RequestTargetId,PublicProof,ResultId,
       CAST(CASE WHEN ExpiresAtUtc<=SYSUTCDATETIME() THEN 1 ELSE 0 END AS bit)
FROM dbo.MasterWriteJournal WHERE OperationId=@operation;",
            SqlRead.P("@operation", SqlDbType.UniqueIdentifier, id));
        return await SqlRead.SingleOrDefaultAsync(command, r => new Row(r.GetInt32(0), r.GetGuid(1), r.GetString(2),
            r.IsDBNull(3) ? (int?)null : r.GetInt32(3), (byte[])r[4], r.GetInt32(5), r.GetBoolean(6)), token).ConfigureAwait(false);
    }

    private sealed class Row(int actor, Guid epoch, string kind, int? target, byte[] proof, int resultId, bool expired)
    {
        public int Actor { get; } = actor;
        public Guid Epoch { get; } = epoch;
        public string Kind { get; } = kind;
        public int? Target { get; } = target;
        public byte[] Proof { get; } = proof;
        public int ResultId { get; } = resultId;
        public bool Expired { get; } = expired;
    }
}
