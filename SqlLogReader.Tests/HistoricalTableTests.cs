using SqlLogReader.Core.Models;
using SqlLogReader.Engine;
using Xunit;

namespace SqlLogReader.Tests;

public class HistoricalTableTests
{
    // Minimal SQL Server 2025 heap with one nullable int, one inserted row, then DROP.
    private static LogRecord[] Heap()
    {
        LogRecord Catalog(string lsn, string name, string hex) =>
            new(lsn, "drop", "LOP_DELETE_ROWS", "LCX_MARK_AS_GHOST", null, null, null, null)
            {
                Catalog = name, ObjectSchema = "dbo", TransactionStatus = "Committed",
                Image = Convert.FromHexString(hex)
            };
        var drop = Catalog("8", "sysschobjs",
            "30003000940FC879010000000000000E00552000000000010200000035686F012FB5000036686F012FB50000000000000C00000001003A005400");
        return [
            drop with { Lsn = "1", TransactionId = "create", Operation = "LOP_INSERT_ROWS", Context = "LCX_CLUSTERED" },
            new("2", "insert", "LOP_INSERT_ROWS", "LCX_HEAP", null, "0001:00000002", "0", null)
            {
                TransactionStatus = "Committed", AllocationId = 42, Image = Convert.FromHexString("1000080007000000010000")
            },
            Catalog("3", "sysrowsets",
                "10003900000055010000000101940FC879000000000100000002020430000001000000000000000000010019000000000008000000010000001200008001"),
            Catalog("4", "sysrscols",
                "10003A000000550100000001010000000100000000000000000000003800000000000000000000008000000004000000010000000000000000000E000010"),
            Catalog("5", "sysallocunits",
                "100045002A00000000000000010000550100000001000000000100480300000100480300000100CA08000001000200000000000000010000000000000009000000000000000B000000"),
            Catalog("6", "sysidxstats",
                "10002700940FC879000000000100080000000000000000000000000000000000000000000000000B000400"),
            Catalog("7", "syscolpars",
                "30002D00940FC879000001000000383800000004000A0000000000000000000400000000000000000000000000100000800100390049006400"),
            drop
        ];
    }

    [Fact]
    public void ReconnectsHeapAndRestoresOnlyCompleteHistory()
    {
        var rows = Heap();
        var command = Assert.Single(LogCommand.Group(RowDecoder.DecodeSample(rows)));
        Assert.Equal("INSERT INTO [dbo].[T] ([Id])\nVALUES (7);", command.Row.CommandSql);
        Assert.Contains("DELETE TOP (1)", command.Row.UndoSql);
        var ddl = DdlDecoder.Decode(rows);
        Assert.Equal(2, ddl.Length);
        Assert.Equal(ddl[0].Sql + "\n" + command.Row.CommandSql, ddl[1].Undo);
        Assert.Equal(ddl[0].Undo, ddl[1].Sql);
        Assert.Equal(ddl[0].Sql, DdlDecoder.Decode(rows.Where(r => r.Lsn != "2"))[1].Undo);
        Assert.Equal(ddl[0].Sql, DdlDecoder.Decode(rows.Select(r => r with { FilteredHistory = true }))[1].Undo);
    }

    [Theory]
    [InlineData("syscolpars")]
    [InlineData("sysrscols")]
    [InlineData("sysrowsets")]
    [InlineData("sysallocunits")]
    [InlineData("sysidxstats")]
    public void MissingCatalogueRowsDoNotInventASchema(string catalog)
    {
        var rows = Heap().Where(r => r.Catalog != catalog).ToArray();
        Assert.Empty(LogCommand.Group(RowDecoder.DecodeSample(rows)));
        Assert.All(DdlDecoder.Decode(rows), o => Assert.Null(o.Undo));
    }
}
