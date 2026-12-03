namespace MyDmsVn.Vps04a.SqlBootstrap;

// OUTPUT INTO works on both trigger-free historical schemas and schema22.
internal static class CatalogBootstrapCustomerSql
{
    internal const string InsertReturningId = "DECLARE @ids TABLE(Id int NOT NULL); INSERT dbo.Customers(Code,Name) OUTPUT INSERTED.CustomerId INTO @ids(Id) VALUES (@code,@name); SELECT Id FROM @ids;";
}
