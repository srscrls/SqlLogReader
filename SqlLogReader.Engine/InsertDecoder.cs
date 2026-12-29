using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using SqlLogReader.Core.Models;

namespace SqlLogReader.Engine;

public static class InsertDecoder
{
    public static LogRecord Decode(LogRecord record) =>
        record.Operation == "LOP_INSERT_ROWS" ? RowDecoder.Decode(record) : record;
}

public static partial class RowDecoder
{
    private static readonly Encoding Unicode = new UnicodeEncoding(false, false, true);

    public static LogRecord Decode(LogRecord record) => Decode(record, null);

    private static LogRecord Decode(LogRecord record, TextLobHistory? history)
    {
        if (record.IsUpdate && !record.HasChanges)
            return SkipUpdate(record, "Missing or unsupported modification data.");
        if (record.IsUpdate)
            return SkipUpdate(record, record.Context is "LCX_HEAP" or "LCX_CLUSTERED"
                ? record.CurrentImageError ?? (record.Columns == null
                    ? "No supported row layout. Check metadata visibility, index type and compression."
                    : "No usable row image. Include an earlier INSERT, a later DELETE or the latest changes to this page.")
                : "Not a heap or clustered data row.");
        if (record.Operation is not ("LOP_INSERT_ROWS" or "LOP_DELETE_ROWS")) return record;
        bool deleting = record.Operation == "LOP_DELETE_ROWS";
        LogRecord Skip(string reason) => record with { DecodeStatus = "Skipped", Details = reason };
        if (record.Context is not ("LCX_HEAP" or "LCX_CLUSTERED") &&
            !(deleting && record.Context == "LCX_MARK_AS_GHOST"))
            return Skip("Not a heap or clustered data row.");
        if (record.Image is not { Length: > 0 } bytes) return Skip("Missing RowLog Contents 0.");
        if (record.Columns is not { Count: > 0 } columns)
            return Skip("No supported current layout. Check metadata visibility, compression and index type.");
        try
        {
            var sql = new InsertSqlBuilder();
            var details = Parse(bytes, columns, sql, out var values, record, history, deleting);
            var insert = sql.Insert(record.QualifiedTable, restoreIdentity: deleting);
            var delete = sql.Delete(record.QualifiedTable);
            return record with
            {
                Details = details, DecodeStatus = "Decoded",
                Values = Compare(columns, deleting ? values : null, deleting ? null : values),
                CommandSql = deleting ? delete : insert,
                UndoSql = deleting ? insert : delete
            };
        }
        catch (InvalidDataException ex) { return Skip(ex.Message); }
        catch (DecoderFallbackException) { return Skip("Invalid text for the column encoding."); }
    }

