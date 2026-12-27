using System.Runtime.InteropServices;
using SqlLogReader.Core.Models;

namespace SqlLogReader.SqlServer.Readers;

// SQL Server 2025 LOP_MODIFY_ROW with an empty old value, a 76-byte
// header and a full 8040-byte TEXT_MIX fragment. Other layouts stay incomplete.
internal sealed class LogMedia
{
    internal const int RecordSize = 8116;
    private const int Payload = 76, Tail = Payload + 8000;
    private readonly Dictionary<string, Candidate> candidates = new();

    private sealed class Candidate(byte[] header, byte[] data)
    {
        public readonly byte[] Header = header;
        public readonly byte[] Data = data;
        public byte[]? Missing;
        public bool Conflict;
    }

    public void Add(LogRecord row, byte[] header)
    {
        if (row is { Catalog: "sysobjvalues", Context: "LCX_TEXT_MIX", Operation: "LOP_MODIFY_ROW",
                Length: "8116", Modification: { Offset: 14, OldBytes.Length: 0, NewBytes.Length: 8000 } m }
            && header.Length == 8000 && BitConverter.ToUInt16(header, 66) == 8040
            && header.AsSpan(Payload).SequenceEqual(m.NewBytes.AsSpan(0, 8000 - Payload)))
            candidates[row.Lsn] = new(header, m.NewBytes);
    }

    public void LimitToModules(IEnumerable<LogRecord> rows)
    {
        if (candidates.Count == 0) return;
        var trees = new ModuleFragments();
        var needed = new HashSet<(string?, string?, string?)>();
        foreach (var row in rows)
        {
            trees.Observe(row);
            if (row is not { Catalog: "sysobjvalues", Operation: "LOP_INSERT_ROWS",
                    IsCompensation: false, Image: { } root } || !ModuleFragments.IsDefinition(root)) continue;
            foreach (var (page, slot, _) in trees.Pointers(root, row.TransactionId))
                needed.Add((row.TransactionId, page, slot));
        }
        foreach (var row in rows)
            if (!needed.Contains((row.TransactionId, row.PageId, row.SlotId))) candidates.Remove(row.Lsn);
    }

    public string Prefix(string lsn) => Convert.ToBase64String(candidates[lsn].Header, 0, 128);

    public IEnumerable<string> Lsns => candidates.Keys;

