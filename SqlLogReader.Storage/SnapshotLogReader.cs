namespace SqlLogReader.Storage;

// Each physical block can contain multiple requested records. Read it once
// and return only slots whose LSN, declared size and SQL prefix match.
internal static class SnapshotLogReader
{
    public static byte[][] ReadRecords(string path, SnapshotRequest[] requests)
    {
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var records = new byte[requests.Length][];
        var buffer = new byte[65536];
        foreach (var group in requests.Index().GroupBy(x => (x.Item.Offset, x.Item.Address.Sequence, x.Item.Address.Block)))
        {
            int read = RandomAccess.Read(file, buffer, group.Key.Offset);
            var block = LogBlock.Restore(buffer.AsSpan(0, read), group.Key.Sequence, group.Key.Block);
            foreach (var (index, request) in group)
            {
                ReadOnlySpan<byte> record = block == null ? [] : block.Record(request.Address.Slot, request.Length);
                records[index] = record.StartsWith(request.Prefix) ? record.ToArray() : [];
            }
        }
        return records;
    }
}
