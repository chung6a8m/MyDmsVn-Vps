CREATE TABLE dbo.MasterWriteJournal
(
    OperationId uniqueidentifier NOT NULL CONSTRAINT PK_MasterWriteJournal PRIMARY KEY,
    DeploymentEpoch uniqueidentifier NOT NULL,
    ActorUserId int NOT NULL,
    OperationKind varchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
    RequestTargetId int NULL,
    PublicProof binary(32) NOT NULL,
    ResultId int NOT NULL,
    ExpiresAtUtc datetime2(7) NOT NULL,
    CONSTRAINT CK_MasterWriteJournal_Identity CHECK
        (ActorUserId>0 AND ResultId>0 AND (RequestTargetId IS NULL OR RequestTargetId=ResultId))
);
GO
CREATE PROCEDURE dbo.CommitMasterWrite
    @operation uniqueidentifier, @epoch uniqueidentifier, @actor int,
    @kind varchar(64), @target int, @proof binary(32), @result int
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @lock nvarchar(255)=N'MyDmsVn.MasterWrite:'+LOWER(CONVERT(nvarchar(36),@operation));
    IF @@TRANCOUNT=0 OR APPLOCK_MODE(N'public',@lock,N'Transaction')<>N'Exclusive'
        THROW 51101, 'Master write requires the operation transaction lock.', 1;
    INSERT dbo.MasterWriteJournal(OperationId,DeploymentEpoch,ActorUserId,OperationKind,RequestTargetId,PublicProof,ResultId,ExpiresAtUtc)
    VALUES(@operation,@epoch,@actor,@kind,@target,@proof,@result,DATEADD(day,7,SYSUTCDATETIME()));
END;
GO
IF DATABASE_PRINCIPAL_ID(N'MyDmsVnDesktopApiRuntimeRole') IS NOT NULL
BEGIN
    GRANT SELECT ON OBJECT::dbo.MasterWriteJournal TO MyDmsVnDesktopApiRuntimeRole;
    GRANT EXECUTE ON OBJECT::dbo.CommitMasterWrite TO MyDmsVnDesktopApiRuntimeRole;
END;
