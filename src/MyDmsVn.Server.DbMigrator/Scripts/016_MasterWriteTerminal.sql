CREATE TABLE dbo.MasterWriteTerminalAudit
(
    OperationId uniqueidentifier NOT NULL CONSTRAINT PK_MasterWriteTerminalAudit PRIMARY KEY,
    DeploymentEpoch uniqueidentifier NOT NULL,
    ActorUserId int NOT NULL,
    OperationKind varchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    RequestTargetId int NULL,
    PublicProof binary(32) NOT NULL,
    DecisionId uniqueidentifier NOT NULL CONSTRAINT UQ_MasterWriteTerminalAudit_DecisionId UNIQUE,
    CaseId varchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
    ReasonCode varchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL,
    EvidenceReference varchar(128) COLLATE Latin1_General_100_BIN2 NOT NULL,
    DecidedAtUtc datetime2(7) NOT NULL,
    OperatorLogin sysname NOT NULL,
    OperatorDatabaseUser sysname NOT NULL
);
GO
ALTER PROCEDURE dbo.CommitMasterWrite
    @operation uniqueidentifier, @epoch uniqueidentifier, @actor int,
    @kind varchar(64), @target int, @proof binary(32), @result int
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @lock nvarchar(255)=N'MyDmsVn.MasterWrite:'+LOWER(CONVERT(nvarchar(36),@operation));
    IF @@TRANCOUNT=0 OR ISNULL(APPLOCK_MODE(N'public',@lock,N'Transaction'),N'NoLock')<>N'Exclusive'
        THROW 51101, 'Master write requires the operation transaction lock.', 1;
    IF EXISTS(SELECT 1 FROM dbo.MasterWriteTerminalAudit WITH (UPDLOCK,HOLDLOCK) WHERE OperationId=@operation)
        THROW 51102, 'The master write was resolved terminally.', 1;
    INSERT dbo.MasterWriteJournal(OperationId,DeploymentEpoch,ActorUserId,OperationKind,RequestTargetId,PublicProof,ResultId,ExpiresAtUtc)
    VALUES(@operation,@epoch,@actor,@kind,@target,@proof,@result,DATEADD(day,7,SYSUTCDATETIME()));
END;
GO
CREATE PROCEDURE dbo.RecordMasterWriteNotExecuted
    @operation uniqueidentifier, @epoch uniqueidentifier, @actor int, @kind varchar(max),
    @target int, @proof varbinary(max), @decision uniqueidentifier, @case varchar(max),
    @reason varchar(max), @evidence varchar(max)
AS
BEGIN
    SET NOCOUNT ON;
    IF ISNULL(IS_ROLEMEMBER(N'MyDmsVnWebOperationOperatorRole'),0)<>1 OR @@TRANCOUNT=0
        THROW 51103, 'A separate operator identity and explicit transaction are required.', 1;
    IF @operation IS NULL OR @decision IS NULL OR @epoch IS NULL OR @actor IS NULL OR @actor<=0
        OR SUBSTRING(CONVERT(varchar(36),@operation),15,1)<>'4'
        OR SUBSTRING(LOWER(CONVERT(varchar(36),@operation)),20,1) NOT IN ('8','9','a','b')
        OR SUBSTRING(CONVERT(varchar(36),@decision),15,1)<>'4'
        OR SUBSTRING(LOWER(CONVERT(varchar(36),@decision)),20,1) NOT IN ('8','9','a','b')
        OR @kind IS NULL OR DATALENGTH(@kind)>64 OR DATALENGTH(@kind)<>DATALENGTH(RTRIM(@kind))
        OR @kind COLLATE Latin1_General_100_BIN2 NOT IN (
            'Catalog.products.Create', 'Catalog.products.Update', 'Catalog.products.SetActive', 'Catalog.warehouses.Create',
            'Catalog.warehouses.Update', 'Catalog.warehouses.SetActive', 'Catalog.employees.Create', 'Catalog.employees.Update',
            'Catalog.employees.SetActive', 'Catalog.customers.Create', 'Catalog.customers.Update', 'Catalog.customers.SetActive',
            'Security.User.Create', 'Security.User.Update', 'Security.User.SetActive', 'Security.User.SetPassword',
            'Security.User.SetMembership', 'Security.User.SetPermission', 'Security.User.Import', 'Security.Role.Create',
            'Security.Role.Update', 'Security.Role.SetActive', 'Security.Role.SetPermission', 'Security.Role.Import'
        )
        OR (@kind COLLATE Latin1_General_100_BIN2 LIKE '%.Create' AND @target IS NOT NULL)
        OR (@kind COLLATE Latin1_General_100_BIN2 NOT LIKE '%.Create' AND (@target IS NULL OR @target<=0))
        OR DATALENGTH(ISNULL(@proof,0x))<>32
        OR @case IS NULL OR DATALENGTH(@case) NOT BETWEEN 1 AND 128 OR DATALENGTH(@case)<>DATALENGTH(RTRIM(@case)) OR @case COLLATE Latin1_General_100_BIN2 LIKE '%[^A-Za-z0-9_-]%'
        OR @reason IS NULL OR DATALENGTH(@reason)>32 OR DATALENGTH(@reason)<>DATALENGTH(RTRIM(@reason)) OR @reason COLLATE Latin1_General_100_BIN2 NOT IN ('VerifiedRollback','VerifiedPreDispatchStop')
        OR @evidence IS NULL OR DATALENGTH(@evidence) NOT BETWEEN 1 AND 128 OR DATALENGTH(@evidence)<>DATALENGTH(RTRIM(@evidence)) OR @evidence COLLATE Latin1_General_100_BIN2 LIKE '%[^A-Za-z0-9._/-]%'
        THROW 51104, 'A complete operation identity and independent evidence reference are required.', 1;
    IF NOT EXISTS(SELECT 1 FROM dbo.WebDeploymentState WITH (READCOMMITTEDLOCK) WHERE Id=1 AND DeploymentEpoch=@epoch)
        THROW 51105, 'Deployment epoch mismatch.', 1;
    DECLARE @lock nvarchar(255)=N'MyDmsVn.MasterWrite:'+LOWER(CONVERT(nvarchar(36),@operation)), @lockResult int;
    EXEC @lockResult=sys.sp_getapplock @Resource=@lock,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000;
    IF @lockResult<0 THROW 51106, 'The operation lock is unavailable.', 1;
    IF EXISTS(SELECT 1 FROM dbo.MasterWriteJournal WITH (UPDLOCK,HOLDLOCK) WHERE OperationId=@operation)
      OR EXISTS(SELECT 1 FROM dbo.MasterWriteTerminalAudit WITH (UPDLOCK,HOLDLOCK) WHERE OperationId=@operation)
        THROW 51107, 'An operation disposition already exists.', 1;
    INSERT dbo.MasterWriteTerminalAudit(OperationId,DeploymentEpoch,ActorUserId,OperationKind,RequestTargetId,
        PublicProof,DecisionId,CaseId,ReasonCode,EvidenceReference,DecidedAtUtc,OperatorLogin,OperatorDatabaseUser)
    VALUES(@operation,@epoch,@actor,@kind,@target,@proof,@decision,@case,@reason,@evidence,SYSUTCDATETIME(),ORIGINAL_LOGIN(),USER_NAME());
