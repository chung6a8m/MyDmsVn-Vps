-- VPS-CACHE-02A.1: CI-only candidate until the exact schema fingerprint and writer proof are accepted.
CREATE TABLE dbo.CatalogLookupGeneration
(
    Family varchar(16) COLLATE Latin1_General_100_BIN2 NOT NULL
        CONSTRAINT PK_CatalogLookupGeneration PRIMARY KEY,
    Generation bigint NOT NULL
        CONSTRAINT CK_CatalogLookupGeneration_NonNegative CHECK (Generation >= 0),
    CONSTRAINT CK_CatalogLookupGeneration_Family CHECK
    (
        (Family = 'products' AND DATALENGTH(Family) = 8)
        OR (Family = 'warehouses' AND DATALENGTH(Family) = 10)
        OR (Family = 'customers' AND DATALENGTH(Family) = 9)
        OR (Family = 'employees' AND DATALENGTH(Family) = 9)
    )
);
INSERT dbo.CatalogLookupGeneration(Family, Generation) VALUES('products', 0);
GO
CREATE TRIGGER dbo.TR_Products_CatalogLookupGeneration
ON dbo.Products
AFTER INSERT, UPDATE, DELETE
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    IF NOT EXISTS (SELECT 1 FROM inserted) AND NOT EXISTS (SELECT 1 FROM deleted)
        RETURN;

    UPDATE dbo.CatalogLookupGeneration
    SET Generation = Generation + 1
    WHERE Family = 'products' AND Generation < 9223372036854775807;
    IF @@ROWCOUNT <> 1
        THROW 51820, 'Product lookup generation missing or exhausted.', 1;
END;
GO
IF DATABASE_PRINCIPAL_ID(N'MyDmsVnWebRuntimeRole') IS NOT NULL
    GRANT SELECT ON OBJECT::dbo.CatalogLookupGeneration TO MyDmsVnWebRuntimeRole;
