-- VPS-CACHE-02B.2: exact schema21 candidate, isolated CI only until fingerprint and writer gates close.
INSERT dbo.CatalogLookupGeneration(Family, Generation) VALUES('warehouses', 0);
GO
CREATE TRIGGER dbo.TR_Warehouses_CatalogLookupGeneration
ON dbo.Warehouses
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    IF NOT EXISTS (SELECT 1 FROM inserted) AND NOT EXISTS (SELECT 1 FROM deleted)
        RETURN;

    UPDATE dbo.CatalogLookupGeneration
    SET Generation = Generation + 1
    WHERE Family = 'warehouses' AND Generation < 9223372036854775807;
    IF @@ROWCOUNT <> 1
        THROW 51821, 'Warehouse lookup generation missing or exhausted.', 1;
END;
