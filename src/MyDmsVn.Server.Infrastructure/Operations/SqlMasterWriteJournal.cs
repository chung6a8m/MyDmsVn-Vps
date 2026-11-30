using System;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MyDmsVn.Server.Application.Identity;
using MyDmsVn.Server.Application.Operations;
using MyDmsVn.Server.Application.Security;
using MyDmsVn.Server.Infrastructure.Persistence;

namespace MyDmsVn.Server.Infrastructure.Operations;

public sealed class SqlMasterWriteJournal(
    ISqlExecutionContext context, ICurrentUserAccessor current, IPermissionRegistry registry,
    SuperuserIdentityPolicy? superuser = null) : IMasterWriteJournal
{
    private MasterWriteIntent? _admitted;
    private int _actor;

    public async Task<bool> IsAvailableAsync(CancellationToken token)
    {
        using var command = SqlRead.Command(context.Connection, context.Transaction,
            "SELECT OBJECT_ID(N'dbo.CommitMasterWrite',N'P');");
        return await command.ExecuteScalarAsync(token).ConfigureAwait(false) is int;
    }

    public async Task AdmitAsync(MasterWriteIntent intent, int actor, CancellationToken token)
    {
        if (_admitted != null) throw new InvalidOperationException("One journal intent per transaction is required.");
        var identity = intent.Identity;
        if (!await IsAvailableAsync(token).ConfigureAwait(false))
            throw new WebOperationException("Operation.Unavailable");
        await FenceAndAuthorizeSessionAsync(identity.OperationId, identity.Epoch, actor, intent.SessionId, token).ConfigureAwait(false);
        await AuthorizeAsync(actor, identity.Kind, token).ConfigureAwait(false);
        var row = await FindAsync(identity.OperationId, token).ConfigureAwait(false);
        if (row != null)
        {
            if (row.Actor != actor || row.Epoch != identity.Epoch || row.Kind != identity.Kind ||
                row.Target != identity.TargetId || !row.Proof.SequenceEqual(identity.Proof))
                throw new WebOperationException("Idempotency.KeyConflict");
            // The recovery endpoint is the only way to read retained outcomes.
            throw new WebOperationException(row.Expired ? "Operation.ResultExpired" : "Idempotency.KeyConflict");
        }
        _admitted = intent;
        _actor = actor;
    }

    public async Task CompleteAsync(MasterWriteIntent intent, int actor, int resultId, CancellationToken token)
    {
        if (!ReferenceEquals(_admitted, intent) || _actor != actor || resultId <= 0 ||
            (intent.Identity.TargetId is int target && target != resultId))
            throw new WebOperationException("Operation.ResultUnavailable");
        var identity = intent.Identity;
        using var command = SqlRead.Command(context.Connection, context.Transaction,
            "EXEC dbo.CommitMasterWrite @operation,@epoch,@actor,@kind,@target,@proof,@result;",
            SqlRead.P("@operation", SqlDbType.UniqueIdentifier, identity.OperationId),
            SqlRead.P("@epoch", SqlDbType.UniqueIdentifier, identity.Epoch),
            SqlRead.P("@actor", SqlDbType.Int, actor),
            SqlRead.Text("@kind", identity.Kind),
            SqlRead.P("@target", SqlDbType.Int, (object?)identity.TargetId ?? DBNull.Value),
            SqlRead.P("@proof", SqlDbType.Binary, identity.Proof),
            SqlRead.P("@result", SqlDbType.Int, resultId));
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        _admitted = null;
    }

    public async Task<MasterWriteResult> ReadAsync(Guid operationId, Guid epoch, byte[] proof, int actor, Guid session, CancellationToken token)
    {
        await FenceAndAuthorizeSessionAsync(operationId, epoch, actor, session, token).ConfigureAwait(false);
        var row = await FindAsync(operationId, token).ConfigureAwait(false);
        if (row == null || row.Actor != actor || row.Epoch != epoch || !row.Proof.SequenceEqual(proof))
            throw new WebOperationException("Operation.NotObserved");
        await AuthorizeAsync(actor, row.Kind, token).ConfigureAwait(false);
        if (row.Expired) throw new WebOperationException("Operation.ResultExpired");
        return new MasterWriteResult(row.Kind, row.Target, row.ResultId);
    }

    private async Task FenceAndAuthorizeSessionAsync(Guid id, Guid epoch, int actor, Guid session, CancellationToken token)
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
        await SqlWebOperationJournal.AuthorizeSessionAsync(context, actor, session, token).ConfigureAwait(false);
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
