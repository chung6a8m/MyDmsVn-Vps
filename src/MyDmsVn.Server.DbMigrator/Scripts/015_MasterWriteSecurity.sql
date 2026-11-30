CREATE TABLE dbo.MasterWriteSecurityResult
(
    OperationId uniqueidentifier NOT NULL CONSTRAINT PK_MasterWriteSecurityResult PRIMARY KEY
        CONSTRAINT FK_MasterWriteSecurityResult_Operation REFERENCES dbo.MasterWriteJournal(OperationId),
    IntentDigest binary(32) NOT NULL,
    AssignmentRevision bigint NOT NULL,
    RelatedRevision bigint NULL,
    Changed bit NOT NULL,
    AddedCount int NULL,
    CONSTRAINT CK_MasterWriteSecurityResult_Revision CHECK
        (AssignmentRevision>=0 AND (RelatedRevision IS NULL OR RelatedRevision>=0) AND (AddedCount IS NULL OR AddedCount>=0))
);
GO
CREATE PROCEDURE dbo.CommitMasterWriteSecurity
    @operation uniqueidentifier, @epoch uniqueidentifier, @actor int,
    @kind varchar(64), @target int, @proof binary(32), @result int,
    @digest binary(32), @revision bigint, @relatedRevision bigint, @changed bit, @addedCount int
AS
BEGIN
    SET NOCOUNT ON;
    EXEC dbo.CommitMasterWrite @operation,@epoch,@actor,@kind,@target,@proof,@result;
    INSERT dbo.MasterWriteSecurityResult(OperationId,IntentDigest,AssignmentRevision,RelatedRevision,Changed,AddedCount)
    VALUES(@operation,@digest,@revision,@relatedRevision,@changed,@addedCount);
END;
GO
IF DATABASE_PRINCIPAL_ID(N'MyDmsVnDesktopApiRuntimeRole') IS NOT NULL
BEGIN
    GRANT SELECT ON OBJECT::dbo.MasterWriteSecurityResult TO MyDmsVnDesktopApiRuntimeRole;
    GRANT EXECUTE ON OBJECT::dbo.CommitMasterWriteSecurity TO MyDmsVnDesktopApiRuntimeRole;
END;
