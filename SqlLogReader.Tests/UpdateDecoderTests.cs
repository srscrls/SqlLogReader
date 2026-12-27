using SqlLogReader.Core.Models;
using SqlLogReader.Engine;
using Xunit;

namespace SqlLogReader.Tests;

public class UpdateDecoderTests
{
    private static readonly LogRecord Insert = new("1", "tx1", "LOP_INSERT_ROWS", "LCX_HEAP",
        "dbo.Sample", "0001:00000220", "0", null)
    {
        AllocationId = 42, QualifiedTable = "[dbo].[Sample]",
        Image = Convert.FromHexString("10000C000100000064000000030004"),
        Columns = [new(1, "Id", "int", 4, false, IsIdentity: true),
            new(2, "Amount", "int", 4, false), new(3, "Note", "nvarchar", 40, true)]
    };

    private static readonly LogRecord Update = Insert with
    {
        Lsn = "2", TransactionId = "tx2", Operation = "LOP_MODIFY_ROW", Image = null,
        Modification = new(8, 1, [100], [110])
    };

    [Fact]
    public void MatchesSourceValuesInEachDirection()
    {
        var result = RowDecoder.DecodeSample([Insert, Update])[1];
        Assert.Equal("UPDATE TOP (1) [dbo].[Sample]\nSET [Amount] = 110\nWHERE [Id] = 1\n  AND [Amount] = 100\n  AND [Note] IS NULL;", result.RedoSql);
        Assert.Equal("UPDATE TOP (1) [dbo].[Sample]\nSET [Amount] = 100\nWHERE [Id] = 1\n  AND [Amount] = 110\n  AND [Note] IS NULL;", result.UndoSql);
    }

    [Theory]
    [InlineData("LOP_DELETE_ROWS")]
    [InlineData("LOP_MODIFY_COLUMNS")]
    [InlineData("LOP_FORMAT_PAGE")]
    public void InterveningChangesInvalidateHistory(string operation)
    {
        var result = RowDecoder.DecodeSample([Insert, Update with { Operation = operation }, Update]);
        Assert.Equal("Skipped", result[^1].DecodeStatus);
    }

    [Fact]
    public void RequiresMatchingPhysicalLocation()
    {
        foreach (var row in new[] { Update with { AllocationId = 43 }, Update with { SlotId = "1" },
            Update with { PageId = "0001:00000221" } })
            Assert.Equal("Skipped", RowDecoder.DecodeSample([Insert, row])[1].DecodeStatus);
    }

    [Theory]
    [InlineData(8, 1, 99)]
    [InlineData(8, 2, 100)]
    [InlineData(-1, 1, 100)]
    [InlineData(50, 1, 100)]
    [InlineData(4, 1, 1)]
    [InlineData(0, 1, 16)]
    public void InvalidPatchSuppressesBothPreviewsAndBreaksChain(int offset, int size, byte old)
    {
        var invalid = Update with { Modification = new(offset, size, [old], [110]) };
        var result = RowDecoder.DecodeSample([Insert, invalid, Update]);
        Assert.All(result.Skip(1), row =>
        {
            Assert.Equal("Skipped", row.DecodeStatus);
            Assert.Null(row.RedoSql);
            Assert.Null(row.UndoSql);
        });
    }
}
