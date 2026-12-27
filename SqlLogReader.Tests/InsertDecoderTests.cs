using SqlLogReader.Core.Models;
using SqlLogReader.Engine;
using Xunit;

namespace SqlLogReader.Tests;

public class InsertDecoderTests
{
    [Theory]
    [InlineData("LCX_CLUSTERED")]
    [InlineData("LCX_HEAP")]
    [InlineData("LCX_MARK_AS_GHOST")]
    public void DeleteReversesTheRowPreview(string context)
    {
        // SQL Server 2025 clustered DELETE of (-2, N'AB').
        var row = Insert("30000800FEFFFFFF0200000100130041004200") with
        {
            Operation = "LOP_DELETE_ROWS", Context = context, QualifiedTable = "[dbo].[Sample]"
        };
        var result = RowDecoder.Decode(row);
        Assert.Equal("DELETE TOP (1) FROM [dbo].[Sample]\nWHERE [Id] = -2\n  AND [Name] = N'AB';", result.CommandSql);
        Assert.Equal("INSERT INTO [dbo].[Sample] ([Id], [Name])\nVALUES (-2, N'AB');", result.UndoSql);
    }

    [Fact]
    public void IncompleteDeleteHasNoPreview()
    {
        var row = Insert("30000800") with { Operation = "LOP_DELETE_ROWS", QualifiedTable = "[dbo].[Sample]" };
        var result = RowDecoder.Decode(row);
        Assert.Equal("Skipped", result.DecodeStatus);
        Assert.Null(result.CommandSql);
        Assert.Null(result.UndoSql);
    }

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
    public void IdentityOnlyCommandUsesDefaultValues()
    {
        var row = Insert("1000080001000000010000") with
        {
            QualifiedTable = "[dbo].[Ids]",
            Columns = [new(1, "Id", "int", 4, false, IsIdentity: true, PrimaryKeyOrdinal: 1)]
        };
        var decoded = RowDecoder.Decode(row);
        Assert.Equal("INSERT INTO [dbo].[Ids] DEFAULT VALUES;", decoded.CommandSql);
        Assert.Equal("DELETE FROM [dbo].[Ids]\nWHERE [Id] = 1;", decoded.UndoSql);
    }

    [Fact]
    public void GeneratesQuotedIdentityInsertAndReadableDelete()
    {
        var row = Insert("3000080001000000020000010015004F0027004200") with
        {
            QualifiedTable = "[Demo].[dbo].[Order]",
            Columns = new ColumnLayout[]
            {
                new(1, "Id", "int", 4, false, IsIdentity: true),
                new(2, "A]B", "nvarchar", 40, true)
            }
        };
        var result = InsertDecoder.Decode(row);
        Assert.Equal("INSERT INTO [Demo].[dbo].[Order] ([A]]B])\nVALUES (N'O''B');", result.CommandSql);
        var deleted = RowDecoder.Decode(row with { Operation = "LOP_DELETE_ROWS" });
        Assert.Equal("SET IDENTITY_INSERT [Demo].[dbo].[Order] ON;\nINSERT INTO [Demo].[dbo].[Order] ([Id], [A]]B])\nVALUES (1, N'O''B');\nSET IDENTITY_INSERT [Demo].[dbo].[Order] OFF;", deleted.UndoSql);
        Assert.Equal("DELETE TOP (1) FROM [Demo].[dbo].[Order]\nWHERE [Id] = 1\n  AND [A]]B] = N'O''B';", result.UndoSql);
    }

    [Theory]
    [InlineData("10000800FEFFFFFF020000", "N''", "[Name] = N''")]
    [InlineData("10000800FEFFFFFF020002", "NULL", "[Name] IS NULL")]
    public void SqlDistinguishesNullAndEmpty(string hex, string literal, string predicate)
    {
        var result = InsertDecoder.Decode(Insert(hex) with { QualifiedTable = "[Demo].[dbo].[T]" });
        Assert.Contains($"VALUES (-2, {literal});", result.CommandSql);
        Assert.Contains(predicate, result.UndoSql);
    }

    [Fact]
    public void NoSqlForMissingTableOrInvalidImage()
    {
        var unknown = InsertDecoder.Decode(Insert("10000800FEFFFFFF020002"));
        var invalid = InsertDecoder.Decode(Insert("30") with { QualifiedTable = "[dbo].[T]" });
        Assert.Null(unknown.CommandSql);
        Assert.Null(unknown.UndoSql);
        Assert.Null(invalid.CommandSql);
        Assert.Null(invalid.UndoSql);
    }

    [Fact]
    public void IgnoresIndexRecords()
    {
        var row = Insert("10000800FEFFFFFF020002") with { Context = "LCX_INDEX_LEAF" };
        Assert.Equal("Skipped", InsertDecoder.Decode(row).DecodeStatus);
    }
}
