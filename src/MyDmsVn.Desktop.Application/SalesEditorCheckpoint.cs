using System;
using System.Linq;
using MyDmsVn.Contracts;

namespace MyDmsVn.Desktop.Application;

public interface ISalesEditorCheckpointStore
{
    SalesEditorCheckpoint? Load(CurrentUserDto actor);
    void Replace(CurrentUserDto actor, Guid? expectedStamp, SalesEditorCheckpoint next);
    void Delete(CurrentUserDto actor, Guid expectedStamp);
}

// A storage contract independent of both the write journal and the HTTP request/response DTOs.
public sealed class SalesEditorCheckpoint
{
    public int Format { get; set; }
    public Guid Stamp { get; set; }
    public Guid EditorId { get; set; }
    public long EditRevision { get; set; }
    public long BufferRevision { get; set; }
    public Guid? SubmittedOperationId { get; set; }
    public long SaleId { get; set; }
    public string SaleNumber { get; set; } = "";
    public string OriginalVersion { get; set; } = "";
    public DateTime SaleDate { get; set; }
    public string? DateText { get; set; }
    public string? Note { get; set; }
    public SalesDraftLookup Customer { get; set; } = new SalesDraftLookup();
    public SalesDraftLookup Warehouse { get; set; } = new SalesDraftLookup();
    public SalesDraftLookup Employee { get; set; } = new SalesDraftLookup();
    public SalesDraftLine[] Lines { get; set; } = Array.Empty<SalesDraftLine>();
    public Guid? SelectedLine { get; set; }

    public void Validate()
    {
        // Text buffers can exceed business limits while a user is still correcting input.
        // Bound storage without coercing or parsing any pending control text.
        if (Format != 1 || Stamp == Guid.Empty || EditorId == Guid.Empty ||
            EditRevision < 0 || BufferRevision < 0 || SubmittedOperationId == Guid.Empty ||
            SaleId < 0 || SaleNumber == null || SaleNumber.Length > 256 ||
            OriginalVersion == null || OriginalVersion.Length > 256 || (SaleId > 0 && OriginalVersion.Length == 0) ||
            TooLong(DateText) || TooLong(Note) || !Valid(Customer) || !Valid(Warehouse) || !Valid(Employee) ||
            Lines == null || Lines.Length > SalesContractLimits.MaximumLines ||
            Lines.Any(line => line == null || line.ClientKey == Guid.Empty || line.SaleLineId < 0 ||
                line.Unit == null || line.Unit.Length > 1024 || !Valid(line.Product) ||
                TooLong(line.QuantityText) || TooLong(line.UnitPriceText)) ||
            Lines.Select(line => line.ClientKey).Distinct().Count() != Lines.Length ||
            Lines.Where(line => line.SaleLineId > 0).GroupBy(line => line.SaleLineId).Any(group => group.Count() != 1) ||
            (SelectedLine.HasValue && !Lines.Any(line => line.ClientKey == SelectedLine.Value)))
            throw new InvalidOperationException("Sales.DraftInvalid");
    }
    private static bool TooLong(string? text) => text != null && text.Length > 32768;
    private static bool Valid(SalesDraftLookup? lookup) => lookup != null && lookup.Id >= 0 &&
        !TooLong(lookup.DisplayName) && !TooLong(lookup.PendingText);
}

public sealed class SalesDraftLookup
{
    public int Id { get; set; }
    public string? DisplayName { get; set; }
    public bool IsActive { get; set; } = true;
    public string? PendingText { get; set; }
}

public sealed class SalesDraftLine
{
    public Guid ClientKey { get; set; }
    public long SaleLineId { get; set; }
    public SalesDraftLookup Product { get; set; } = new SalesDraftLookup();
    public string Unit { get; set; } = "";
    public decimal Quantity { get; set; }
    public decimal UnitPrice { get; set; }
    public bool IsGift { get; set; }
    public string? QuantityText { get; set; }
    public string? UnitPriceText { get; set; }
}