    public void Apply(List<LogRecord> rows)
    {
        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (candidates.TryGetValue(row.Lsn, out var item) && !item.Conflict && item.Missing != null)
                rows[i] = row with { Modification = row.Modification! with { NewBytes = [..item.Data, ..item.Missing] } };
        }
    }

    // On SQL Server 2025 the end of a log block stores the original first
    // byte of each 512-byte sector in reverse order. The slot array grows
    // backwards from the used length. Match both parts of the block LSN.
    private void ScanBlocks(ReadOnlySpan<byte> bytes)
    {
        while (bytes.Length >= RecordSize)
        {
            int index = bytes.IndexOf((byte)0x50);
            if (index < 0 || bytes.Length - index < RecordSize) break;
            var block = bytes[index..];
            bytes = block[1..];
            if (block[1] != 0) continue;
            int size = BitConverter.ToUInt16(block[6..]);
            int used = BitConverter.ToUInt16(block[4..]);
            int slots = BitConverter.ToUInt16(block[2..]);
            if (size > block.Length || size % 512 != 0 || used > size - size / 512 ||
                used < 72 + slots * 2 + RecordSize) continue;
            var sequence = BitConverter.ToUInt32(block[12..]);
            var offset = BitConverter.ToUInt32(block[16..]);
            foreach (var (lsn, item) in candidates)
            {
                if (BitConverter.ToUInt32(item.Header, 4) != sequence ||
                    BitConverter.ToUInt32(item.Header, 8) != offset) continue;
                int slot = Convert.ToInt32(lsn.Split(':')[2], 16);
                if (slot < 1 || slot > slots) continue;
                var restored = block[..size].ToArray();
                for (int pos = 512; pos < size; pos += 512)
                    restored[pos] = block[size - 1 - pos / 512];
                int start = BitConverter.ToUInt16(restored, used - slot * 2);
                if (start >= 72 && start + RecordSize <= used - slots * 2)
                    AcceptRestored(lsn, restored.AsSpan(start, RecordSize));
            }
        }
    }

    public void AcceptRestored(string lsn, ReadOnlySpan<byte> record)
    {
        var item = candidates[lsn];
        if (record.Length == RecordSize && record[..Payload].SequenceEqual(item.Header.AsSpan(0, Payload)) &&
            record[Payload..Tail].SequenceEqual(item.Data))
            Save(item, record[Tail..]);
    }

    private static void Save(Candidate item, ReadOnlySpan<byte> tail)
    {
        if (item.Missing == null) item.Missing = tail.ToArray();
        else if (!tail.SequenceEqual(item.Missing)) item.Conflict = true;
    }

    public void Scan(ReadOnlySpan<byte> bytes, string? lsn = null)
    {
        foreach (var (key, item) in candidates)
        {
            if (lsn != null && key != lsn) continue;
            var remaining = bytes;
            while (remaining.Length >= RecordSize)
            {
                int index = remaining.IndexOf(item.Header.AsSpan(0, 24));
                if (index < 0 || index > remaining.Length - RecordSize) break;
                var record = remaining.Slice(index, RecordSize);
                remaining = remaining[(index + 1)..];
                if (!Matches(record, item)) continue;
                Save(item, record[Tail..]);
            }
        }
    }

    // The on-disk sector stamp replaces a byte at a fixed phase every 512
    // bytes. Keep SQL Server's restored prefix. Never guess a stamped tail.
    private static bool Matches(ReadOnlySpan<byte> record, Candidate item)
    {
        int phase = -1, count = 0;
        for (int i = 0; i < Tail; i++)
        {
            byte expected = i < Payload ? item.Header[i] : item.Data[i - Payload];
            if (record[i] == expected) continue;
            if (phase < 0) phase = i % 512;
            if (i % 512 != phase || record[i] != record[phase]) return false;
            count++;
        }
        return count >= 2 && (phase - Tail % 512 + 512) % 512 >= RecordSize - Tail;
    }

    public void ReadBackup(string path, CancellationToken token)
    {
        using var file = File.OpenRead(path);
        Span<byte> magic = stackalloc byte[8];
        file.ReadExactly(magic);
        file.Position = 0;
        var window = new byte[2 * 65536];
        int carry = 0;
        void Consume(int size)
        {
            ScanBlocks(window.AsSpan(0, carry + size));
            Scan(window.AsSpan(0, carry + size));
            int next = Math.Min(65535, carry + size);
            Array.Copy(window, carry + size - next, window, 0, next);
            carry = next;
        }
        if (magic.StartsWith("TAPE"u8))
        {
            int n;
            while ((n = file.Read(window, carry, 65536)) > 0)
            {
                token.ThrowIfCancellationRequested();
                Consume(n);
            }
            return;
        }
        if (!magic.SequenceEqual("MSSQLBAK"u8) || !OperatingSystem.IsWindows()) return;

        // MS_XPRESS Huffman frames. Preserve overlap only between immediately
        // adjacent frames. A gap, corrupt frame or unsupported encoding breaks it.
        using var input = new BufferedStream(file, 131072);
        byte[] block = new byte[65536], output = new byte[65536], workspace = new byte[1048576];
        byte[] header = new byte[26];
        int previous = -1;
        int current;
        while ((current = input.ReadByte()) >= 0)
        {
            token.ThrowIfCancellationRequested();
            if (current != 0x80 || previous != 0x21)
            {
                if (previous >= 0) carry = 0;
                previous = current;
                continue;
            }
            token.ThrowIfCancellationRequested();
            previous = -1;
            input.ReadExactly(header);
            int size = BitConverter.ToUInt16(header);
            input.ReadExactly(block.AsSpan(0, size));
            if (size < 256 || RtlDecompressBufferEx(4, output, output.Length, block, size,
                    out int written, workspace) != 0 || written != output.Length)
            {
                carry = 0;
                continue;
            }
            output.CopyTo(window, carry);
            Consume(written);
        }
    }

    [DllImport("ntdll.dll")]
    private static extern int RtlDecompressBufferEx(ushort format, byte[] destination, int capacity,
        byte[] source, int size, out int written, byte[] workspace);
}
