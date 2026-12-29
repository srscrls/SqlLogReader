using System.Buffers.Binary;
using System.Text;
using SqlLogReader.Core.Models;

namespace SqlLogReader.Engine;

// Uncompressed SQL Server 2025 catalogue records. Use a single DROP transaction:
// deleted syscolpars rows include finalized default IDs and identity properties.
internal sealed partial record HistoricalTables(IReadOnlyList<LogRecord> Rows, Dictionary<string, HistoricalTables.Schema> Tables)
{
    internal sealed record Index(long Allocation, int Id, string Name);
    internal sealed record Schema(string Sql, string Name, ColumnLayout[] Columns, Index[] Indexes,
        long Count, string? Start, LogRecord Drop)
    {
        public string? Restore(IReadOnlyList<LogRecord> rows)
        {
            if (Start == null || Drop.FilteredHistory) return null;
            var images = new Dictionary<(string, string), byte[]>();
            try
            {
                foreach (var row in rows)
                {
                    if (row.AllocationId != Indexes[0].Allocation || !Within(row.Lsn, Start, Drop.Lsn)) continue;
                    if (row.Operation is "LOP_DELETE_SPLIT" or "LOP_FORMAT_PAGE" && images.Keys.Any(k => k.Item1 == row.PageId))
                        return null;
                    if (!row.IsUpdate && row.Operation is not ("LOP_INSERT_ROWS" or "LOP_DELETE_ROWS")) continue;
                    if (row.Context is "LCX_INDEX_INTERIOR" or "LCX_PFS" or "LCX_IAM" or "LCX_GAM" or "LCX_SGAM") continue;
                    if (row.IsCompensation || row.TransactionStatus != "Committed" ||
                        row.PageId == null || row.SlotId == null || row.Context is not ("LCX_CLUSTERED" or "LCX_HEAP" or "LCX_MARK_AS_GHOST"))
                        return null;
                    var key = (row.PageId, row.SlotId);
                    if (row.Operation == "LOP_INSERT_ROWS")
                    {
                        if (row.Image == null || !images.TryAdd(key, row.Image)) return null;
                    }
                    else if (!images.Remove(key, out var before)) return null;
                    else if (row.IsUpdate)
                    {
                        if (!row.HasChanges) return null;
                        images[key] = RowDecoder.ApplyChanges(row, before, false);
                    }
                }
                if (images.Count != Count) return null;
                var script = new StringBuilder(Sql);
                foreach (var image in images.Values)
                {
                    var builder = new InsertSqlBuilder();
                    RowDecoder.Parse(image, Columns, builder, out _, Drop, null, true);
                    script.Append("\n").Append(builder.Insert(Name, restoreIdentity: true));
                }
                return script.ToString();
            }
            catch (Exception e) when (e is InvalidDataException or DecoderFallbackException) { return null; }
        }
    }

