using SqlLogReader.Core.Models;
using SqlLogReader.SqlServer.Readers;
using Xunit;

namespace SqlLogReader.IntegrationTests;

public class LogMediaTests
{
    private static (LogMedia Media, List<LogRecord> Rows, byte[] Record) Fixture(int phase = 264)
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
        for (int pos = phase; pos < record.Length; pos += 512) record[pos] = 64;
        return (media, [row], record);
    }

    [Fact]
    public void NoRootMeansNoSnapshotRequest()
    {
        var (media, rows, _) = Fixture();
        Assert.Single(media.Lsns);
        media.LimitToModules(rows);
        Assert.Empty(media.Lsns);
    }

    [Theory]
    [InlineData("truncated")]
    [InlineData("different")]
    [InlineData("conflict")]
    [InlineData("stamp")]
    public void RejectsUncertainTail(string kind)
    {
        var (media, rows, record) = Fixture(kind == "stamp" ? 410 : 264);
        if (kind == "truncated") record = record[..^1];
        if (kind == "different") record[8075]++;
        if (kind == "conflict")
        {
            media.Scan(record);
            record[^1]++;
        }
        media.Scan(record);
        media.Apply(rows);
        Assert.Equal(8000, rows[0].Modification!.NewBytes.Length);
    }

    [Fact]
    public void PreservesKnownBytesAndAppendsOnlyMissingTail()
    {
        var (media, rows, record) = Fixture();
        record[^1] = 99;
        media.Scan(record);
        media.Apply(rows);
        var payload = rows[0].Modification!.NewBytes;
        Assert.Equal(8040, payload.Length);
        Assert.Equal(65, payload[264 - 76]);
        Assert.Equal(99, payload[^1]);
    }
}
