using System;
using System.Collections.Generic;
using MyDmsVn.Contracts;

namespace MyDmsVn.Server.Infrastructure.Catalog.Caching;

internal sealed class CatalogLookupSnapshot
{
    internal CatalogLookupSnapshot(IReadOnlyList<CatalogLookupDto> rows)
    {
        var owned = new CatalogLookupDto[rows.Count];
        long size = 256L + 8L * owned.Length;
        for (var i = 0; i < owned.Length; i++)
        {
            // DTO is sealed with get-only scalar/string properties. The
            // container, not just the IReadOnlyList interface, must be owned.
            var row = rows[i];
            owned[i] = row;
            size += 128L + 2L * ((long)row.Code.Length + row.Name.Length);
        }
        Rows = Array.AsReadOnly(owned);
        SizeBytes = size;
    }

    internal IReadOnlyList<CatalogLookupDto> Rows { get; }
    internal long SizeBytes { get; }
}
