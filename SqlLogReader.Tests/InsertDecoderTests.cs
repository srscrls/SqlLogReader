using SqlLogReader.Core.Models;
using SqlLogReader.Engine;
using Xunit;

namespace SqlLogReader.Tests;

public class InsertDecoderTests
{
    private static LogRecord Insert(string hex) =>
        new("lsn", "tx", "LOP_INSERT_ROWS", "LCX_HEAP", "dbo.Sample", null, null, null)
        {
            Image = Convert.FromHexString(hex),
            Columns = new ColumnLayout[]
            {
                new(1, "Id", "int", 4, false),
                new(2, "Name", "nvarchar", 40, true)
            }
        };

    [Theory]
    [InlineData("30000800FEFFFFFF0200000100130041004200", "\"AB\"")]
    [InlineData("30000800FEFFFFFF02000001000F00", "\"\"")]
    [InlineData("10000800FEFFFFFF020002", "NULL")]
    [InlineData("30000800FEFFFFFF02000001001100A903", "\"\\u03A9\"")]
    public void ReadsData(string hex, string expected)
    {
        var row = InsertDecoder.Decode(Insert(hex));
        Assert.Equal("Decoded", row.DecodeStatus);
        Assert.Contains("Id (int) = -2", row.Details);
        Assert.Contains("Name (nvarchar) = " + expected, row.Details);
    }

    [Theory]
    [InlineData("30")]
    [InlineData("10000800FEFFFFFF020000FF")]
    [InlineData("30000800FEFFFFFF020000010013004100")]
    [InlineData("30000800FEFFFFFF02000001000F80")]
    [InlineData("10000800FEFFFFFF030002")]
    public void RejectsInvalidLayouts(string hex)
    {
        Assert.Equal("Skipped", InsertDecoder.Decode(Insert(hex)).DecodeStatus);
    }

    [Fact]
    public void Demo102DistinguishesEmptyNameFromNullPayloadWithoutOffsets()
    {
        var row = Insert("10000A0066000000000004000C") with
        {
            Columns = new ColumnLayout[]
            {
                new(1, "Id", "int", 4, false),
                new(2, "Name", "nvarchar", 80, true),
                new(3, "Quantity", "smallint", 2, true),
                new(4, "Payload", "varbinary", 16, true)
            }
        };
        var result = InsertDecoder.Decode(row);
        Assert.Equal("Decoded", result.DecodeStatus);
        Assert.Contains("Id (int) = 102", result.Details);
        Assert.Contains("Name (nvarchar) = \"\"", result.Details);
        Assert.Contains("Quantity (smallint) = NULL", result.Details);
        Assert.Contains("Payload (varbinary) = NULL", result.Details);
    }

    [Theory]
    [InlineData(1252, "300008000100000002000001001000E9", "\"\\u00E9\"")]
    [InlineData(65001, "300008000100000002000001001100C3A9", "\"\\u00E9\"")]
    [InlineData(1252, "1000080001000000020000", "\"\"")]
    [InlineData(1252, "1000080001000000020002", "NULL")]
    [InlineData(65001, "300008000100000002000001001000E9", null)]
    [InlineData(0, "300008000100000002000001001000E9", null)]
    public void ReadsVarcharUsingColumnCodePage(int page, string hex, string? expected)
    {
        var row = Insert(hex) with
        {
            Columns = new ColumnLayout[]
            {
                new(1, "Id", "int", 4, false),
                new(2, "TestDescription", "varchar", 10, true, page)
            }
        };
        var result = InsertDecoder.Decode(row);
        if (expected == null)
            Assert.Equal("Skipped", result.DecodeStatus);
        else
            Assert.Contains("TestDescription (varchar) = " + expected, result.Details);
    }

    [Fact]
    public void IgnoresIndexRecords()
    {
        var row = Insert("10000800FEFFFFFF020002") with { Context = "LCX_INDEX_LEAF" };
        Assert.Equal("Skipped", InsertDecoder.Decode(row).DecodeStatus);
    }
}
