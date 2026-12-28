using System.Text.Json;
using SqlLogReader.Core.Models;

namespace SqlLogReader.Engine;

public static partial class RowDecoder
{
    // SQL Server 2025 logs each observed same-size .WRITE as a TEXT_MIX
    // patch followed by a version change in the owning row's direct root.
    private static bool TryPartialWrite(LogRecord row, LogRecord fragment, byte[] image,
        out LogRecord write, out byte[] earlier, out string? delete)
    {
        write = row;
        earlier = image;
        delete = null;
        if (row is not { Operation: "LOP_MODIFY_ROW", Context: "LCX_CLUSTERED" or "LCX_HEAP",
                QualifiedTable: { } table, Columns: { } columns,
                Modification: { Size: 1 or 2 } version } ||
            !columns.Any(c => c.PrimaryKeyOrdinal > 0) ||
            fragment is not { Operation: "LOP_MODIFY_ROW", Context: "LCX_TEXT_MIX", IsCompensation: false,
                Modification: { Offset: >= 14, Size: > 0 } patch } ||
            fragment.TransactionId != row.TransactionId || fragment.TableName != row.TableName ||
            fragment.IndexId != row.IndexId || patch.Size != patch.OldBytes.Length ||
            patch.Size != patch.NewBytes.Length || patch.OldBytes.AsSpan().SequenceEqual(patch.NewBytes) ||
            version.OldBytes.Length != version.Size || version.NewBytes.Length != version.Size ||
            version.Offset < 0 || version.Offset > image.Length - version.Size ||
            !image.AsSpan(version.Offset, version.Size).SequenceEqual(version.NewBytes) ||
            version.NewBytes[^1] != version.OldBytes[^1] + 1) return false;

        var sql = new InsertSqlBuilder();
        ColumnLayout? target = null;
        int offset = 0;
        Parse(image, columns, sql, out _, row, null, true, (column, start, end) =>
        {
            // The first write can also change the flags at +3. Subsequent
            // writes may log only the incremented version byte at +4.
            if (start + 5 - version.Size != version.Offset) return;
            // Leave complete replacements to the full-value decoder, which
            // can also recover the DELETE undo from the replacement bytes.
            if (patch.Size >= BitConverter.ToInt32(image, end - 12)) return;
            int previous = 0;
            for (int pos = start + 12; pos < end; pos += 12)
            {
                int limit = BitConverter.ToInt32(image, pos);
                Require(limit > previous && limit - previous <= 8040, "Invalid MAX fragment length.");
                var page = $"{BitConverter.ToUInt16(image, pos + 8):x4}:{BitConverter.ToUInt32(image, pos + 4):x8}";
                if (fragment.PageId == page && fragment.SlotId == BitConverter.ToUInt16(image, pos + 10).ToString())
                {
                    int local = patch.Offset - 14;
                    Require(target == null && local <= limit - previous - patch.Size, "Invalid partial MAX patch.");
                    offset = previous + local;
                    target = column;
                }
                previous = limit;
            }
        });
        if (target == null) return false;
        int unit = target.Type == "nvarchar" ? 2 : 1;
        if (offset % unit != 0 || patch.Size % unit != 0) return false;
        string before = target.Decode(patch.OldBytes);
        string after = target.Decode(patch.NewBytes);
        if (target.Text())
        {
            var encoding = unit == 2 ? Unicode : ColumnCodec.Ansi(target);
            if (before.Any(char.IsControl) || after.Any(char.IsControl) ||
                before.Contains("$(") || after.Contains("$(") ||
                !encoding.GetBytes(before).AsSpan().SequenceEqual(patch.OldBytes) ||
                !encoding.GetBytes(after).AsSpan().SequenceEqual(patch.NewBytes)) return false;
        }
        string Display(string value) => target.Text() ? JsonSerializer.Serialize(value) : value;
        offset /= unit;
        int length = patch.Size / unit;
        earlier = image.ToArray();
        version.OldBytes.CopyTo(earlier, version.Offset);
        delete = sql.Delete(table);
        write = row with
        {
            DecodeStatus = "Partial",
            Details = $"Changed range only. {target.Name} offset {offset}, length {length}. Full value unavailable.",
            Values = [new(target.Name, target.Type, Display(before), Display(after))],
            CommandSql = sql.Write(table, target.Name, target.Literal(after, patch.NewBytes), offset, length),
            UndoSql = sql.Write(table, target.Name, target.Literal(before, patch.OldBytes), offset, length)
        };
        return true;
    }
}
