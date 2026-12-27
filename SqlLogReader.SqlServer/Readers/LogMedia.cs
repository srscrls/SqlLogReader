using System.Runtime.InteropServices;
using SqlLogReader.Core.Models;

namespace SqlLogReader.SqlServer.Readers;

// SQL Server 2025 TEXT_MIX inserts and full-size replacements. SQL Server
// returns only the first 8000 bytes of each 8040-byte field.
internal sealed class LogMedia
{
    internal const int RecordSize = 8116;
    private const int Payload = 76, Tail = Payload + 8000;
    private readonly Dictionary<string, Candidate> candidates = new();

    private sealed class Candidate(byte[] header, RowModification change, int size)
    {
        public readonly byte[] Header = header;
        public readonly RowModification Change = change;
        public readonly int Size = size;
        public byte[]? Missing;
        public bool Conflict;
    }

    public void Add(LogRecord row, byte[] header)
    {
        if (row is not { Context: "LCX_TEXT_MIX", Operation: "LOP_MODIFY_ROW",
                Modification: { Offset: 14, NewBytes.Length: 8000 } m } ||
            header.Length != 8000 || BitConverter.ToUInt16(header, 66) != 8040 ||
            !int.TryParse(row.Length, out int size)) return;
        bool insert = size == RecordSize && m.OldBytes.Length == 0 && m.Size == 0;
        bool replace = size is 16156 or 16184 && m.OldBytes.Length == 8000 && m.Size == 8040 &&
            BitConverter.ToUInt16(header, 64) == 8040;
        if ((insert || replace) && header.AsSpan(Payload).SequenceEqual(
                (insert ? m.NewBytes : m.OldBytes).AsSpan(0, 8000 - Payload)))
            candidates[row.Lsn] = new(header, m, size);
    }

    public void LimitToReferencedRows(IEnumerable<LogRecord> rows)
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
            if (!(row.Catalog == "sysobjvalues" && needed.Contains((row.TransactionId, row.PageId, row.SlotId))) &&
                !(row.Catalog == null && row.TableName != null && row.IndexId is 0 or 1))
                candidates.Remove(row.Lsn);
    }

    public int Size(string lsn) => candidates[lsn].Size;
    public string Prefix(string lsn) => Convert.ToBase64String(candidates[lsn].Header, 0, 128);

    public IEnumerable<string> Lsns => candidates.Keys;

    public void Apply(List<LogRecord> rows)
    {
        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (candidates.TryGetValue(row.Lsn, out var item) && !item.Conflict && item.Missing != null)
            {
                var m = item.Change;
                rows[i] = row with { Modification = m with
                {
                    OldBytes = m.Size == 0 ? [] : [..m.OldBytes, ..item.Missing.AsSpan(0, 40)],
                    NewBytes = [..m.NewBytes, ..item.Missing.AsSpan(item.Missing.Length - 40)]
                } };
            }
        }
    }

    // On SQL Server 2025 the end of a log block stores the original first
    // byte of each 512-byte sector in reverse order. The slot array grows
    // backwards from the used length. Match both parts of the block LSN.
    private void ScanBlocks(ReadOnlySpan<byte> bytes, ILookup<(uint, uint), string> indexByBlock)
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
            if (!indexByBlock.Contains((sequence, offset))) continue;
            var restored = block[..size].ToArray();
            for (int pos = 512; pos < size; pos += 512)
                restored[pos] = block[size - 1 - pos / 512];
            foreach (var lsn in indexByBlock[(sequence, offset)])
            {
                int slot = Convert.ToInt32(lsn.Split(':')[2], 16);
                if (slot < 1 || slot > slots) continue;
                int start = BitConverter.ToUInt16(restored, used - slot * 2);
                int length = Size(lsn);
                if (start >= 72 && start + length <= used - slots * 2)
                    AcceptRestored(lsn, restored.AsSpan(start, length));
            }
        }
    }

    public void AcceptRestored(string lsn, ReadOnlySpan<byte> record)
    {
        var item = candidates[lsn];
        var m = item.Change;
        if (record.Length != item.Size || !record[..8000].SequenceEqual(item.Header) ||
            !record.Slice(Payload + m.Size, 8000).SequenceEqual(m.NewBytes)) return;
        if (m.Size == 0) Save(item, record[Tail..]);
        else if (record[Payload..Tail].SequenceEqual(m.OldBytes))
            Save(item, [..record.Slice(Tail, 40), ..record.Slice(Tail + m.Size, 40)]);
    }

    private static void Save(Candidate item, ReadOnlySpan<byte> tail)
    {
        if (item.Missing == null) item.Missing = tail.ToArray();
        else if (!tail.SequenceEqual(item.Missing)) item.Conflict = true;
    }

    public void ReadBackup(string path, CancellationToken token)
    {
        using var file = File.OpenRead(path);
        Span<byte> magic = stackalloc byte[8];
        file.ReadExactly(magic);
        file.Position = 0;
        var window = new byte[2 * 65536];
        var index = candidates.Keys.ToLookup(lsn =>
        {
            var parts = lsn.Split(':');
            return (Convert.ToUInt32(parts[0], 16), Convert.ToUInt32(parts[1], 16));
        });
        int carry = 0;
        void Consume(int size)
        {
            ScanBlocks(window.AsSpan(0, carry + size), index);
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
