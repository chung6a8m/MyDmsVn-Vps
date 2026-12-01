CREATE PROCEDURE dbo.RecordCatalogVersionConflict
    @operation uniqueidentifier, @epoch uniqueidentifier, @actor int,
    @kind varchar(max), @target int, @proof varbinary(max),
    @expected varbinary(max), @decision uniqueidentifier
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    -- Only the already admitted operation transaction can record this narrow
    -- negative outcome. No operator-role or direct audit-table DML is granted.
    DECLARE @lock nvarchar(255)=N'MyDmsVn.MasterWrite:'+LOWER(CONVERT(nvarchar(36),@operation));
    IF XACT_STATE()<>1 OR ISNULL(APPLOCK_MODE(N'public',@lock,N'Transaction'),N'NoLock')<>N'Exclusive'
        THROW 51121, 'Catalog conflict requires the admitted operation transaction.', 1;
    IF @operation IS NULL OR @epoch IS NULL OR @actor IS NULL OR @actor<=0
        OR @target IS NULL OR @target<=0 OR @decision IS NULL
        OR SUBSTRING(CONVERT(varchar(36),@operation),15,1)<>'4'
        OR SUBSTRING(LOWER(CONVERT(varchar(36),@operation)),20,1) NOT IN ('8','9','a','b')
        OR SUBSTRING(CONVERT(varchar(36),@decision),15,1)<>'4'
        OR SUBSTRING(LOWER(CONVERT(varchar(36),@decision)),20,1) NOT IN ('8','9','a','b')
        OR @kind IS NULL OR DATALENGTH(@kind)>64 OR DATALENGTH(@kind)<>DATALENGTH(RTRIM(@kind))
        OR @kind COLLATE Latin1_General_100_BIN2 NOT IN (
            'Catalog.products.Update','Catalog.products.SetActive',
            'Catalog.warehouses.Update','Catalog.warehouses.SetActive',
            'Catalog.employees.Update','Catalog.employees.SetActive',
            'Catalog.customers.Update','Catalog.customers.SetActive')
        OR DATALENGTH(ISNULL(@proof,0x))<>32 OR DATALENGTH(ISNULL(@expected,0x))<>8
        THROW 51122, 'Invalid Catalog conflict identity.', 1;
    IF NOT EXISTS(SELECT 1 FROM dbo.WebDeploymentState WITH (HOLDLOCK) WHERE Id=1 AND DeploymentEpoch=@epoch)
        THROW 51123, 'Deployment epoch mismatch.', 1;
    IF EXISTS(SELECT 1 FROM dbo.MasterWriteJournal WITH (UPDLOCK,HOLDLOCK) WHERE OperationId=@operation)
        OR EXISTS(SELECT 1 FROM dbo.MasterWriteTerminalAudit WITH (UPDLOCK,HOLDLOCK) WHERE OperationId=@operation)
        THROW 51124, 'An operation disposition already exists.', 1;

    -- Independently prove a real stale version while retaining the target lock.
    -- A missing record, matching version or unrelated kind cannot be certified.
    DECLARE @observed binary(8);
    IF @kind COLLATE Latin1_General_100_BIN2 IN ('Catalog.products.Update','Catalog.products.SetActive')
        SELECT @observed=RowVersion FROM dbo.Products WITH (UPDLOCK,HOLDLOCK) WHERE ProductId=@target;
    ELSE IF @kind COLLATE Latin1_General_100_BIN2 IN ('Catalog.warehouses.Update','Catalog.warehouses.SetActive')
        SELECT @observed=RowVersion FROM dbo.Warehouses WITH (UPDLOCK,HOLDLOCK) WHERE WarehouseId=@target;
    ELSE IF @kind COLLATE Latin1_General_100_BIN2 IN ('Catalog.employees.Update','Catalog.employees.SetActive')
        SELECT @observed=RowVersion FROM dbo.Employees WITH (UPDLOCK,HOLDLOCK) WHERE EmployeeId=@target;
    ELSE IF @kind COLLATE Latin1_General_100_BIN2 IN ('Catalog.customers.Update','Catalog.customers.SetActive')
        SELECT @observed=RowVersion FROM dbo.Customers WITH (UPDLOCK,HOLDLOCK) WHERE CustomerId=@target;
    IF @observed IS NULL OR @observed=CONVERT(binary(8),@expected)
        THROW 51125, 'A stale Catalog rowversion was not established.', 1;

    INSERT dbo.MasterWriteTerminalAudit(OperationId,DeploymentEpoch,ActorUserId,OperationKind,RequestTargetId,
        PublicProof,DecisionId,CaseId,ReasonCode,EvidenceReference,DecidedAtUtc,OperatorLogin,OperatorDatabaseUser)
    VALUES(@operation,@epoch,@actor,@kind,@target,@proof,@decision,
        'rv-conflict-'+LOWER(CONVERT(varchar(36),@operation)),
        'CatalogConcurrencyConflict','catalog-rowversion-v1',SYSUTCDATETIME(),ORIGINAL_LOGIN(),USER_NAME());
END;
GO
IF DATABASE_PRINCIPAL_ID(N'MyDmsVnDesktopApiRuntimeRole') IS NOT NULL
    GRANT EXECUTE ON OBJECT::dbo.RecordCatalogVersionConflict TO MyDmsVnDesktopApiRuntimeRole;
