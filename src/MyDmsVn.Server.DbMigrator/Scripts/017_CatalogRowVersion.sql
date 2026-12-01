-- SQL Server owns the eight-byte concurrency value.
-- Forward-only: immutable 001..016 remain unchanged.
ALTER TABLE dbo.Products ADD RowVersion rowversion NOT NULL;
GO
ALTER TABLE dbo.Warehouses ADD RowVersion rowversion NOT NULL;
GO
ALTER TABLE dbo.Employees ADD RowVersion rowversion NOT NULL;
GO
ALTER TABLE dbo.Customers ADD RowVersion rowversion NOT NULL;
