using Microsoft.Data.SqlClient;
using SqlLogReader.Storage;

namespace SqlLogReader.SqlServer.Readers;

internal static class VssReader
{
    public static async Task ReadAsync(SqlConnection connection, LogMedia media, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("VSS requires Windows.");
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT SERVERPROPERTY('ComputerNamePhysicalNetBIOS'), f.physical_name,
                   l.vlf_sequence_number, l.vlf_begin_offset
            FROM sys.dm_db_log_info(DB_ID()) l JOIN sys.database_files f ON f.file_id=l.file_id
            WHERE f.type=1 AND l.vlf_active=1
            """;
        var files = new Dictionary<long, (string Path, long Offset)>();
        await using (var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(token).ConfigureAwait(false))
            {
                if (!string.Equals(Environment.MachineName, reader[0].ToString(), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("VSS requires a local SQL Server.");
                files[Convert.ToInt64(reader[2])] = (reader.GetString(1), reader.GetInt64(3));
            }
        }
        var requests = new Dictionary<string, long>();
        string? path = null;
        foreach (var lsn in media.Lsns)
        {
            var address = LogAddress.Parse(lsn);
            if (!files.TryGetValue(address.Sequence, out var file)) continue;
            path ??= file.Path;
            if (path != file.Path || !Path.IsPathFullyQualified(path) || path[1] != ':' ||
                !path.EndsWith(".ldf", StringComparison.OrdinalIgnoreCase) || Path.GetFullPath(path) != path)
                throw new InvalidOperationException("VSS requires one local .ldf on a drive-letter volume.");
            requests.Add(lsn, checked(file.Offset + (long)address.Block * 512));
        }
        if (requests.Count == 0) return;
        await SnapshotClient.ReadAsync(path!, requests, media, token).ConfigureAwait(false);
    }
}
