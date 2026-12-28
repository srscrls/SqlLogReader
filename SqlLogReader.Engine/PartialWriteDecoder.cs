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
                Modification: { Size: 2, OldBytes.Length: 2, NewBytes.Length: 2 } version } ||
            !columns.Any(c => c.PrimaryKeyOrdinal > 0) ||
            fragment is not { Operation: "LOP_MODIFY_ROW", Context: "LCX_TEXT_MIX", IsCompensation: false,
                Modification: { Offset: >= 14, Size: > 0 } patch } ||
            fragment.TransactionId != row.TransactionId || fragment.TableName != row.TableName ||
            fragment.IndexId != row.IndexId || patch.Size != patch.OldBytes.Length ||
            patch.Size != patch.NewBytes.Length || patch.OldBytes.AsSpan().SequenceEqual(patch.NewBytes) ||
            version.Offset < 0 || version.Offset > image.Length - 2 ||
            !image.AsSpan(version.Offset, 2).SequenceEqual(version.NewBytes) ||
            version.NewBytes[1] != version.OldBytes[1] + 1) return false;

        var sql = new InsertSqlBuilder();
        ColumnLayout? target = null;
        int offset = 0;
        Parse(image, columns, sql, out _, row, null, true, (column, start, end) =>
        {
            if (start + 3 != version.Offset) return;
            int previous = 0;
            for (int pos = start + 12; pos < end; pos += 12)
            {
                int limit = BitConverter.ToInt32(image, pos);
                Require(limit > previous && limit - previous <= 8040, "Invalid MAX fragment length.");
                var page = $"{BitConverter.ToUInt16(image, pos + 8):x4}:{BitConverter.ToUInt32(image, pos + 4):x8}";
                if (fragment.PageId == page && fragment.SlotId == BitConverter.ToUInt16(image, pos + 10).ToString())
                {
                    int local = patch.Offset - 14;
                    Require(target == null && local <= limit - previous - patch.Size &&
                        patch.Size < BitConverter.ToInt32(image, end - 12), "Invalid partial MAX patch.");
                    offset = previous + local;
                    target = column;
                }
                previous = limit;
            }
        });
        if (target == null || target.Type == "varbinary") return false;
        int unit = target.Type == "nvarchar" ? 2 : 1;
        if (offset % unit != 0 || patch.Size % unit != 0) return false;
        var encoding = unit == 2 ? Unicode : ColumnCodec.Ansi(target);
        string before = encoding.GetString(patch.OldBytes);
        string after = encoding.GetString(patch.NewBytes);
        if (before.Any(char.IsControl) || after.Any(char.IsControl) ||
            before.Contains("$(") || after.Contains("$(") ||
            !encoding.GetBytes(before).AsSpan().SequenceEqual(patch.OldBytes) ||
            !encoding.GetBytes(after).AsSpan().SequenceEqual(patch.NewBytes)) return false;
        offset /= unit;
        int length = patch.Size / unit;
        earlier = image.ToArray();
        version.OldBytes.CopyTo(earlier, version.Offset);
        delete = sql.Delete(table);
        write = row with
        {
            DecodeStatus = "Partial",
            Details = $"Changed range only. {target.Name} offset {offset}, length {length}. Full value unavailable.",
            Values = [new(target.Name, target.Type, JsonSerializer.Serialize(before), JsonSerializer.Serialize(after))],
            CommandSql = sql.Write(table, target.Name, after, offset, length),
            UndoSql = sql.Write(table, target.Name, before, offset, length)
        };
        return true;
    }
}