    private static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidDataException(message);
    }

    private static DecodedValue[] Compare(IReadOnlyList<ColumnLayout> columns, string[]? before, string[]? after) =>
        columns.Select((c, i) => new DecodedValue(c.Name, c.Type, before?[i], after?[i])).ToArray();

    internal static string Parse(byte[] data, IReadOnlyList<ColumnLayout> columns, InsertSqlBuilder sql, out string[] values,
        LogRecord row, TextLobHistory? history, bool historical, Action<ColumnLayout, int, int>? inspectRoot = null)
    {
        values = new string[columns.Count];
        int Word(int offset)
        {
            Require(offset >= 0 && offset <= data.Length - 2, "Truncated record.");
            return BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset));
        }

        var layout = columns[0].Storage;
        bool versioned = data.Length > 0 && (data[0] & 0x40) != 0;
        int dataEnd = data.Length - (versioned ? 14 : 0);
        Require(dataEnd >= 7 && data[0] is 0x10 or 0x30 or 0x50 or 0x70 && data[1] == 0,
            "Expected an ordinary uncompressed primary record.");
        int count = layout?.ColumnCount ?? columns.Count;
        int fixedEnd = Word(2);
        Require(fixedEnd >= 4 && count >= columns.Count && Word(fixedEnd) == count, "Column count or header mismatch.");
        int bitmap = fixedEnd + 2;
        int offsets = bitmap + (count + 7) / 8;
        Require(offsets <= dataEnd, "Truncated null bitmap.");
        int stored = 0;
        if ((data[0] & 0x20) != 0)
        {
            stored = Word(offsets);
            offsets += 2;
        }
        int start = offsets + stored * 2;
        Require(start <= dataEnd, "Truncated variable offset array.");
        int variableStart = start;
        if (layout != null)
        {
            Require(stored <= layout.VariableCount, "Too many variable slots.");
            int previous = start;
            for (int j = 0; j < stored; j++)
            {
                int limit = Word(offsets + j * 2) & 0x7fff;
                Require(previous <= limit && limit <= dataEnd, "Invalid physical offset array.");
                previous = limit;
            }
            Require(previous == dataEnd, "Physical record length mismatch.");
        }
        int position = 4, variable = 0, bits = 0, bitPosition = 0;
        var output = new StringBuilder();
        for (int i = 0; i < columns.Count; i++)
        {
            var col = columns[i];
            var physical = col.Storage;
            int nullIndex = physical == null ? i : physical.NullBit - 1;
            Require(layout == null ? physical == null && col.Ordinal == i + 1 :
                physical != null && physical.ColumnCount == count && nullIndex >= 0 && nullIndex < count,
                "Incomplete physical column metadata.");
            bool missing = (data[bitmap + nullIndex / 8] & (1 << (nullIndex % 8))) != 0;
            Require(!missing || col.Nullable, "Unexpected NULL in a required column.");
            string value = "NULL";
            if (col.Variable())
            {
                if (physical != null)
                {
                    variable = -physical.Offset - 1;
                    Require(variable >= 0 && variable < physical.VariableCount, "Invalid physical variable slot.");
                    start = variable == 0 ? variableStart : variable >= stored ? dataEnd :
                        Word(offsets + 2 * (variable - 1)) & 0x7fff;
                }
                bool maxValue = col.Size == -1;
                // Trailing zero-byte values can omit offsets. The bitmap distinguishes NULL from empty.
                int end = variable < stored ? Word(offsets + 2 * variable) : start;
                variable++;
                bool external = (end & 0x8000) != 0;
                end &= 0x7fff;
                Require(end >= start && end <= dataEnd && (maxValue || (!external && col.Size > 0 && end - start <= col.Size)),
                    "Invalid variable offset or off-row value.");
                Require(!missing || end == start, "Unexpected data for NULL column.");
                ReadOnlySpan<byte> bytes = data.AsSpan(start, end - start);
                if (external && inspectRoot != null)
                {
                    Require(!missing && col.PrimaryKeyOrdinal == 0 && bytes.Length >= 24 &&
                        (bytes.Length - 12) % 12 == 0 && Word(start) == 4 && bytes[2] <= 2,
                        "Unsupported MAX root.");
                    inspectRoot(col, start, end);
                    start = end;
                    continue;
                }
                if (external)
                {
                    if (missing || history == null) throw new InvalidDataException("Missing MAX value history.");
                    bytes = history.Resolve(row, bytes, historical);
                }
                if (!missing)
                    value = col.Decode(bytes);
                sql.Add(col, missing ? null : value, bytes);
                if (!missing && col.Type is ("nvarchar" or "varchar"))
                    value = JsonSerializer.Serialize(value);
                start = end;
            }
            else
            {
                int size = col.Width();
                Require(size > 0, $"Unsupported type {col.Type} ({col.Name}).");
                int offset = position, bit = 0;
                if (physical != null)
                {
                    offset = physical.Offset;
                    bit = physical.BitPosition;
                    Require(offset >= 4 && offset <= fixedEnd - size && bit is >= 0 and <= 7,
                        $"Invalid physical location for {col.Name}.");
                }
                else if (col.Type == "bit")
                {
                    bit = bits++ % 8;
                    if (bit == 0) bitPosition = position++;
                    offset = bitPosition;
                }
                else position += size;
                Require(size == col.Size && position <= fixedEnd, "Fixed column layout mismatch.");
                var span = data.AsSpan(offset, size);
                if (!missing) value = col.Decode(span, bit);
                sql.Add(col, missing ? null : value, span);
                if (!missing && col.Text()) value = JsonSerializer.Serialize(value);
            }
            values[i] = value;
            output.AppendLine($"{col.Name} ({col.Type}) = {value}");
        }
        Require(layout != null || (position == fixedEnd && stored <= variable && start == dataEnd),
            "Record length or column layout mismatch.");
        return output.ToString();
    }
}
