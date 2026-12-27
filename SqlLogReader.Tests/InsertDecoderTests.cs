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
    [InlineData("10000800FEFFFFFF020000")]
    [InlineData("30000800FEFFFFFF020000010013004100")]
    [InlineData("30000800FEFFFFFF02000001000F80")]
    [InlineData("10000800FEFFFFFF030002")]
    public void RejectsInvalidLayouts(string hex)
    {
        Assert.Equal("Skipped", InsertDecoder.Decode(Insert(hex)).DecodeStatus);
    }

    [Fact]
    public void IgnoresIndexRecords()
    {
        var row = Insert("10000800FEFFFFFF020002") with { Context = "LCX_INDEX_LEAF" };
        Assert.Equal("Skipped", InsertDecoder.Decode(row).DecodeStatus);
    }
}
