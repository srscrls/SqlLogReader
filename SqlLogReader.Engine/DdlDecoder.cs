using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;
using SqlLogReader.Core.Models;

namespace SqlLogReader.Engine;

public sealed record DdlOperation(LogRecord Row, string Action, string Kind, string ObjectName,
    string? Sql, string? Undo, string Recovery);

// Observed uncompressed SQL Server 2025 catalog layouts. Require object metadata
// for CREATE/DROP: a lone definition insert/delete can also be a partial ALTER.
public static class DdlDecoder
{
    private record ObjectRow(LogRecord Row, int Id, string Kind, string Name);
    private record Module(LogRecord Row, int Id, string? Text, string? Name, bool Qualified, bool OffRow);
    private const string Identifier = @"(?:\[(?:[^\]]|\]\])+\]|""(?:[^""]|"""")+""|[\p{L}_#@][\w@$#]*)";
    private static readonly Regex Header = new(
        @"\A\s*CREATE\s+PROC(?:EDURE)?\s+(?<name>(?:(?<schema>" + Identifier + @")\s*\.\s*)?" + Identifier + @")(?:\s|;|\(|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Encoding Unicode = new UnicodeEncoding(false, false, true);
    private static int Word(byte[] b, int i) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(i));
    private static int Number(byte[] b, int i) => BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(i));
    private static string Quote(string name) => "[" + name.Replace("]", "]]") + "]";

    public static DdlOperation[] Decode(IEnumerable<LogRecord> records)
    {
        var history = HistoricalTables.Resolve(records as IReadOnlyList<LogRecord> ?? records.ToArray());
        var trees = new ModuleFragments();
        var objects = new List<ObjectRow>();
        var modules = new List<Module>();
        var fragments = new Dictionary<(string?, string?, string?), RowModification>();
        var roots = new Dictionary<(int, string), string>();
        foreach (var r in history.Rows)
        {
            if (r.IsCompensation || r.TransactionId is null or "0000:00000000") continue;
            trees.Observe(r);
            if (r.Catalog == "sysobjvalues" && r.Context == "LCX_TEXT_MIX" &&
                r.Modification is { Offset: 14, OldBytes.Length: 0 } fragment)
                fragments[(r.TransactionId, r.PageId, r.SlotId)] = fragment;
            if (r.Context is not ("LCX_CLUSTERED" or "LCX_MARK_AS_GHOST") ||
                r.Operation is not ("LOP_INSERT_ROWS" or "LOP_DELETE_ROWS") ||
                r.Image is not { Length: >= 32 } b || Word(b, 0) != 0x30) continue;
            if (r.Catalog == "sysschobjs" && Word(b, 2) == 48 && b.Length > 56 &&
                Word(b, 48) == 12 && Word(b, 52) == 1 && Word(b, 54) == b.Length && b[18] == 32 &&
                b[17] is (byte)'P' or (byte)'U')
            {
                try
                {
                    var name = Quote(Unicode.GetString(b, 56, b.Length - 56));
                    if (r.ObjectSchema != null) name = Quote(r.ObjectSchema) + "." + name;
                    objects.Add(new(r, Number(b, 4), b[17] == 'P' ? "PROCEDURE" : "TABLE", name));
                }
                catch (DecoderFallbackException) { continue; }
            }
            if (r.Catalog != "sysobjvalues" || !ModuleFragments.IsDefinition(b)) continue;
            int id = Number(b, 5);
            bool offRow = (Word(b, 24) & 0x8000) != 0;
            string? text = null;
            if (!offRow) text = ReadText(b.AsSpan(32), Number(b, 28), r.DatabaseCodePage);
            else
            {
                var key = (id, Convert.ToHexString(b.AsSpan(32)));
                if (r.Operation == "LOP_DELETE_ROWS") roots.Remove(key, out text);
                else
                {
                    var data = ReadFragments(b, r.TransactionId, fragments, trees);
                    if (data != null) text = ReadText(data, Number(b, 28), r.DatabaseCodePage);
                    if (text != null) roots[key] = text;
                }
            }
            var header = text == null ? null : Header.Match(text);
            modules.Add(new(r, id, header?.Success == true ? text : null,
                header?.Success == true ? header.Groups["name"].Value : null, header?.Groups["schema"].Success == true, offRow));
        }

        var result = new List<DdlOperation>();
        foreach (var table in objects.Where(o => o.Kind == "TABLE"))
        {
            bool create = table.Row.Operation == "LOP_INSERT_ROWS";
            if (history.Tables.TryGetValue(table.Row.Lsn, out var schema))
            {
                string drop = $"DROP TABLE {table.Name};";
                var restore = create ? null : schema.Restore(history.Rows);
                result.Add(new(table.Row, create ? "CREATE" : "DROP", table.Kind, table.Name,
                    create ? schema.Sql : drop, create ? drop : restore ?? schema.Sql,
                    create ? "Schema recovered" : restore == null ? "Schema only (row history incomplete)" :
                    $"Schema and {schema.Count} {(schema.Count == 1 ? "row" : "rows")}"));
                continue;
            }
            result.Add(new(table.Row, create ? "CREATE" : "DROP", table.Kind, table.Name,
                !create && table.Row.ObjectSchema != null ? $"DROP TABLE {table.Name};" : null,
                null, "Object metadata only"));
        }
        var procedures = objects.Where(o => o.Kind == "PROCEDURE").ToLookup(o => o.Id);
        foreach (var group in modules.GroupBy(m => (m.Id, m.Row.TransactionId)))
        {
            var pair = group.ToArray();
            var first = pair[0];
            var last = pair[^1];
            var known = procedures[first.Id];
            var obj = known.FirstOrDefault(o => o.Row.TransactionId == first.Row.TransactionId);
            bool alter = pair.Length == 2 && first.Row.Operation == "LOP_DELETE_ROWS" &&
                         last.Row.Operation == "LOP_INSERT_ROWS" && obj == null;
            if (!alter && (pair.Length != 1 || obj?.Row.Operation != first.Row.Operation)) continue;
            string? name = last.Qualified ? last.Name : first.Qualified ? first.Name :
                obj?.Name ?? last.Name ?? first.Name ?? known.FirstOrDefault()?.Name;
            if (name == null) continue;
            bool create = !alter && first.Row.Operation == "LOP_INSERT_ROWS";
            string action = alter ? "ALTER" : create ? "CREATE" : "DROP";
            string? drop = obj?.Row.ObjectSchema != null || first.Qualified ? $"DROP PROCEDURE {name};" : null;
            string? sql = alter ? AsAlter(last.Text) : create ? first.Text : drop;
            string? undo = alter ? AsAlter(first.Text) : create ? drop : first.Text;
            string recovery = sql != null && undo != null ? "Recovered" :
                pair.Any(m => m.OffRow && m.Text == null) ? "Incomplete LOB" : "Encrypted or unsupported";
            result.Add(new(first.Row, action, "PROCEDURE", name, sql, undo, recovery));
        }
        return result.OrderBy(o => o.Row.Lsn, StringComparer.Ordinal).ToArray();
    }

    private static string? AsAlter(string? text) => text == null ? null : "ALTER" + text.TrimStart()[6..];

    internal static string? ReadText(ReadOnlySpan<byte> bytes, int format, int? page)
    {
        try
        {
            var encoding = format switch
            {
                0 => Unicode,
                2 when page == 65001 => new UTF8Encoding(false, true),
                2 when page is > 0 => CodePagesEncodingProvider.Instance.GetEncoding(page.Value,
                    EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback),
                _ => null
            };
            return encoding?.GetString(bytes);
        }
        catch (DecoderFallbackException) { return null; }
    }

    // LOB pointers list cumulative byte counts followed by page/file/slot.
    // Never substitute a current page or fragments belonging to another transaction.
    private static byte[]? ReadFragments(byte[] root, string transaction,
        Dictionary<(string?, string?, string?), RowModification> fragments, ModuleFragments trees)
    {
        using var buffer = new MemoryStream();
        foreach (var (page, slot, end) in trees.Pointers(root, transaction))
        {
            if (!fragments.TryGetValue((transaction, page, slot), out var fragment) ||
                end != buffer.Length + fragment.NewBytes.Length) return null;
            buffer.Write(fragment.NewBytes);
        }
        return buffer.Length == 0 ? null : buffer.ToArray();
    }
}
