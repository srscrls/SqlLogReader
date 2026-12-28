namespace SqlLogReader.Storage;

internal readonly record struct LogAddress(uint Sequence, uint Block, int Slot)
{
    public static LogAddress Parse(string lsn)
    {
        var fields = lsn.Split(':');
        return new(Convert.ToUInt32(fields[0], 16), Convert.ToUInt32(fields[1], 16),
            Convert.ToInt32(fields[2], 16));
    }
}

// SQL Server 2025. Restore the first byte of each 512-byte sector from the
// reverse-ordered trailer before reading the slot array or any record data.
internal sealed class LogBlock
{
    private readonly byte[] data;
    private readonly int used, slots;

    private LogBlock(ReadOnlySpan<byte> block, int used, int slots)
    {
        this.used = used;
        this.slots = slots;
        data = block.ToArray();
        for (int pos = 512; pos < data.Length; pos += 512)
            data[pos] = block[data.Length - 1 - pos / 512];
    }

    public static LogBlock? Restore(ReadOnlySpan<byte> bytes, uint sequence, uint offset)
    {
        if (bytes.Length < 72 || BitConverter.ToUInt16(bytes) != 0x50 ||
            BitConverter.ToUInt32(bytes[12..]) != sequence || BitConverter.ToUInt32(bytes[16..]) != offset)
            return null;
        int size = BitConverter.ToUInt16(bytes[6..]);
        int used = BitConverter.ToUInt16(bytes[4..]);
        int slots = BitConverter.ToUInt16(bytes[2..]);
        if (size > bytes.Length || size % 512 != 0 || used > size - size / 512 ||
            used < 72 + slots * 2 + LogMedia.RecordSize) return null;
        return new(bytes[..size], used, slots);
    }

    public ReadOnlySpan<byte> Record(int slot, int length)
    {
        if (slot < 1 || slot > slots || length is not (8116 or 16156 or 16184)) return [];
        int start = BitConverter.ToUInt16(data, used - slot * 2);
        int end = slot == slots ? used - slots * 2 : BitConverter.ToUInt16(data, used - (slot + 1) * 2);
        if (start < 72 || end > used - slots * 2 || end - start < length) return [];
        return data.AsSpan(start, length);
    }
}
