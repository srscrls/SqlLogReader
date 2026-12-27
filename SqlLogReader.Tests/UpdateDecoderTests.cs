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
    public void StructuredComparisonPreservesUnchangedNullAndChangedValues()
    {
        var decoded = RowDecoder.DecodeSample([Insert, Update]);
        Assert.Equal(new DecodedValue("Amount", "int", "100", "110"),
            Assert.Single(decoded[1].Values, v => v.Changed));
        Assert.Equal(new DecodedValue("Note", "nvarchar", "NULL", "NULL"), decoded[1].Values[2]);
        Assert.Null(decoded[0].Values[2].Before);
        Assert.Equal("NULL", decoded[0].Values[2].After);
        var deleted = RowDecoder.Decode(Insert with { Operation = "LOP_DELETE_ROWS" });
        Assert.Equal("100", deleted.Values[1].Before);
        Assert.Null(deleted.Values[1].After);
    }

    [Fact]
    public void PrimaryKeyUpdateUsesOriginalKeyAndUndoUsesChangedKey()
    {
        ColumnLayout[] columns = [new(1, "Id", "int", 4, false, PrimaryKeyOrdinal: 1),
            new(2, "Amount", "int", 4, false), new(3, "Note", "nvarchar", 40, true)];
        var update = Update with { Columns = columns, Modification = new(4, 1, [1], [2]) };
        var result = RowDecoder.DecodeSample([Insert with { Columns = columns }, update])[1];
        Assert.Equal("UPDATE [dbo].[Sample]\nSET [Id] = 2\nWHERE [Id] = 1;", result.CommandSql);
        Assert.Equal("UPDATE [dbo].[Sample]\nSET [Id] = 1\nWHERE [Id] = 2;", result.UndoSql);
    }

    [Fact]
    public void FilteredPageGapsBreakForwardAndReverseHistory()
    {
        var update = Update with { PageSequence = 2 };
        var rows = RowDecoder.DecodeSample([Insert with { PageSequence = 4 }, update]);
        Assert.Null(rows[1].CommandSql);
        Assert.Empty(UpdateHistory.MissingInserts([update]));
        var delete = Insert with { Operation = "LOP_DELETE_ROWS", PageSequence = 1,
            Image = Convert.FromHexString("10000C00010000006E000000030004") };
        Assert.Null(RowDecoder.DecodeSample([update with { PageSequence = 3 }, delete])[0].UndoSql);
    }

    [Fact]
    public void RejectsEntireColumnUpdateWhenSecondRangeIsInvalid()
    {
        var insert = Insert with
        {
            Image = Convert.FromHexString("10000C000100000064000000020000"),
            Columns = [new(1, "A", "int", 4, false), new(2, "B", "int", 4, false)]
        };
        foreach (var second in new RowModification[]
        {
            new(8, 1, [99], [110], 8), // Wrong original value
            new(8, 1, [100], [110], 9), // Inconsistent destination
            new(4, 1, [1], [2], 4) // Overlap
        })
        {
            var update = insert with
            {
                Operation = "LOP_MODIFY_COLUMNS", Image = null,
                ColumnChanges = [new(4, 1, [1], [2], 4), second]
            };
            var result = RowDecoder.DecodeSample([insert, update])[1];
            Assert.Equal("Skipped", result.DecodeStatus);
            Assert.Null(result.CommandSql);
            Assert.Null(result.UndoSql);
        }
    }

    [Fact]
    public void ReversesDemoNameChangeWithoutInsert()
    {
        var change = Update with
        {
            Columns = [new(1, "Id", "int", 4, false), new(2, "Name", "nvarchar", 80, true),
                new(3, "Quantity", "smallint", 2, true), new(4, "Payload", "varbinary", 16, true)],
            CurrentImage = Convert.FromHexString("30000A0065000000FEFF04000002001B001D004800610072006900CAFE"),
            Modification = new(15, 15, Convert.FromHexString("1F0021004300610072006C006F0073"),
                Convert.FromHexString("1B001D0048006100720069"))
        };
        var row = RowDecoder.DecodeSample([change])[0];
        Assert.Equal("UPDATE TOP (1) [dbo].[Sample]\nSET [Name] = N'Hari'\nWHERE [Id] = 101\n  AND [Name] = N'Carlos'\n  AND [Quantity] = -2\n  AND [Payload] = 0xCAFE;", row.CommandSql);
        Assert.Equal("UPDATE TOP (1) [dbo].[Sample]\nSET [Name] = N'Carlos'\nWHERE [Id] = 101\n  AND [Name] = N'Hari'\n  AND [Quantity] = -2\n  AND [Payload] = 0xCAFE;", row.UndoSql);
    }

    [Fact]
    public void MismatchedCurrentValueStopsReverseReplay()
    {
        var latest = Update with { CurrentImage = Insert.Image };
        var results = RowDecoder.DecodeSample([Update, latest]);
        Assert.Contains("Logged new bytes", results[1].Details);
        Assert.All(results, row =>
        {
            Assert.Null(row.CommandSql);
            Assert.Null(row.UndoSql);
        });
    }

    [Theory]
    [InlineData("LOP_DELETE_ROWS")]
    [InlineData("LOP_MODIFY_COLUMNS")]
    [InlineData("LOP_FORMAT_PAGE")]
    public void LaterChangesBlockReverseLookup(string operation)
    {
        var update = Update with { CurrentImage = Convert.FromHexString("10000C00010000006E000000030004") };
        var results = RowDecoder.DecodeSample([update, Update with { Operation = operation }]);
        Assert.Equal("Skipped", results[0].DecodeStatus);
    }

    [Fact]
    public void MatchesSourceValuesInEachDirection()
    {
        var result = RowDecoder.DecodeSample([Insert, Update])[1];
        Assert.Equal("UPDATE TOP (1) [dbo].[Sample]\nSET [Amount] = 110\nWHERE [Id] = 1\n  AND [Amount] = 100\n  AND [Note] IS NULL;", result.CommandSql);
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
            Assert.Null(row.CommandSql);
            Assert.Null(row.UndoSql);
        });
    }
}
