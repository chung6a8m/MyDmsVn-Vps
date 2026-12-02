namespace MyDmsVn.Vps04a.SqlBootstrap;

// Shared verbatim with the schema20 real SQL test; the normal bootstrap still
// targets frozen schema13. No duplicate test-only version of the writer.
internal static class CatalogBootstrapProductSql
{
    internal const string InsertReturningId = "DECLARE @ids TABLE(Id int NOT NULL); INSERT dbo.Products(Code,Name,Unit) OUTPUT INSERTED.ProductId INTO @ids(Id) VALUES (@code,N'CI Product',N'EA'); SELECT Id FROM @ids;";
}
