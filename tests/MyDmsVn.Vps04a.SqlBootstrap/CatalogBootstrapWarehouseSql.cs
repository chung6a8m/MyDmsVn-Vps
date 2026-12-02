namespace MyDmsVn.Vps04a.SqlBootstrap;

// OUTPUT INTO works on both trigger-free historical schemas and candidate schema21.
internal static class CatalogBootstrapWarehouseSql
{
    internal const string InsertReturningId = "DECLARE @ids TABLE(Id int NOT NULL); INSERT dbo.Warehouses(Code,Name) OUTPUT INSERTED.WarehouseId INTO @ids(Id) VALUES (@code,@name); SELECT Id FROM @ids;";
}
