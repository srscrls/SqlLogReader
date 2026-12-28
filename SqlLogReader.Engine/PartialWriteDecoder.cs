using System.Text.Json;
using SqlLogReader.Core.Models;

namespace SqlLogReader.Engine;

public static partial class RowDecoder
{
    // A single .WRITE can log several changes even within one TEXT_MIX slot.
    // Bound the group by the previous base/index change in this transaction.
    private static List<LogRecord> Patches(LogRecord row, IEnumerable<LogRecord> transaction)
    {
        var patches = new List<LogRecord>();
        long previous = 0;
        foreach (var record in transaction)
        {
            if (ReferenceEquals(record, row)) break;
            if ((record.Context is "LCX_TEXT_MIX" or "LCX_TEXT_TREE") && (record.IsUpdate || record.Operation is "LOP_INSERT_ROWS" or "LOP_DELETE_ROWS"))
                patches.Add(record);
            else if ((record.Context is "LCX_CLUSTERED" or "LCX_HEAP" or "LCX_INDEX_LEAF" or "LCX_MARK_AS_GHOST")
                && (record.IsUpdate || record.Operation is "LOP_INSERT_ROWS" or "LOP_DELETE_ROWS"))
            {
                patches.Clear();
                previous = record.LobSequence ?? 0;
            }
        }
        if (row.LobSequence is long total && total - previous != patches.Count) return [];
        return patches;
    }

    private static bool TryPartialWrite(LogRecord row, IEnumerable<LogRecord> transaction, byte[] image, TreeHistory trees,
        out LogRecord write, out byte[] earlier, out string? delete)
    {
        write = row;
        earlier = image;
        delete = null;
        if (!row.HasChanges || row is not { Context: "LCX_CLUSTERED" or "LCX_HEAP",
                QualifiedTable: not null, Columns: { } columns } ||
            !columns.Any(c => c.PrimaryKeyOrdinal > 0)) return false;

        var fragments = Patches(row, transaction);
        if (fragments.Count == 0) return false;
        if (row.Operation == "LOP_MODIFY_COLUMNS" || row.Modification?.Size > 2)
            return TryMappedWrite(row, fragments, image, trees, out write, out earlier, out delete);

        if (row.Modification is not { Size: 1 or 2 } version ||
            version.OldBytes.Length != version.Size || version.NewBytes.Length != version.Size ||
            version.Offset < 0 || version.Offset > image.Length - version.Size ||
            !image.AsSpan(version.Offset, version.Size).SequenceEqual(version.NewBytes) ||
            version.NewBytes[^1] != version.OldBytes[^1] + 1) return false;

        var ranges = new Dictionary<(string Page, string Slot), (int Start, int End)>();
        int totalLength = 0;
        bool tree = false;
        var sql = new InsertSqlBuilder();
        ColumnLayout? target = null;
        Parse(image, columns, sql, out _, row, null, true, (column, start, end) =>
        {
            // The first write can also change the flags at +3. Subsequent
            // writes may log only the incremented version byte at +4.
            if (start + 5 - version.Size != version.Offset) return;
            target = column;
            tree = image[start + 2] != 0;
            if (tree) return;
            int previous = 0;
            for (int pos = start + 12; pos < end; pos += 12)
            {
                int limit = BitConverter.ToInt32(image, pos);
                Require(limit > previous && limit - previous <= 8040, "Invalid MAX fragment length.");
                var page = $"{BitConverter.ToUInt16(image, pos + 8):x4}:{BitConverter.ToUInt32(image, pos + 4):x8}";
                string slot = BitConverter.ToUInt16(image, pos + 10).ToString();
                Require(ranges.TryAdd((page, slot), (previous, limit)), "Duplicate MAX fragment.");
                previous = limit;
            }
            totalLength = previous;
        });
        if (target == null) return false;
        if (tree) return TryMappedWrite(row, fragments, image, trees, out write, out earlier, out delete);
        if (fragments.Any(r => r.Context != "LCX_TEXT_MIX")) return false;
        int offset = -1;
        using var oldData = new MemoryStream();
        using var newData = new MemoryStream();
        foreach (var fragment in fragments)
        {
            if (fragment is not { Operation: "LOP_MODIFY_ROW", IsCompensation: false,
                    PageId: { } page, SlotId: { } slot,
                    Modification: { Offset: >= 14, Size: > 0 } part } ||
                fragment.TableName != row.TableName || fragment.IndexId != row.IndexId ||
                part.Size != part.OldBytes.Length || part.Size != part.NewBytes.Length ||
                !ranges.TryGetValue((page, slot), out var range)) return false;

            int local = part.Offset - 14;
            if (local > range.End - range.Start - part.Size) return false;
            int position = range.Start + local;
            if (offset < 0) offset = position;
            if (position != offset + oldData.Length) return false;
            oldData.Write(part.OldBytes);
            newData.Write(part.NewBytes);
        }

        // Full replacements belong to the decoder that can also undo DELETE.
        if (oldData.Length >= totalLength) return false;
        byte[] oldBytes = oldData.ToArray(), newBytes = newData.ToArray();
        if (oldBytes.AsSpan().SequenceEqual(newBytes)) return false;
        earlier = image.ToArray();
        version.OldBytes.CopyTo(earlier, version.Offset);
        return BuildWrite(row, sql, target, offset, oldBytes, newBytes, out write, out delete);
    }

    private static bool BuildWrite(LogRecord row, InsertSqlBuilder sql, ColumnLayout target, int offset,
        byte[] oldBytes, byte[] newBytes, out LogRecord write, out string? delete)
    {
        write = row;
        delete = null;
        string table = row.QualifiedTable!;
        int unit = target.Type == "nvarchar" ? 2 : 1;
        if (offset % unit != 0 || oldBytes.Length % unit != 0 || newBytes.Length % unit != 0) return false;
        string before = target.Decode(oldBytes);
        string after = target.Decode(newBytes);
        if (target.Text())
        {
            var encoding = unit == 2 ? Unicode : ColumnCodec.Ansi(target);
            if (before.Any(char.IsControl) || after.Any(char.IsControl) ||
                before.Contains("$(") || after.Contains("$(") ||
                !encoding.GetBytes(before).AsSpan().SequenceEqual(oldBytes) ||
                !encoding.GetBytes(after).AsSpan().SequenceEqual(newBytes)) return false;
        }
        string Display(string value) => target.Text() ? JsonSerializer.Serialize(value) : value;
        offset /= unit;
        int length = oldBytes.Length / unit;
        int replacementLength = newBytes.Length / unit;
        delete = sql.Delete(table);
        write = row with
        {
            DecodeStatus = "Partial",
            Details = $"Changed range only. {target.Name} offset {offset}, length {length} to {replacementLength}. Full value unavailable.",
            Values = [new(target.Name, target.Type, Display(before), Display(after))],
            CommandSql = sql.Write(table, target.Name, target.Literal(after, newBytes), offset, length),
            UndoSql = sql.Write(table, target.Name, target.Literal(before, oldBytes), offset, replacementLength)
        };
        return true;
    }
}
