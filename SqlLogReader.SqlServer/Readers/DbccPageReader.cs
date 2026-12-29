using System.Globalization;
using Microsoft.Data.SqlClient;
using SqlLogReader.Core.Models;

namespace SqlLogReader.SqlServer.Readers;

// DBCC PAGE style 1 supplies the physical bytes, including residual NULL
// fields, dropped slots and the version trailer that SELECT cannot reproduce.
internal static class DbccPageReader
{
    public static async Task AttachAsync(SqlConnection connection, SqlTransaction? transaction,
        LogRecord[] rows, IEnumerable<List<int>> runs, CancellationToken token, bool backup = false)
    {
        var latest = rows.Where(r => r.PageSequence == 1 && r.PageId != null)
            .ToDictionary(r => r.PageId!, r => r.Lsn);
        foreach (var group in runs.GroupBy(run => rows[run[0]].PageId!))
        {
            token.ThrowIfCancellationRequested();
            string page = group.Key;
            void Fail(IEnumerable<int> run, string reason)
            {
                foreach (var index in run) rows[index] = rows[index] with { CurrentImageError = reason };
            }
            try
            {
                if (!latest.TryGetValue(page, out var lsn) || page.Split(':') is not [var fileHex, var pageHex] ||
                    !ushort.TryParse(fileHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var file) ||
                    !uint.TryParse(pageHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var number))
                    throw new InvalidDataException("No verified current page address or log sequence.");

                var slots = new Dictionary<int, SlotDump>();
                foreach (var run in group)
                {
                    if (!ushort.TryParse(rows[run[0]].SlotId, out var id) || !slots.TryAdd(id, new SlotDump()))
                        throw new InvalidDataException("Invalid or duplicate physical slot.");
                }
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = $"DBCC PAGE (0, {file}, {number}, 1) WITH TABLERESULTS, NO_INFOMSGS";
                await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
                var header = new Dictionary<string, string>();
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    if (reader.IsDBNull(0) || reader.IsDBNull(1) || reader.IsDBNull(3)) continue;
                    var parent = reader.GetString(0);
                    var item = reader.GetString(1);
                    var field = reader.IsDBNull(2) ? "" : reader.GetString(2);
                    if (parent == "PAGE HEADER:")
                    {
                        header[field] = reader.GetString(3);
                        continue;
                    }
                    string label = parent == "DATA:" ? item : parent;
                    int comma = label.IndexOf(',');
                    if (!label.StartsWith("Slot ", StringComparison.Ordinal) || comma <= 5 ||
                        !int.TryParse(label.AsSpan(5, comma - 5), out int id) || !slots.TryGetValue(id, out var slot))
                        continue;
                    if (field == "Record Type") slot.Primary = reader.GetString(3) == "PRIMARY_RECORD";
                    if (field == "Record Size" && int.TryParse(reader.GetString(3), out int size)) slot.Size = size;
                    if (item.StartsWith("Memory Dump", StringComparison.Ordinal)) slot.Append(reader.GetString(3));
                }

                var parts = lsn.Split(':');
                if (parts.Length != 3 || parts.Any(part => !uint.TryParse(part, NumberStyles.HexNumber,
                    CultureInfo.InvariantCulture, out _))) throw new InvalidDataException("Invalid page LSN.");
                var expected = "(" + string.Join(":", parts.Select(s => Convert.ToUInt32(s, 16))) + ")";
                if (header.GetValueOrDefault("m_type") != "1" ||
                    header.GetValueOrDefault("m_pageId") != $"({file}:{number})" ||
                    !long.TryParse(header.GetValueOrDefault("Metadata: AllocUnitId"), out long allocation))
                    throw new InvalidDataException("DBCC PAGE returned an unsupported page header.");
                if (header.GetValueOrDefault("m_lsn") != expected)
                    throw new InvalidDataException(backup
                        ? "Current page LSN differs from the backup. Later page changes may be missing. Cannot verify the row."
                        : "The page changed since the log sample. Refresh the live log.");
                foreach (var run in group)
                {
                    var row = rows[run[0]];
                    var dump = slots[int.Parse(row.SlotId!, CultureInfo.InvariantCulture)];
                    if (allocation != row.AllocationId || dump.Image() is not { } image)
                    {
                        Fail(run, "DBCC PAGE could not verify the current allocation and primary row bytes.");
                        continue;
                    }
                    foreach (var i in run) rows[i] = rows[i] with { FromDbccPage = true };
                    rows[run[0]] = rows[run[0]] with { CurrentImage = image };
                }
            }
            catch (SqlException ex) when (!token.IsCancellationRequested && ex.Class < 20)
            {
                foreach (var run in group) Fail(run, $"DBCC PAGE unavailable (SQL error {ex.Number}). Check permissions and page availability.");
            }
            catch (InvalidDataException ex)
            {
                foreach (var run in group) Fail(run, ex.Message);
            }
        }
    }

    internal sealed class SlotDump
    {
        public bool Primary { get; set; }
        public int Size { get; set; }
        private readonly List<byte> bytes = new();
        public void Append(string line)
        {
            int colon = line.IndexOf(':');
            if (colon < 1 || !int.TryParse(line.AsSpan(0, colon), NumberStyles.HexNumber,
                CultureInfo.InvariantCulture, out int offset) || offset != bytes.Count || offset >= Size || Size > 8192)
                throw new InvalidDataException("Missing or unordered DBCC PAGE dump lines.");
            // Each line has up to 20 bytes in groups of four, then printable text.
            var data = line.AsSpan(colon + 1).TrimStart();
            int count = Math.Min(20, Size - offset);
            for (int i = 0; i < count; i++)
            {
                int pos = i * 2 + i / 4;
                if (pos + 2 > data.Length || !byte.TryParse(data.Slice(pos, 2),
                    NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out byte b))
                    throw new InvalidDataException("Invalid DBCC PAGE hex data.");
                bytes.Add(b);
            }
        }
        public byte[]? Image() => Primary && Size > 0 && bytes.Count == Size ? bytes.ToArray() : null;
    }
}
