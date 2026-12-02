namespace MyDmsVn.Server.Infrastructure.Catalog.Caching;

internal enum CatalogLookupFamily { Products, Warehouses, Customers, Employees }

internal static class CatalogLookupFamilies
{
    internal static string Token(this CatalogLookupFamily family) => family switch
    {
        CatalogLookupFamily.Products => "products",
        CatalogLookupFamily.Warehouses => "warehouses",
        CatalogLookupFamily.Customers => "customers",
        CatalogLookupFamily.Employees => "employees",
        _ => throw new System.ArgumentOutOfRangeException(nameof(family))
    };
}
