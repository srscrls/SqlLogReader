using SqlLogReader.Core.Models;

namespace SqlLogReader.Engine;

public static partial class RowDecoder
{
    private readonly record struct LobSlot(string Page, string Slot);
    private readonly record struct LobPart(LobSlot Address, int Length);

    private static List<LobPart>? ReadParts(byte[] root)
    {
        var parts = new List<LobPart>();
        int previous = 0;
        for (int pos = 12; pos < root.Length; pos += 12)
        {
            int limit = BitConverter.ToInt32(root, pos);
            if (limit <= previous || limit - previous > 8040) return null;
            var page = $"{BitConverter.ToUInt16(root, pos + 8):x4}:{BitConverter.ToUInt32(root, pos + 4):x8}";
            var address = new LobSlot(page, BitConverter.ToUInt16(root, pos + 10).ToString());
            if (parts.Any(p => p.Address == address)) return null;
            parts.Add(new(address, limit - previous));
            previous = limit;
        }
        return parts;
    }

    private static bool TryMappedWrite(LogRecord row, List<LogRecord> patches, byte[] image, TreeHistory trees,
        out LogRecord write, out byte[] earlier, out string? delete)
    {
        write = row;
        earlier = image;
        delete = null;
        var oldImage = ApplyChanges(row, image, true);
        var sql = new InsertSqlBuilder();
        var before = new Dictionary<ColumnLayout, byte[]>();
        var after = new Dictionary<ColumnLayout, byte[]>();
        Parse(oldImage, row.Columns!, sql, out var left, row, null, true,
            (c, start, end) => before.Add(c, oldImage[start..end]));
        Parse(image, row.Columns!, new InsertSqlBuilder(), out var right, row, null, true,
            (c, start, end) => after.Add(c, image[start..end]));
        if (!left.SequenceEqual(right) || !before.Keys.SequenceEqual(after.Keys)) return false;
        var changed = before.Keys.Where(c => !before[c].AsSpan().SequenceEqual(after[c])).ToArray();
        if (changed.Length != 1) return false;
        var column = changed[0];
        var oldRoot = before[column];
        var newRoot = after[column];
        int blob = BitConverter.ToInt32(oldRoot, 8);
        if (blob != BitConverter.ToInt32(newRoot, 8) ||
            BitConverter.ToUInt32(newRoot, 4) != BitConverter.ToUInt32(oldRoot, 4) + 1L ||
            oldRoot[2] != newRoot[2]) return false;

        int baseOffset = 0;
        List<LobPart> oldParts, newParts;
        bool tree = oldRoot[2] > 0;
        if (tree)
        {
            (oldParts, newParts, baseOffset) = trees.Resolve(row, oldRoot, newRoot, patches);
            patches = patches.Where(r => r.Context == "LCX_TEXT_MIX").ToList();
        }
        else
        {
            if (patches.Any(r => r.Context != "LCX_TEXT_MIX") ||
                ReadParts(oldRoot) is not { } leftParts || ReadParts(newRoot) is not { } rightParts) return false;
            oldParts = leftParts;
            newParts = rightParts;
        }

        int oldSize = oldParts.Sum(p => p.Length), newSize = newParts.Sum(p => p.Length);
        if (!tree && oldSize == newSize) return false;

        // Negative tokens stand for unknown original bytes. Preserve their positions
        // through page splits and shifts. A logged removal reveals the original byte.
        var original = Enumerable.Range(0, oldSize).Select(i => ~i).ToArray();
        var slots = new Dictionary<LobSlot, List<int>>();
        int cursor = 0;
        foreach (var part in oldParts)
        {
            slots.Add(part.Address, [.. original.AsSpan(cursor, part.Length)]);
            cursor += part.Length;
        }

        foreach (var record in patches)
        {
            if (record.IsCompensation || record.TableName != row.TableName || record.IndexId != row.IndexId ||
                record.PageId == null || record.SlotId == null) return false;
            var key = new LobSlot(record.PageId, record.SlotId);
            if (record.Operation == "LOP_MODIFY_ROW")
            {
                if (record.Modification is not { Offset: >= 14 } patch || patch.Size != patch.OldBytes.Length ||
                    !slots.TryGetValue(key, out var bytes) ||
                    !Splice(bytes, patch.Offset - 14, patch.OldBytes, patch.NewBytes, original)) return false;
            }
            else
            {
                if (record.Image is not { Length: >= 14 } data || BitConverter.ToUInt16(data) != 8 ||
                    BitConverter.ToUInt16(data, 2) != data.Length || BitConverter.ToInt32(data, 6) != blob ||
                    BitConverter.ToUInt16(data, 12) != 3) return false;
                if (record.Operation == "LOP_INSERT_ROWS")
                {
                    if (!slots.TryAdd(key, data.Skip(14).Select(b => (int)b).ToList())) return false;
                }
                else if (record.Operation != "LOP_DELETE_ROWS" || !slots.Remove(key, out var removed) ||
                    removed.Count != data.Length - 14 || !Splice(removed, 0, data.AsSpan(14), [], original))
                    return false;
            }
        }

        var final = new List<int>(newSize);
        foreach (var part in newParts)
        {
            if (!slots.Remove(part.Address, out var bytes) || bytes.Count != part.Length) return false;
            final.AddRange(bytes);
        }
        // Preserve the full-value path (including DELETE undo) when the log
        // supplies every original byte.
        if (slots.Count != 0 || !tree && original.All(b => b >= 0)) return false;

        // Trim only matching units. A moved tail can be logged as a deletion
        // on one page and an insertion on another, outside the user edit.
        int unit = column.Type == "nvarchar" ? 2 : 1;
        int startAt = 0, suffix = 0, common = Math.Min(oldSize, newSize);
        while (startAt < common && original[startAt] == final[startAt]) startAt++;
        startAt -= startAt % unit;
        while (suffix < common - startAt && original[^(suffix + 1)] == final[^(suffix + 1)]) suffix++;
        suffix -= suffix % unit;
        var oldRange = original[startAt..(oldSize - suffix)];
        var newRange = final.GetRange(startAt, newSize - suffix - startAt);
        if (oldRange.Any(b => b < 0) || newRange.Any(b => b < 0)) return false;
        earlier = oldImage;
        return BuildWrite(row, sql, column, baseOffset + startAt, Array.ConvertAll(oldRange, b => (byte)b),
            newRange.Select(b => (byte)b).ToArray(), out write, out delete);
    }

    private static bool Splice(List<int> bytes, int offset, ReadOnlySpan<byte> removed,
        byte[] inserted, int[] original)
    {
        if (offset < 0 || offset > bytes.Count - removed.Length ||
            bytes.Count - removed.Length + inserted.Length > 8040) return false;
        for (int i = 0; i < removed.Length; i++)
        {
            int value = bytes[offset + i];
            if (value < 0) original[~value] = removed[i];
            else if (value != removed[i]) return false;
        }
        bytes.RemoveRange(offset, removed.Length);
        bytes.InsertRange(offset, inserted.Select(b => (int)b));
        return true;
    }
}
