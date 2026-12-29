using System.Buffers.Binary;
using System.Globalization;
using Microsoft.Data.SqlClient;
using SqlLogReader.Core.Models;

namespace SqlLogReader.SqlServer.Readers;

internal static class CurrentRowReader
{
    public static async Task AttachAsync(SqlConnection connection, SqlTransaction? transaction,
        LogRecord[] rows, CancellationToken token)
    {
        var runs = UpdateHistory.MissingInserts(rows).Where(run => rows[run[0]].QualifiedTable != null).ToArray();
        if (runs.Length == 0) return;
        var candidates = runs.Select(run => run[0]).GroupBy(i => rows[i].AllocationId);
        var images = new Dictionary<int, byte[]>();
        foreach (var group in candidates)
        {
            var first = rows[group.First()];
            var columns = first.Columns!;
            if (columns.Any(c => c.Size <= 0 || c.IsComputed || c.Generated() ||
                c.Storage?.ColumnCount > columns.Count || (!c.Variable() && c.Width() != c.Size))) continue;

            var locations = new Dictionary<string, int>();
            foreach (int i in group)
                if (Location(rows[i]) is string location) locations[location] = i;
            if (locations.Count == 0) continue;

            // One base-table scan per allocation. Only QUOTENAME output, escaped
            // column names and locally encoded binary constants enter the SQL.
            var fields = columns.Select(c => $"CONVERT(varbinary(max), [{c.Name.Replace("]", "]]")}])");
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"""
                SELECT %%physloc%%, {string.Join(", ", fields)}
                FROM {first.QualifiedTable} WITH (INDEX(0))
                WHERE %%physloc%% IN ({string.Join(",", locations.Keys)});
                """;
            try
            {
                await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    var key = "0x" + Convert.ToHexString((byte[])reader[0]);
                    if (locations.TryGetValue(key, out int index) && Encode(reader, columns) is { } image)
                        images[index] = image;
                }
            }
            catch (SqlException ex) when (ex.Number is 207 or 208 or 229 or 230 or 1222 or -2)
            {
                // Concurrent DDL, unavailable SELECT permission or a blocked table.
                foreach (int i in group) images.Remove(i);
            }
        }
        // Read each physical page once when SELECT cannot reproduce the row.
        await DbccPageReader.AttachAsync(connection, transaction, rows,
            runs.Where(run => !images.ContainsKey(run[0])), token).ConfigureAwait(false);
        if (images.Count == 0) return;

        // Reject pages touched during the lookup, or a truncated sample boundary.
        using var check = connection.CreateCommand();
        check.Transaction = transaction;
        check.CommandText = """
            SELECT [Current LSN], [Page ID] FROM sys.fn_dblog(NULL, NULL)
            WHERE [Current LSN] >= @last;
            """;
        check.Parameters.Add("@last", System.Data.SqlDbType.NVarChar, 64).Value = rows[^1].Lsn;
        var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool found = false;
        await using var log = await check.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await log.ReadAsync(token).ConfigureAwait(false))
        {
            if (log.GetString(0) == rows[^1].Lsn) found = true;
            else if (!log.IsDBNull(1)) changed.Add(log.GetString(1));
        }
        if (!found) return;
        foreach (var (index, image) in images)
            if (!changed.Contains(rows[index].PageId!))
                rows[index] = rows[index] with { CurrentImage = image };
    }

    private static string? Location(LogRecord row)
    {
        if (row.PageId?.Split(':') is not [var file, var page] ||
            !ushort.TryParse(file, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var f) ||
            !uint.TryParse(page, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var p) ||
            !ushort.TryParse(row.SlotId, out var slot)) return null;
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, p);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes[4..], f);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes[6..], slot);
        return "0x" + Convert.ToHexString(bytes);
    }

    // Rebuild the ordinary uncompressed record layout consumed by RowDecoder.
    private static byte[]? Encode(SqlDataReader reader, IReadOnlyList<ColumnLayout> columns)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(0);
        var nulls = new byte[(columns.Count + 7) / 8];
        var variable = new List<byte[]>();
        int bits = 0, bitPosition = 0;
        for (int i = 0; i < columns.Count; i++)
        {
            var col = columns[i];
            bool missing = reader.IsDBNull(i + 1);
            if (missing) nulls[i / 8] |= (byte)(1 << (i % 8));
            byte[] bytes = missing ? [] : (byte[])reader[i + 1];
            if (col.Variable())
                variable.Add(bytes);
            else
            {
                // NULL fixed fields can contain unknown residual bytes.
                if (missing || col.Physical(bytes) is not { } physical) return null;
                if (col.Type == "bit")
                {
                    int bit = bits++ % 8;
                    if (bit == 0)
                    {
                        bitPosition = (int)stream.Position;
                        writer.Write((byte)0);
                    }
                    stream.GetBuffer()[bitPosition] |= (byte)(physical[0] << bit);
                }
                else writer.Write(physical);
            }
        }
        int fixedEnd = (int)stream.Position;
        writer.Write((ushort)columns.Count);
        writer.Write(nulls);
        int count = variable.FindLastIndex(bytes => bytes.Length > 0) + 1;
        if (count > 0)
        {
            writer.Write((ushort)count);
            int end = (int)stream.Position + count * 2;
            for (int i = 0; i < count; i++)
            {
                end += variable[i].Length;
                if (end > 8060) return null;
                writer.Write((ushort)end);
            }
            foreach (var bytes in variable) writer.Write(bytes);
        }
        stream.Position = 0;
        writer.Write((byte)(count > 0 ? 0x30 : 0x10));
        writer.Write((byte)0);
        writer.Write((ushort)fixedEnd);
        return stream.ToArray();
    }
}
