using SqlLogReader.Core.Models;
using SqlLogReader.SqlServer.Readers;
using Xunit;

namespace SqlLogReader.IntegrationTests;

public class LogMediaTests
{
    [Theory]
    [InlineData(16156, false)]
    [InlineData(16184, false)]
    [InlineData(16184, true)]
    public void ReplacementChecksBothPrefixesBeforeRestoringBothTails(int length, bool mismatch)
    {
        var record = new byte[length];
        BitConverter.GetBytes((ushort)8040).CopyTo(record, 64);
        BitConverter.GetBytes((ushort)8040).CopyTo(record, 66);
        Array.Fill(record, (byte)65, 76, 8040);
        Array.Fill(record, (byte)66, 8116, 8040);
        var row = new LogRecord("1", "tx", "LOP_MODIFY_ROW", "LCX_TEXT_MIX", null, "p", "0", length.ToString())
        {
            Modification = new(14, 8040, record[76..8076], record[8116..16116])
        };
        var media = new LogMedia();
        media.Add(row, record[..8000]);
        if (mismatch) record[16115]++;
        media.AcceptRestored("1", record);
        var rows = new List<LogRecord> { row };
        media.Apply(rows);
        var change = rows[0].Modification!;
        Assert.Equal(mismatch ? 8000 : 8040, change.OldBytes.Length);
        Assert.Equal(mismatch ? 8000 : 8040, change.NewBytes.Length);
        Assert.Equal(65, change.OldBytes[^1]);
        Assert.Equal(66, change.NewBytes[^1]);
    }

    private static (LogMedia Media, List<LogRecord> Rows, byte[] Record) Fixture()
    {
        byte[] record = new byte[8116];
        BitConverter.GetBytes((ushort)8040).CopyTo(record, 66);
        Array.Fill(record, (byte)0x41, 76, 8040);
        var row = new LogRecord("lsn", "tx", "LOP_MODIFY_ROW", "LCX_TEXT_MIX", null, "0001:00000001", "0", "8116")
        {
            Catalog = "sysobjvalues",
            Modification = new(14, 0, [], record[76..8076])
        };
        var media = new LogMedia();
        media.Add(row, record[..8000]);
        return (media, [row], record);
    }

    [Fact]
    public void NoRootMeansNoSnapshotRequest()
    {
        var (media, rows, _) = Fixture();
        Assert.Single(media.Lsns);
        media.LimitToReferencedRows(rows);
        Assert.Empty(media.Lsns);
    }

    [Theory]
    [InlineData("truncated")]
    [InlineData("different")]
    [InlineData("conflict")]
    [InlineData("stamp")]
    public void RejectsUncertainTail(string kind)
    {
        var (media, rows, record) = Fixture();
        if (kind == "stamp") record[410] = 64;
        if (kind == "truncated") record = record[..^1];
        if (kind == "different") record[8075]++;
        if (kind == "conflict")
        {
            media.AcceptRestored("lsn", record);
            record[^1]++;
        }
        media.AcceptRestored("lsn", record);
        media.Apply(rows);
        Assert.Equal(8000, rows[0].Modification!.NewBytes.Length);
    }

    [Fact]
    public void PreservesKnownBytesAndAppendsOnlyMissingTail()
    {
        var (media, rows, record) = Fixture();
        record[^1] = 99;
        media.AcceptRestored("lsn", record);
        media.Apply(rows);
        var payload = rows[0].Modification!.NewBytes;
        Assert.Equal(8040, payload.Length);
        Assert.Equal(65, payload[264 - 76]);
        Assert.Equal(99, payload[^1]);
    }
}
