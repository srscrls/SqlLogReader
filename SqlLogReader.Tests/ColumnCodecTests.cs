using System.Numerics;
using SqlLogReader.Core.Models;
using SqlLogReader.Engine;
using Xunit;

namespace SqlLogReader.Tests;

public class ColumnCodecTests
{
    [Theory]
    [InlineData("decimal", 17, 38, 5, "26050000A85EBC00", "-123.45000")]
    [InlineData("numeric", 9, 18, 3, "1203000100000000", "0.000")]
    [InlineData("money", 8, 19, 4, "8000000000000000", "-922337203685477.5808")]
    [InlineData("smallmoney", 4, 10, 4, "7FFFFFFF", "214748.3647")]
    [InlineData("date", 3, 0, 0, "B3470B", "2025-01-01")]
    [InlineData("datetime", 8, 0, 3, "0000B25800000002", "2025-01-01T00:00:00.007")]
    [InlineData("smalldatetime", 4, 0, 0, "B2580001", "2025-01-01T00:01:00.000")]
    [InlineData("datetime2", 6, 0, 0, "00000000B3470B", "2025-01-01T00:00:00")]
    [InlineData("datetimeoffset", 9, 0, 3, "03DBD8F701B3470BB400", "2025-01-01T12:10:20.123+03:00")]
    [InlineData("time", 4, 0, 3, "035BA49C02", "12:10:20.123")]
    [InlineData("real", 4, 0, 0, "3FC00000", "1.5")]
    [InlineData("float", 8, 0, 0, "3FF3AE147AE147AE", "1.23")]
    [InlineData("binary", 4, 0, 0, "00010203", "0x00010203")]
    [InlineData("char", 3, 0, 0, "412020", "A  ")]
    [InlineData("nchar", 4, 0, 0, "41002000", "A ")]
    public void CurrentRowBytesRoundTrip(string type, int size, int precision, int scale, string hex, string expected)
    {
        var c = new ColumnLayout(1, "x", type, size, false, 1252, Precision: precision, Scale: scale);
        Assert.Equal(size, c.Width());
        var physical = c.Physical(Convert.FromHexString(hex));
        Assert.NotNull(physical);
        Assert.Equal(expected, c.Decode(physical));
    }

    [Fact]
    public void FullPrecision()
    {
        var column = new ColumnLayout(1, "x", "decimal", 17, false, Precision: 38, Scale: 38);
        byte[] magnitude = (BigInteger.Pow(10, 38) - 1).ToByteArray(isUnsigned: true);
        Assert.Equal("-0." + new string('9', 38), column.Decode([0, .. magnitude]));
        Assert.Throws<InvalidDataException>(() => column.Decode([2, .. magnitude]));
    }

    [Fact]
    public void BitsCrossBytesAndGeneratedVersionIsDisplayOnly()
    {
        var columns = Enumerable.Range(1, 9).Select(i => new ColumnLayout(i, $"B{i}", "bit", 1, true)).ToList();
        columns.Add(new(10, "RV", "timestamp", 8, false));
        var result = RowDecoder.Decode(new LogRecord("lsn", "tx", "LOP_INSERT_ROWS", "LCX_HEAP", "T", null, null, null)
        {
            QualifiedTable = "[T]", Columns = columns,
            Image = Convert.FromHexString("10000E00830100000000000000010A000200")
        });
        Assert.Contains("VALUES (1, NULL, 0, 0, 0, 0, 0, 1, 1)", result.CommandSql);
        Assert.Contains("RV (timestamp) = 0x0000000000000001", result.Details);
        Assert.DoesNotContain("[RV]", result.CommandSql);
        Assert.DoesNotContain("[RV]", result.UndoSql);
        Assert.Contains("DELETE TOP (1)", result.UndoSql);
    }

    [Fact]
    public void NeverUseOnlyPartOfAKeyContainingRowversion()
    {
        var result = RowDecoder.Decode(new LogRecord("lsn", "tx", "LOP_DELETE_ROWS", "LCX_HEAP", "T", null, null, null)
        {
            QualifiedTable = "[T]",
            Columns = [new(1, "Id", "int", 4, false, PrimaryKeyOrdinal: 1),
                new(2, "RV", "timestamp", 8, false, PrimaryKeyOrdinal: 2)],
            Image = Convert.FromHexString("10001000010000000000000000000001020000")
        });
        Assert.Equal("Skipped", result.DecodeStatus);
        Assert.Null(result.CommandSql);
        Assert.Null(result.UndoSql);
    }

    [Fact]
    public void InvalidTemporalBytesAreRejected()
    {
        var c = new ColumnLayout(1, "x", "time", 3, false);
        Assert.Throws<InvalidDataException>(() => c.Decode([255, 255, 255]));
        Assert.Null(c.Physical([7, 0, 0, 0]));
    }
}