    private static bool Within(string lsn, string? start, string end) =>
        (start == null || string.CompareOrdinal(lsn, start) > 0) && string.CompareOrdinal(lsn, end) < 0;
    private static int I(byte[] b, int at) => BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(at));
    private static long L(byte[] b, int at) => BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(at));
    private static short S(byte[] b, int at) => BinaryPrimitives.ReadInt16LittleEndian(b.AsSpan(at));
    private static readonly Encoding Unicode = new UnicodeEncoding(false, false, true);
    private static string Q(string name) => "[" + name.Replace("]", "]]") + "]";
    private static void Check(bool ok)
    {
        if (!ok) throw new InvalidDataException("Incomplete or unsupported historical catalogue.");
    }

    private static string Name(byte[] b, int countOffset)
    {
        int count = S(b, countOffset);
        int start = countOffset + 2 + 2 * count;
        int end = S(b, countOffset + 2);
        Check(count is 1 or 2 && end > start && end <= b.Length && end - start <= 256);
        string name = Unicode.GetString(b, start, end - start);
        Check(!name.Contains('\0'));
        return name;
    }

    private static bool IsTable(byte[] b) => b.Length > 56 && S(b, 0) == 48 && S(b, 2) == 48 &&
        b[17] == 'U' && b[18] == ' ' && S(b, 48) == 12 && S(b, 52) == 1 && S(b, 54) == b.Length;

    public static HistoricalTables Resolve(IReadOnlyList<LogRecord> rows)
    {
        var tables = new Dictionary<string, Schema>();
        var catalog = rows.Where(r => r.Catalog != null && !r.IsCompensation && r.TransactionId != null &&
            r.Context is "LCX_CLUSTERED" or "LCX_MARK_AS_GHOST" && r.Image is { Length: >= 8 }).ToArray();
        var deletes = catalog.Where(r => r.Operation == "LOP_DELETE_ROWS").ToLookup(r => r.TransactionId);
        var creates = catalog.Where(r => r.Catalog == "sysschobjs" && r.Operation == "LOP_INSERT_ROWS" &&
            IsTable(r.Image!)).ToLookup(r => I(r.Image!, 4));
        LogRecord[]? output = null;
        foreach (var drop in catalog.Where(r => r.Catalog == "sysschobjs" && r.Operation == "LOP_DELETE_ROWS" &&
            r.TransactionStatus == "Committed" && r.ObjectSchema != null && IsTable(r.Image!)))
        {
            try
            {
                var obj = drop.Image!;
                int id = I(obj, 4);
                var create = creates[id].LastOrDefault(r => r.TransactionStatus == "Committed" &&
                    r.ObjectSchema == drop.ObjectSchema && Within(r.Lsn, null, drop.Lsn) && Name(r.Image!, 52) == Name(obj, 52));
                // A later schema cannot safely describe earlier DML across a column or index change.
                if (catalog.Any(r => r.TransactionId != drop.TransactionId && r.TransactionId != create?.TransactionId &&
                    Within(r.Lsn, create?.Lsn, drop.Lsn) && r.Catalog is "syscolpars" or "sysidxstats" or "sysiscols" &&
                    I(r.Image!, 4) == id)) continue;
                var metadata = deletes[drop.TransactionId].ToLookup(r => r.Catalog!, r => r.Image!);
                var schema = Read(drop, metadata, create, deletes, catalog);
                tables[drop.Lsn] = schema;
                if (create != null && schema.Start != null) tables[create.Lsn] = schema;
                output ??= rows.ToArray();
                var indexes = schema.Indexes.ToDictionary(x => x.Allocation);
                for (int i = 0; i < output.Length; i++)
                {
                    var row = output[i];
                    if (row.AllocationId is not long allocation || !indexes.TryGetValue(allocation, out var index) ||
                        row.IndexId != null || !Within(row.Lsn, create?.Lsn, drop.Lsn)) continue;
                    var name = drop.ObjectSchema + "." + Name(obj, 52);
                    output[i] = row with { IndexId = index.Id, IndexName = index.Name, TableName = name,
                        AllocationUnit = name + "." + index.Name, QualifiedTable = schema.Name,
                        Columns = index.Id <= 1 ? schema.Columns : null };
                }
            }
            catch (Exception e) when (e is InvalidDataException or ArgumentException or InvalidOperationException)
            {
                // A truncated transaction, unsupported layout or ambiguous key stays metadata-only.
            }
        }
        return new(output ?? rows, tables);
    }

    private static Schema Read(LogRecord drop, ILookup<string, byte[]> m, LogRecord? create,
        ILookup<string?, LogRecord> deletes, LogRecord[] catalog)
    {
        int id = I(drop.Image!, 4);
        string table = Q(drop.ObjectSchema!) + "." + Q(Name(drop.Image!, 52));
        var children = m["sysschobjs"].Where(b => b.Length > 56 && I(b, 19) == id).ToArray();
        foreach (var child in children)
            Check(Encoding.ASCII.GetString(child, 17, 2) is "PK" or "UQ" or "D " or "F " or "C ");
        var sets = m["sysrowsets"].Where(b => b.Length >= 62 && S(b, 2) == 57 && b[12] == 1 &&
            I(b, 13) == id).OrderBy(b => I(b, 17)).ToArray();
        Check(sets.Length > 0 && I(sets[0], 17) is 0 or 1);
        var partition = L(sets[0], 4);
        var physical = m["sysrscols"].Where(b => b.Length >= 62 && S(b, 2) == 58 && L(b, 4) == partition)
            // Partition column IDs follow the table, leaf ordinals follow clustered key order.
            .ToDictionary(b => I(b, 12));
        var columns = m["syscolpars"].Where(b => b.Length >= 55 && S(b, 2) == 45 && I(b, 4) == id)
            .OrderBy(b => I(b, 10)).ToArray();
        Check(columns.Length > 0 && columns.Length == physical.Count && columns.Length == S(sets[0], 41));
        int variables = physical.Values.Count(b => S(b, 44) < 0);
        var names = columns.ToDictionary(b => I(b, 10), b => Q(Name(b, 49)));
        var indexes = new List<Index>();
        var keys = new Dictionary<int, int>();
        var definitions = new List<string>();
        var stats = m["sysidxstats"].Where(b => b.Length >= 43 && I(b, 4) == id && S(b, 2) == 39).ToArray();
        Check(stats.Length == sets.Length);
        foreach (var set in sets)
        {
            int index = I(set, 17);
            var alloc = m["sysallocunits"].Single(b => b.Length >= 69 && S(b, 2) == 69 &&
                b[12] == 1 && L(b, 13) == L(set, 4));
            var info = stats.Single(b => I(b, 8) == index);
            if (index == 0)
            {
                Check(info[12] == 1 && info[21] == 0);
                indexes.Add(new(L(alloc, 4), 0, "HEAP"));
                continue;
            }
            string name = Name(info, 43);
            indexes.Add(new(L(alloc, 4), index, name));
            var parts = m["sysiscols"].Where(b => b.Length >= 32 && S(b, 2) == 28 &&
                I(b, 4) == id && I(b, 8) == index).OrderBy(b => I(b, 24)).ToArray();
            int flags = info[12];
            Check(flags is not (43 or 75) || m["sysschobjs"].Any(b => b.Length > 56 && I(b, 19) == id &&
                Encoding.ASCII.GetString(b, 17, 2) == (flags == 43 ? "PK" : "UQ") && Name(b, 52) == name));
            Check(parts.Length > 0 && flags is 3 or 11 or 43 or 75 && info[21] == (index == 1 ? 1 : 2));
            var fields = new List<string>();
            foreach (var p in parts)
            {
                int ordinal = I(p, 20);
                Check(names.ContainsKey(ordinal) && I(p, 16) is 3 or 7 && I(p, 24) == fields.Count + 1);
                fields.Add(names[ordinal] + (p[16] == 7 ? " DESC" : " ASC"));
                if (flags == 43) keys.Add(ordinal, fields.Count);
            }
            string prefix = flags switch
            {
                43 => $"CONSTRAINT {Q(name)} PRIMARY KEY",
                75 => $"CONSTRAINT {Q(name)} UNIQUE",
                11 => $"INDEX {Q(name)} UNIQUE",
                _ => $"INDEX {Q(name)}"
            };
            string kind = index == 1 ? "CLUSTERED" : "NONCLUSTERED";
            definitions.Add($"{prefix} {kind} ({string.Join(", ", fields)})");
        }
        Check(indexes.Select(i => i.Allocation).Distinct().Count() == indexes.Count);
        var layout = new List<ColumnLayout>();
        var lines = new List<string>();
        foreach (var b in columns)
        {
            int ordinal = I(b, 10);
            Check(ordinal == layout.Count + 1 && physical.ContainsKey(ordinal) && I(b, 15) == b[14] &&
                (I(b, 27) & ~7) == 0);
            var p = physical[ordinal];
            Check(p[28] == b[14] && S(p, 48) == I(p, 16) && S(p, 48) >= 1 && S(p, 48) <= columns.Length);
            string type = b[14] switch
            {
                48 => "tinyint", 52 => "smallint", 56 => "int", 127 => "bigint", 104 => "bit",
                167 => "varchar", 175 => "char", 231 => "nvarchar", 239 => "nchar",
                165 => "varbinary", 173 => "binary", 36 => "uniqueidentifier", 40 => "date",
                61 => "datetime", 58 => "smalldatetime", 60 => "money", 122 => "smallmoney",
                106 => "decimal", 108 => "numeric", 42 => "datetime2", 41 => "time", 43 => "datetimeoffset",
                _ => throw new InvalidDataException()
            };
            int size = S(b, 19);
            bool identity = (b[27] & 4) != 0, nullable = (b[27] & 1) == 0;
            var storage = new PhysicalColumn(S(p, 44), S(p, 48), S(p, 52), columns.Length, variables);
            layout.Add(new(ordinal, Name(b, 49), type, size, nullable, drop.DatabaseCodePage, identity,
                keys.GetValueOrDefault(ordinal), b[21], b[22], storage));
            string spec = type switch
            {
                "char" or "varchar" or "binary" or "varbinary" or "nchar" or "nvarchar" =>
                    type + "(" + (size == -1 ? "max" : (size / (type.StartsWith('n') ? 2 : 1)).ToString()) + ")",
                "decimal" or "numeric" => $"{type}({b[21]},{b[22]})",
                "time" or "datetime2" or "datetimeoffset" => $"{type}({b[22]})",
                _ => type
            };
            if (identity)
            {
                Check(S(b, 49) == 2 && S(b, 53) == b.Length && size is 1 or 2 or 4 or 8);
                // Identity payload ends with increment, seed and a status byte.
                int seed = b.Length - 1 - size;
                Check(seed - size >= S(b, 51));
                long Value(int at) => size switch { 1 => b[at], 2 => S(b, at), 4 => I(b, at), _ => L(b, at) };
                Check(Value(seed - size) != 0);
                spec += $" IDENTITY({Value(seed)},{Value(seed - size)})";
            }
            spec += nullable ? " NULL" : " NOT NULL";
            if (I(b, 37) != 0)
            {
                int defaultId = I(b, 37);
                var obj = m["sysschobjs"].Single(x => x.Length > 56 && I(x, 4) == defaultId &&
                    x[17] == 'D' && I(x, 19) == id && I(x, 24) == ordinal);
                spec += $" CONSTRAINT {Q(Name(obj, 52))} DEFAULT {Expression(m, obj, drop.DatabaseCodePage)}";
            }
            foreach (var constraint in children.Where(c => c[17] == 'C' && I(c, 24) == ordinal))
                spec += " " + CheckClause(m, constraint, drop.DatabaseCodePage);
            lines.Add($"{names[ordinal]} {spec}");
        }
        foreach (var constraint in children.Where(c => c[17] == 'C'))
        {
            int column = I(constraint, 24);
            Check(column == 0 || names.ContainsKey(column));
            if (column == 0) definitions.Add(CheckClause(m, constraint, drop.DatabaseCodePage));
        }
        foreach (var foreign in children.Where(c => c[17] == 'F'))
            definitions.Add(ForeignKey(drop, foreign, names, deletes, catalog));
        string sql = $"CREATE TABLE {table} (\n    {string.Join(",\n    ", lines.Concat(definitions))}\n);";
        return new(sql, table, layout.ToArray(), indexes.ToArray(), L(sets[0], 31),
            create?.Lsn, drop);
    }
}
