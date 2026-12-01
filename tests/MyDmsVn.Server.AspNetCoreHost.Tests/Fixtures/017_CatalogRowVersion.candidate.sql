-- Candidate only: executed inside a rolled-back transaction by the dedicated
-- disposable SQL A oracle. NOT a registered FluentMigrator migration.
-- Never edit immutable 001..016 or apply this directly to a deployed database.
ALTER TABLE dbo.Products ADD RowVersion rowversion NOT NULL;
ALTER TABLE dbo.Warehouses ADD RowVersion rowversion NOT NULL;
ALTER TABLE dbo.Employees ADD RowVersion rowversion NOT NULL;
ALTER TABLE dbo.Customers ADD RowVersion rowversion NOT NULL;
