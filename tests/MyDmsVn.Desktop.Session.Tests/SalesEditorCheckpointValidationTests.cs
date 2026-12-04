using System;
using MyDmsVn.Desktop.Application;
using Xunit;

namespace MyDmsVn.Desktop.Session.Tests;

public sealed class SalesEditorCheckpointValidationTests
{
    [Theory]
    [InlineData("version")]
    [InlineData("editor")]
    [InlineData("lookupSize")]
    [InlineData("duplicateKey")]
    [InlineData("duplicateOriginal")]
    [InlineData("unknownSelected")]
    [InlineData("missingOriginalVersion")]
    [InlineData("emptyOperation")]
    public void Invalid_identity_or_unbounded_editor_state_is_rejected(string issue)
    {
        var draft = Draft();
        switch (issue)
        {
            case "version": draft.Format++; break;
            case "editor": draft.EditorId = Guid.Empty; break;
            case "lookupSize": draft.Employee.PendingText = new string('x', 32769); break;
            case "duplicateKey": draft.Lines[1].ClientKey = draft.Lines[0].ClientKey; break;
            case "duplicateOriginal": draft.Lines[1].SaleLineId = draft.Lines[0].SaleLineId; break;
            case "unknownSelected": draft.SelectedLine = Guid.NewGuid(); break;
            case "missingOriginalVersion": draft.OriginalVersion = ""; break;
            case "emptyOperation": draft.SubmittedOperationId = Guid.Empty; break;
            default: throw new ArgumentOutOfRangeException(nameof(issue));
        }
        Assert.Throws<InvalidOperationException>(draft.Validate);
    }

    [Fact]
    public void Invalid_business_values_and_uncommitted_text_are_valid_editor_state()
    {
        var draft = Draft();
        draft.Lines[0].Quantity = 0;
        draft.Lines[0].UnitPrice = -1;
        draft.Lines[0].QuantityText = ",";
        draft.DateText = "31/02/";
        draft.Customer.PendingText = "";
        draft.Validate();
    }

    private static SalesEditorCheckpoint Draft() => new SalesEditorCheckpoint
    {
        Format = 1, EditorId = Guid.NewGuid(), Stamp = Guid.NewGuid(), OriginalVersion = "original",
        SaleId = 1, Lines = new[] { new SalesDraftLine { ClientKey = Guid.NewGuid(), SaleLineId = 1 },
            new SalesDraftLine { ClientKey = Guid.NewGuid(), SaleLineId = 2 } }
    };
}
