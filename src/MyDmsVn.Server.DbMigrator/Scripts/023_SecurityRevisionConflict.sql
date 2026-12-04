CREATE PROCEDURE dbo.RecordSecurityRevisionConflict
    @operation uniqueidentifier, @epoch uniqueidentifier, @actor int,
    @kind varchar(max), @target int, @proof varbinary(max),
    @expected bigint, @related int, @relatedExpected bigint, @session uniqueidentifier, @decision uniqueidentifier
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    DECLARE @lock nvarchar(255)=N'MyDmsVn.MasterWrite:'+LOWER(CONVERT(nvarchar(36),@operation));
    IF XACT_STATE()<>1 OR ISNULL(APPLOCK_MODE(N'public',@lock,N'Transaction'),N'NoLock')<>N'Exclusive'
        THROW 51131, 'Security conflict requires the operation transaction lock.', 1;
    IF @operation IS NULL OR @epoch IS NULL OR @actor IS NULL OR @actor<=0
        OR @target IS NULL OR @target<=0 OR @decision IS NULL
        OR SUBSTRING(CONVERT(varchar(36),@operation),15,1)<>'4'
        OR SUBSTRING(LOWER(CONVERT(varchar(36),@operation)),20,1) NOT IN ('8','9','a','b')
        OR SUBSTRING(CONVERT(varchar(36),@decision),15,1)<>'4'
        OR SUBSTRING(LOWER(CONVERT(varchar(36),@decision)),20,1) NOT IN ('8','9','a','b')
        OR @kind IS NULL OR DATALENGTH(@kind)>64 OR DATALENGTH(@kind)<>DATALENGTH(RTRIM(@kind))
        OR @kind COLLATE Latin1_General_100_BIN2 NOT IN (
            'Security.User.Update','Security.User.SetActive','Security.User.SetPassword',
            'Security.User.SetMembership','Security.User.SetPermission','Security.User.Import',
            'Security.Role.Update','Security.Role.SetActive','Security.Role.SetPermission','Security.Role.Import')
        OR DATALENGTH(ISNULL(@proof,0x))<>32 OR @expected IS NULL OR @expected<0 OR @session IS NULL
        OR (@kind='Security.User.SetMembership' AND (@related IS NULL OR @related<=0 OR @relatedExpected IS NULL OR @relatedExpected<0))
        OR (@kind<>'Security.User.SetMembership' AND (@related IS NOT NULL OR @relatedExpected IS NOT NULL))
        THROW 51132, 'Invalid Security conflict identity.', 1;
    IF NOT EXISTS(SELECT 1 FROM dbo.WebDeploymentState WITH (HOLDLOCK) WHERE Id=1 AND DeploymentEpoch=@epoch)
        THROW 51133, 'Deployment epoch mismatch.', 1;
    IF EXISTS(SELECT 1 FROM dbo.MasterWriteJournal WITH (UPDLOCK,HOLDLOCK) WHERE OperationId=@operation)
        OR EXISTS(SELECT 1 FROM dbo.MasterWriteTerminalAudit WITH (UPDLOCK,HOLDLOCK) WHERE OperationId=@operation)
        THROW 51134, 'An operation disposition already exists.', 1;

    DECLARE @username nvarchar(100), @permission nvarchar(100), @direct bit;
    SELECT @username=NormalizedUsername FROM dbo.Users WITH (UPDLOCK,HOLDLOCK) WHERE UserId=@actor AND IsActive=1;
    IF @username IS NULL OR NOT EXISTS(SELECT 1 FROM dbo.WebAuthSessions WITH (HOLDLOCK)
        WHERE SessionId=@session AND UserId=@actor AND RevokedAtUtc IS NULL
          AND AbsoluteExpiresAtUtc>SYSUTCDATETIME() AND IdleExpiresAtUtc>SYSUTCDATETIME())
        THROW 51135, 'Inactive Security actor or session.', 1;
    SET @permission=CASE WHEN @kind LIKE 'Security.User.%' THEN N'Security.Users.Manage' ELSE N'Security.Roles.Manage' END;
    IF NOT EXISTS(SELECT 1 FROM dbo.SystemSecuritySettings WITH (HOLDLOCK)
        WHERE Id=1 AND SuperuserUserId=@actor AND BoundNormalizedUsername=@username COLLATE Latin1_General_100_BIN2)
    BEGIN
        SELECT @direct=Granted FROM dbo.UserPermissions WITH (HOLDLOCK)
            WHERE UserId=@actor AND PermissionKey=@permission COLLATE Latin1_General_100_BIN2;
        IF @direct=0 OR (@direct IS NULL AND NOT EXISTS(
            SELECT 1 FROM dbo.UserRoles m WITH (HOLDLOCK)
            JOIN dbo.Roles r WITH (HOLDLOCK) ON r.RoleId=m.RoleId AND r.IsActive=1
            JOIN dbo.RolePermissions p WITH (HOLDLOCK) ON p.RoleId=r.RoleId
            WHERE m.UserId=@actor AND p.PermissionKey=@permission COLLATE Latin1_General_100_BIN2))
            THROW 51135, 'Unauthorized Security actor.', 1;
    END;

    DECLARE @observed bigint, @relatedObserved bigint;
    IF @kind LIKE 'Security.User.%'
        SELECT @observed=AssignmentRevision FROM dbo.Users WITH (UPDLOCK,HOLDLOCK) WHERE UserId=@target;
    ELSE
        SELECT @observed=AssignmentRevision FROM dbo.Roles WITH (UPDLOCK,HOLDLOCK) WHERE RoleId=@target;
    IF @related IS NOT NULL
        SELECT @relatedObserved=AssignmentRevision FROM dbo.Roles WITH (UPDLOCK,HOLDLOCK) WHERE RoleId=@related;
    IF @observed IS NULL OR (@related IS NOT NULL AND @relatedObserved IS NULL)
        OR (@observed=@expected AND (@related IS NULL OR @relatedObserved=@relatedExpected))
        THROW 51136, 'A stale Security assignment revision was not established.', 1;

    INSERT dbo.MasterWriteTerminalAudit(OperationId,DeploymentEpoch,ActorUserId,OperationKind,RequestTargetId,
        PublicProof,DecisionId,CaseId,ReasonCode,EvidenceReference,DecidedAtUtc,OperatorLogin,OperatorDatabaseUser)
    VALUES(@operation,@epoch,@actor,@kind,@target,@proof,@decision,
        'security-conflict-'+LOWER(CONVERT(varchar(36),@operation)),
        'Security.RevisionConflict','security-revision-v1',SYSUTCDATETIME(),ORIGINAL_LOGIN(),USER_NAME());
END;
GO
IF DATABASE_PRINCIPAL_ID(N'MyDmsVnDesktopApiRuntimeRole') IS NOT NULL
    GRANT EXECUTE ON OBJECT::dbo.RecordSecurityRevisionConflict TO MyDmsVnDesktopApiRuntimeRole;
