-- VPS-CACHE-02C.2: Customer generation, reviewed candidate DDL; guarded migration only.
INSERT dbo.CatalogLookupGeneration(Family, Generation) VALUES('customers', 0);
GO
CREATE TRIGGER dbo.TR_Customers_CatalogLookupGeneration
ON dbo.Customers
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    IF NOT EXISTS (SELECT 1 FROM inserted) AND NOT EXISTS (SELECT 1 FROM deleted)
        RETURN;

    UPDATE dbo.CatalogLookupGeneration
    SET Generation = Generation + 1
    WHERE Family = 'customers' AND Generation < 9223372036854775807;
    IF @@ROWCOUNT <> 1
        THROW 51822, 'Customer lookup generation missing or exhausted.', 1;
END;
