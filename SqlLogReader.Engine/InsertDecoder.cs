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
                ? "No usable row image. Try increasing the row limit to include an earlier INSERT."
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

    private static Encoding VarcharEncoding(ColumnLayout column)
    {
        if (column.CodePage == 65001) return new UTF8Encoding(false, true);
        if (column.CodePage is int page && page > 0 &&
            CodePagesEncodingProvider.Instance.GetEncoding(page,
                EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback) is Encoding encoding)
            return encoding;
        throw new InvalidDataException($"Missing or unsupported code page for {column.Name}.");
    }

    private static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidDataException(message);
    }

    private static DecodedValue[] Compare(IReadOnlyList<ColumnLayout> columns, string[]? before, string[]? after) =>
        columns.Select((c, i) => new DecodedValue(c.Name, c.Type, before?[i], after?[i])).ToArray();

    private static string Parse(byte[] data, IReadOnlyList<ColumnLayout> columns, InsertSqlBuilder sql, out string[] values,
        LogRecord row, TextLobHistory? history, bool historical, Action<ColumnLayout, int, int>? inspectRoot = null)
    {
        values = new string[columns.Count];
        int Word(int offset)
        {
            Require(offset >= 0 && offset <= data.Length - 2, "Truncated record.");
            return BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset));
        }

        Require(data.Length >= 7 && data[0] is 0x10 or 0x30 && data[1] == 0,
            "Expected an ordinary uncompressed, unversioned primary record.");
        int fixedEnd = Word(2);
        Require(fixedEnd >= 4 && Word(fixedEnd) == columns.Count, "Column count or header mismatch.");
        int bitmap = fixedEnd + 2;
        int offsets = bitmap + (columns.Count + 7) / 8;
        Require(offsets <= data.Length, "Truncated null bitmap.");
        int stored = 0;
        if (data[0] == 0x30)
        {
            stored = Word(offsets);
            offsets += 2;
        }
        int start = offsets + stored * 2;
        Require(start <= data.Length, "Truncated variable offset array.");
        int position = 4, variable = 0;
        var output = new StringBuilder();
        for (int i = 0; i < columns.Count; i++)
        {
            var col = columns[i];
            Require(col.Ordinal == i + 1, "Non-contiguous column IDs.");
            bool missing = (data[bitmap + i / 8] & (1 << (i % 8))) != 0;
            Require(!missing || col.Nullable, "Unexpected NULL in a required column.");
            string value = "NULL";
            if (col.Type is "nvarchar" or "varchar" or "varbinary")
            {
                bool maxText = col.Size == -1 && col.Type is "varchar" or "nvarchar";
                // Trailing zero-byte values can omit offsets. The bitmap distinguishes NULL from empty.
                int end = variable < stored ? Word(offsets + 2 * variable) : start;
                variable++;
                bool external = (end & 0x8000) != 0;
                end &= 0x7fff;
                Require(end >= start && end <= data.Length && (maxText || (!external && col.Size > 0 && end - start <= col.Size)),
                    "Invalid variable offset or off-row value.");
                Require(!missing || end == start, "Unexpected data for NULL column.");
                ReadOnlySpan<byte> bytes = data.AsSpan(start, end - start);
                if (external && inspectRoot != null)
                {
                    Require(!missing && col.PrimaryKeyOrdinal == 0 && bytes.Length >= 24 &&
                        (bytes.Length - 12) % 12 == 0 && Word(start) == 4 && bytes[2] == 0,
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
                    value = col.Type switch
                    {
                        "nvarchar" => Unicode.GetString(bytes),
                        "varchar" => VarcharEncoding(col).GetString(bytes),
                        _ => "0x" + Convert.ToHexString(bytes)
                    };
                sql.Add(col, missing ? null : value, bytes);
                if (!missing && col.Type is ("nvarchar" or "varchar"))
                    value = JsonSerializer.Serialize(value);
                start = end;
            }
            else
            {
                int size = col.Type switch
                {
                    "tinyint" => 1, "smallint" => 2, "int" => 4, "bigint" => 8,
                    "uniqueidentifier" => 16,
                    _ => throw new InvalidDataException($"Unsupported type {col.Type} ({col.Name}).")
                };
                Require(size == col.Size && position + size <= fixedEnd, "Fixed column layout mismatch.");
                var span = data.AsSpan(position, size);
                if (!missing)
                    value = size switch
                    {
                        1 => span[0].ToString(System.Globalization.CultureInfo.InvariantCulture),
                        2 => BinaryPrimitives.ReadInt16LittleEndian(span).ToString(System.Globalization.CultureInfo.InvariantCulture),
                        4 => BinaryPrimitives.ReadInt32LittleEndian(span).ToString(System.Globalization.CultureInfo.InvariantCulture),
                        8 => BinaryPrimitives.ReadInt64LittleEndian(span).ToString(System.Globalization.CultureInfo.InvariantCulture),
                        _ => new Guid(span).ToString()
                    };
                sql.Add(col, missing ? null : value, span);
                position += size;
            }
            values[i] = value;
            output.AppendLine($"{col.Name} ({col.Type}) = {value}");
        }
        Require(position == fixedEnd && stored <= variable && start == data.Length,
            "Record length or column layout mismatch.");
        return output.ToString();
    }
}
