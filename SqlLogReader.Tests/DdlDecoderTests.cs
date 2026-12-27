using System.Buffers.Binary;
using System.Text;
using SqlLogReader.Core.Models;
using SqlLogReader.Engine;
using Xunit;

namespace SqlLogReader.Tests;

public class DdlDecoderTests
{
    private const string Definition = "CREATE PROCEDURE [dbo].[Test] AS SELECT 1;";

    private static LogRecord Deleted(bool metadata)
    {
        var header = Convert.FromHexString(metadata
            ? "3000300001C1A15C010000000000000C00502000000000010000000068F54E012DB500006BF54E012DB50000000000000C00000001006A00"
            : "300011000101C1A15C01000000000000000600C0020020006300380102000000");
        var bytes = header.Concat(metadata ? Encoding.Unicode.GetBytes("Test") : Encoding.ASCII.GetBytes(Definition)).ToArray();
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(metadata ? 54 : 24), (ushort)bytes.Length);
        return new LogRecord("1", "tx", "LOP_DELETE_ROWS", "LCX_MARK_AS_GHOST", null, null, null, null)
        {
            Catalog = metadata ? "sysschobjs" : "sysobjvalues", Image = bytes,
            ObjectSchema = "dbo", DatabaseCodePage = 1252
        };
    }

    [Fact]
    public void DropRestoresDefinitionWithoutEarlierHistory()
    {
        var drop = Assert.Single(DdlDecoder.Decode([Deleted(true), Deleted(false)]));
        Assert.Equal("DROP PROCEDURE [dbo].[Test];", drop.Sql);
        Assert.Equal(Definition, drop.Undo);
    }

    [Fact]
    public void IncompleteAlterCannotBeMistakenForDrop()
    {
        Assert.Empty(DdlDecoder.Decode([Deleted(false)]));
        Assert.Empty(DdlDecoder.Decode([Deleted(true) with { TransactionId = "other" }, Deleted(false)]));
    }

    [Fact]
    public void TruncatedImageDoesNotProduceUndo()
    {
        var row = Deleted(false);
        Assert.Empty(DdlDecoder.Decode([Deleted(true), row with { Image = row.Image![..^3] }]));
    }
}