END;
GO
CREATE PROCEDURE dbo.InspectMasterWriteResolution
    @operation uniqueidentifier, @epoch uniqueidentifier, @actor int, @kind varchar(max),
    @target int, @proof varbinary(max)
AS
BEGIN
    SET NOCOUNT ON;
    IF ISNULL(IS_ROLEMEMBER(N'MyDmsVnWebOperationOperatorRole'),0)<>1 OR @@TRANCOUNT=0
        THROW 51103, 'A separate operator identity and explicit transaction are required.', 1;
    IF NOT EXISTS(SELECT 1 FROM dbo.WebDeploymentState WITH (READCOMMITTEDLOCK) WHERE Id=1 AND DeploymentEpoch=@epoch)
        THROW 51105, 'Deployment epoch mismatch.', 1;
    DECLARE @lock nvarchar(255)=N'MyDmsVn.MasterWrite:'+LOWER(CONVERT(nvarchar(36),@operation)), @lockResult int;
    EXEC @lockResult=sys.sp_getapplock @Resource=@lock,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=10000;
    IF @lockResult<0 THROW 51106, 'The operation lock is unavailable.', 1;

    SELECT 'NOT_EXECUTED' AS State,DecisionId,CaseId,ReasonCode,EvidenceReference,DecidedAtUtc
    FROM dbo.MasterWriteTerminalAudit WITH (READCOMMITTEDLOCK)
    WHERE OperationId=@operation AND DeploymentEpoch=@epoch AND ActorUserId=@actor
      AND OperationKind=@kind AND DATALENGTH(OperationKind)=DATALENGTH(@kind) AND (RequestTargetId=@target OR RequestTargetId IS NULL AND @target IS NULL)
      AND PublicProof=@proof AND DATALENGTH(@proof)=32;
    IF @@ROWCOUNT<>0 RETURN;
    SELECT CASE WHEN EXISTS (
        SELECT 1 FROM dbo.MasterWriteJournal WITH (READCOMMITTEDLOCK) WHERE OperationId=@operation AND DeploymentEpoch=@epoch AND ActorUserId=@actor
          AND OperationKind=@kind AND DATALENGTH(OperationKind)=DATALENGTH(@kind) AND (RequestTargetId=@target OR RequestTargetId IS NULL AND @target IS NULL)
          AND PublicProof=@proof AND DATALENGTH(@proof)=32
    ) THEN 'COMMITTED' ELSE 'INDETERMINATE' END AS State;
END;
GO
GRANT EXECUTE ON OBJECT::dbo.RecordMasterWriteNotExecuted TO MyDmsVnWebOperationOperatorRole;
GRANT EXECUTE ON OBJECT::dbo.InspectMasterWriteResolution TO MyDmsVnWebOperationOperatorRole;
IF DATABASE_PRINCIPAL_ID(N'MyDmsVnWebRuntimeRole') IS NOT NULL
BEGIN
    DENY EXECUTE ON OBJECT::dbo.RecordMasterWriteNotExecuted TO MyDmsVnWebRuntimeRole;
    DENY EXECUTE ON OBJECT::dbo.InspectMasterWriteResolution TO MyDmsVnWebRuntimeRole;
END;
IF DATABASE_PRINCIPAL_ID(N'MyDmsVnDesktopApiRuntimeRole') IS NOT NULL
    GRANT SELECT ON OBJECT::dbo.MasterWriteTerminalAudit TO MyDmsVnDesktopApiRuntimeRole;
