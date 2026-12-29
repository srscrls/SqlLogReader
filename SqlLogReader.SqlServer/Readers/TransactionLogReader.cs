using Microsoft.Data.SqlClient;
using SqlLogReader.Storage;
using SqlLogReader.Core.Interfaces;
using SqlLogReader.Core.Models;
using System.Data;

namespace SqlLogReader.SqlServer.Readers;

public sealed class TransactionLogReader : ITransactionLogReader
{
    public async Task<IReadOnlyList<LogRecord>> ReadAsync(string server, string database,
        int limit, bool trustServerCertificate, CancellationToken cancellationToken, bool insertsOnly = false,
        string? backupPath = null, LogFilter? filter = null, bool useVss = false, bool useBackupPages = false,
        IReadOnlyList<string>? backupPaths = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(server);
        ArgumentException.ThrowIfNullOrWhiteSpace(database);
        if (limit < 1 || limit > (filter?.MaxRows ?? 10000))
            throw new ArgumentOutOfRangeException(nameof(limit));

        var settings = new SqlConnectionStringBuilder
        {
            DataSource = server.Trim(),
            InitialCatalog = database.Trim(),
            IntegratedSecurity = true,
            Encrypt = SqlConnectionEncryptOption.Mandatory,
            TrustServerCertificate = trustServerCertificate,
            ApplicationName = "SqlLogReader",
            ConnectTimeout = 10
        };
        await using var connection = new SqlConnection(settings.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        if (backupPath != null && backupPaths != null)
            throw new ArgumentException("Specify one backup source.");
        string[] paths = backupPaths?.ToArray() ?? (backupPath == null ? [] : [backupPath]);
        if (backupPaths != null && paths.Length == 0)
            throw new ArgumentException("Select at least one log backup.");
        var headers = new List<BackupRange>();
        foreach (string path in paths)
            headers.Add(await ValidateBackupAsync(connection, path, useBackupPages, cancellationToken).ConfigureAwait(false));
        var chain = headers.OrderBy(h => h.First).ToArray();
        for (int i = 1; i < chain.Length; i++)
        {
            var previous = chain[i - 1];
            var next = chain[i];
            if (previous.Fork != next.Fork || previous.StartFork != previous.Fork || next.StartFork != next.Fork)
                throw new InvalidDataException("Select consecutive backups on one recovery fork.");
            if (previous.Last != next.First)
                throw new InvalidDataException((previous.Last < next.First ? "Missing log backup" : "Overlapping or duplicate backups") +
                    $" between {previous.Path} and {next.Path}.");
        }
        return await ReadSampleAsync(connection, null, limit, insertsOnly, cancellationToken,
            chain.Select(h => h.Path).ToArray(), filter, useVss, useBackupPages).ConfigureAwait(false);
    }

    private sealed record BackupRange(string Path, decimal First, decimal Last, Guid StartFork, Guid Fork);

    private static async Task<BackupRange> ValidateBackupAsync(SqlConnection connection, string path, bool useBackupPages, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT family_guid FROM sys.database_recovery_status WHERE database_id = DB_ID()";
        if (await command.ExecuteScalarAsync(token).ConfigureAwait(false) is not Guid family)
            throw new InvalidDataException("Cannot verify the selected database's backup family.");
        Guid? fork = null;
        if (useBackupPages)
        {
            command.CommandText = "SELECT recovery_fork_guid FROM sys.database_recovery_status WHERE database_id = DB_ID()";
            fork = await command.ExecuteScalarAsync(token).ConfigureAwait(false) as Guid?;
        }
        command.CommandText = "RESTORE HEADERONLY FROM DISK = @path";
        command.Parameters.Add("@path", SqlDbType.NVarChar, -1).Value = path;
        await using var header = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await header.ReadAsync(token).ConfigureAwait(false) ||
            Convert.ToInt32(header["BackupType"]) != 2 || Convert.ToInt32(header["Position"]) != 1)
            throw new InvalidDataException("Select a transaction log backup (.trn).");
        if (!family.Equals(header["FamilyGUID"]))
            throw new InvalidDataException("The backup belongs to a different database family.");
        if (useBackupPages && (fork == null || !fork.Equals(header["RecoveryForkID"]) || !fork.Equals(header["FirstRecoveryForkID"])))
            throw new InvalidDataException("Current page reconstruction requires a backup on the connected database’s recovery fork.");
        var range = new BackupRange(path, Convert.ToDecimal(header["FirstLSN"]), Convert.ToDecimal(header["LastLSN"]),
            (Guid)header["FirstRecoveryForkID"], (Guid)header["RecoveryForkID"]);
        if (header["IsDamaged"] is true || await header.ReadAsync(token).ConfigureAwait(false))
            throw new InvalidDataException("Select an undamaged file containing a single log backup set.");
        return range;
    }

    // Class 27 links a foreign key to its referenced unique index. Only consult
    // surviving keys that predate the drop, and verify their column IDs during replay.
    private static async Task AttachReferencedKeysAsync(SqlConnection connection, SqlTransaction? transaction,
        List<LogRecord> rows, CancellationToken token)
    {
        var links = rows.Select((row, index) => (row, index)).Where(x =>
            x.row.Catalog == "syssingleobjrefs" && x.row.Operation == "LOP_DELETE_ROWS" &&
            x.row.Image is [16, 0, 25, 0, 27, ..] and { Length: 28 }).Select(x =>
            (x.index, Id: BitConverter.ToInt32(x.row.Image!, 13), Key: BitConverter.ToInt32(x.row.Image!, 17))).ToArray();
        if (links.Length == 0) return;
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT t.object_id, i.index_id, SCHEMA_NAME(t.schema_id), t.name, t.modify_date, c.column_id, c.name
            FROM sys.tables t
            JOIN sys.indexes i ON t.object_id=i.object_id AND i.is_unique=1 AND i.is_disabled=0
            JOIN sys.index_columns k ON k.object_id=i.object_id AND k.index_id=i.index_id AND k.key_ordinal>0
            JOIN sys.columns c ON c.object_id=t.object_id AND c.column_id=k.column_id
            WHERE t.object_id IN (SELECT TRY_CONVERT(int,value) FROM STRING_SPLIT(@ids, ','))
            """;
        command.Parameters.Add("@ids", SqlDbType.NVarChar, -1).Value = string.Join(",", links.Select(x => x.Id).Distinct());
        var keys = new Dictionary<(int, int), (string Schema, string Table, DateTime Modified, Dictionary<int, string> Columns)>();
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            var id = (reader.GetInt32(0), reader.GetInt32(1));
            if (!keys.TryGetValue(id, out var key))
                keys[id] = key = (reader.GetString(2), reader.GetString(3), reader.GetDateTime(4), new());
            key.Columns.Add(reader.GetInt32(5), reader.GetString(6));
        }
        foreach (var link in links)
            if (keys.TryGetValue((link.Id, link.Key), out var key) && key.Modified <= rows[link.index].BeginTime)
                rows[link.index] = rows[link.index] with { ReferencedKey = new(key.Schema, key.Table, key.Columns) };
    }

    internal static async Task<IReadOnlyList<LogRecord>> ReadSampleAsync(SqlConnection connection,
        SqlTransaction? transaction, int limit, bool insertsOnly, CancellationToken cancellationToken,
        string[]? paths = null, LogFilter? filter = null, bool useVss = false, bool useBackupPages = false)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        filter ??= new();
        // fn_dump_dblog has 64 device arguments. Use one parameterized disk file.
        string source = "sys.fn_dblog(NULL, NULL)";
        bool live = paths == null || paths.Length == 0;
        if (paths is { Length: > 0 })
        {
            // Project only the needed fields. Apply window functions, filters and TOP once
            // across the chain so transaction and physical page history span files.
            const string fields = """
                [Current LSN], [Transaction ID], [Operation], [Context], [AllocUnitName],
                [Page ID], [Slot ID], [Log Record Length], [AllocUnitId], [RowLog Contents 0],
                [RowLog Contents 1], [Offset in Row], [Modify Size], [Log Record], [Begin Time],
                [Transaction SID], [Flag Bits]
                """;
            string defaults = string.Join(", ", Enumerable.Repeat("DEFAULT", 63));
            var scans = new List<string>();
            foreach (string path in paths)
            {
                string parameter = $"@path{scans.Count}";
                command.Parameters.Add(parameter, SqlDbType.NVarChar, -1).Value = path;
                scans.Add($"SELECT {fields} FROM sys.fn_dump_dblog(NULL, NULL, N'DISK', 1, {parameter}, {defaults})");
            }
            source = "(" + string.Join(" UNION ALL ", scans) + ") AS chain";
        }
        // A backup can end before the transaction does. Only infer Open from a live BEGIN.
        command.CommandText = $"""
            WITH history AS (
            SELECT [Current LSN], [Transaction ID], [Operation],
                [Context], [AllocUnitName], [Page ID], [Slot ID], [Log Record Length],
                [AllocUnitId], CASE WHEN [Operation] IN ('LOP_INSERT_ROWS', 'LOP_DELETE_ROWS')
                                    THEN [RowLog Contents 0] END AS ImageBytes,
                [Offset in Row], [Modify Size],
                CASE WHEN [Operation] IN ('LOP_MODIFY_ROW','LOP_MODIFY_COLUMNS') THEN [RowLog Contents 0] END AS OldBytes,
                CASE WHEN [Operation] IN ('LOP_MODIFY_ROW','LOP_MODIFY_COLUMNS') THEN [RowLog Contents 1] END AS NewBytes,
                CASE WHEN [Operation] = 'LOP_MODIFY_COLUMNS' THEN [Log Record] END AS RawRecord,
                MAX(CASE WHEN [Operation] = 'LOP_BEGIN_XACT' AND [Transaction ID] <> '0000:00000000'
                    THEN TRY_CONVERT(datetime2(3), [Begin Time], 121) END)
                    OVER (PARTITION BY [Transaction ID] ORDER BY [Current LSN] ROWS UNBOUNDED PRECEDING) AS Started,
                ROW_NUMBER() OVER (PARTITION BY [Page ID] ORDER BY [Current LSN] DESC) AS PageSequence,
                MAX(CASE WHEN [Operation] = 'LOP_BEGIN_XACT' AND [Transaction ID] <> '0000:00000000'
                         AND [Transaction SID] IS NOT NULL THEN SUSER_SNAME([Transaction SID]) END)
                    OVER (PARTITION BY [Transaction ID]) AS Username,
                CASE MAX(CASE WHEN [Transaction ID] IS NULL OR [Transaction ID] = '0000:00000000' THEN 0
                              WHEN [Operation] = 'LOP_ABORT_XACT' THEN 3
                              WHEN [Operation] = 'LOP_COMMIT_XACT' THEN 2
                              WHEN @live = 1 AND [Operation] = 'LOP_BEGIN_XACT' THEN 1
                              ELSE 0 END) OVER (PARTITION BY [Transaction ID])
                    WHEN 3 THEN N'Rolled back' WHEN 2 THEN N'Committed'
                    WHEN 1 THEN N'Open' ELSE N'Unknown' END AS TransactionStatus,
                CONVERT(int, [Flag Bits]) & 1 AS Compensation,
                COUNT_BIG(CASE WHEN [Operation] IN ('LOP_INSERT_ROWS','LOP_DELETE_ROWS','LOP_MODIFY_ROW','LOP_MODIFY_COLUMNS')
                    AND [Context] IN ('LCX_HEAP','LCX_CLUSTERED','LCX_INDEX_LEAF','LCX_MARK_AS_GHOST') THEN 1 END)
                    OVER (PARTITION BY [Transaction ID] ORDER BY [Current LSN] ROWS UNBOUNDED PRECEDING) AS ChangeSequence,
                CASE WHEN [Context]='LCX_TEXT_MIX' AND [Log Record Length] IN (8116,16156,16184) AND [Operation]='LOP_MODIFY_ROW'
                    THEN [Log Record] END AS PhysicalPrefix,
                COUNT_BIG(CASE WHEN [Context] IN ('LCX_TEXT_MIX','LCX_TEXT_TREE') AND [Operation] IN
                    ('LOP_INSERT_ROWS','LOP_DELETE_ROWS','LOP_MODIFY_ROW','LOP_MODIFY_COLUMNS') THEN 1 END)
                    OVER (PARTITION BY [Transaction ID] ORDER BY [Current LSN] ROWS UNBOUNDED PRECEDING) AS LobSequence
            FROM {source}
            ), names AS (
                SELECT a.allocation_unit_id, SCHEMA_NAME(t.schema_id) + N'.' + t.name AS TableName,
                       p.index_id, i.name AS IndexName
                FROM sys.allocation_units a
                JOIN sys.partitions p ON a.container_id = CASE WHEN a.type=2 THEN p.partition_id ELSE p.hobt_id END
                JOIN sys.tables t ON t.object_id = p.object_id
                JOIN sys.indexes i ON i.object_id = p.object_id AND i.index_id = p.index_id
                WHERE a.type IN (1, 2, 3)
            )
            SELECT TOP (@limit) h.*, n.TableName, n.index_id, n.IndexName, cat.Catalog,
                CONVERT(int, COLLATIONPROPERTY(CONVERT(nvarchar(128), DATABASEPROPERTYEX(DB_NAME(), 'Collation')), 'CodePage')),
                CASE WHEN cat.Catalog = 'sysschobjs' THEN
                    SCHEMA_NAME(TRY_CONVERT(int, CONVERT(binary(4), REVERSE(SUBSTRING(h.ImageBytes,9,4))))) END
            FROM history h LEFT JOIN names n ON n.allocation_unit_id = h.AllocUnitId
            -- Backup rows can have an empty AllocUnitName. Resolve the catalog allocation by ID.
            LEFT JOIN (
                SELECT a.allocation_unit_id, OBJECT_NAME(p.object_id) AS Catalog
                FROM sys.partitions p JOIN sys.allocation_units a
                    ON a.container_id = CASE WHEN a.type = 2 THEN p.partition_id ELSE p.hobt_id END
                WHERE p.index_id = 1 AND p.object_id IN (OBJECT_ID('sys.sysobjvalues'), OBJECT_ID('sys.sysschobjs'),
                    OBJECT_ID('sys.syscolpars'), OBJECT_ID('sys.sysrowsets'), OBJECT_ID('sys.sysallocunits'),
                    OBJECT_ID('sys.syssingleobjrefs'), OBJECT_ID('sys.sysrscols'), OBJECT_ID('sys.sysidxstats'), OBJECT_ID('sys.sysiscols'))
            ) cat ON cat.allocation_unit_id = h.AllocUnitId
            WHERE (@operation = N'' OR [Operation] = @operation OR (@operation = 'DDL' AND cat.Catalog IS NOT NULL) OR
                   (@operation = N'UPDATE' AND [Operation] IN ('LOP_MODIFY_ROW','LOP_MODIFY_COLUMNS')))
              AND (@tx = N'' OR LOWER([Transaction ID]) = LOWER(@tx))
              AND (@status = N'' OR TransactionStatus = @status)
              AND (@username = N'' OR CHARINDEX(@username, h.Username COLLATE Latin1_General_100_CI_AS) > 0)
              AND (@table = N'' OR CHARINDEX(LOWER(@table), LOWER(n.TableName)) > 0
                   OR CHARINDEX(LOWER(@table), LOWER([AllocUnitName])) > 0)
              AND (@from IS NULL OR Started >= @from)
              AND (@until IS NULL OR Started < @until)
            ORDER BY [Current LSN] DESC;
            """;
        command.Parameters.Add("@limit", SqlDbType.Int).Value = limit;
        command.Parameters.Add("@live", SqlDbType.Bit).Value = live;
        command.Parameters.Add("@operation", SqlDbType.NVarChar, -1).Value = insertsOnly ? "LOP_INSERT_ROWS" : filter.Operation;
        command.Parameters.Add("@table", SqlDbType.NVarChar, -1).Value = filter.Table;
        command.Parameters.Add("@tx", SqlDbType.NVarChar, -1).Value = filter.TransactionId;
        command.Parameters.Add("@status", SqlDbType.NVarChar, -1).Value = filter.TransactionStatus;
        command.Parameters.Add("@username", SqlDbType.NVarChar, -1).Value = filter.Username;
        command.Parameters.Add("@from", SqlDbType.DateTime2).Value = (object?)filter.From ?? DBNull.Value;
        command.Parameters.Add("@until", SqlDbType.DateTime2).Value = (object?)filter.Until ?? DBNull.Value;
        // Finding the newest LSNs can require scanning the entire backup.
        command.CommandTimeout = limit > 10000 || !live ? 600 : 120;

        var media = new LogMedia();
        var rows = new List<LogRecord>(limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        string? Value(int i) => reader.IsDBNull(i) ? null : reader.GetValue(i).ToString();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            rows.Add(new LogRecord(reader.GetString(0), Value(1), Value(2), Value(3),
                string.IsNullOrWhiteSpace(Value(4)) ? Value(23) ?? Value(26) : Value(4), Value(5), Value(6), Value(7))
            {
                BeginTime = reader.IsDBNull(15) ? null : reader.GetDateTime(15),
                PageSequence = reader.GetInt64(16),
                Username = Value(17),
                TransactionStatus = reader.GetString(18),
                IsCompensation = !reader.IsDBNull(19) && reader.GetInt32(19) == 1,
                ChangeSequence = reader.GetInt64(20),
                LobSequence = reader.GetInt64(22),
                TableName = Value(23),
                IndexId = reader.IsDBNull(24) ? null : reader.GetInt32(24),
                IndexName = Value(25),
                Catalog = Value(26),
                FilteredHistory = insertsOnly || filter.Operation != "" || filter.Table != "" || filter.TransactionId != "" ||
                    filter.Username != "" || filter.TransactionStatus != "" || filter.From != null || filter.Until != null,
                DatabaseCodePage = reader.IsDBNull(27) ? null : reader.GetInt32(27),
                ObjectSchema = Value(28),
                AllocationId = reader.IsDBNull(8) ? null : Convert.ToInt64(reader.GetValue(8)),
                Image = reader.IsDBNull(9) ? null : (byte[])reader.GetValue(9),
                Modification = !reader.IsDBNull(14) || reader.IsDBNull(10) || reader.IsDBNull(11) || reader.IsDBNull(12) || reader.IsDBNull(13)
                    ? null : new(Convert.ToInt32(reader.GetValue(10)), Convert.ToInt32(reader.GetValue(11)),
                        (byte[])reader.GetValue(12), (byte[])reader.GetValue(13)),
                ColumnChanges = reader.IsDBNull(14) || reader.IsDBNull(12) || reader.IsDBNull(13)
                    ? null : ColumnChangeReader.Parse((byte[])reader[14], (byte[])reader[12], (byte[])reader[13])
            });
            if (reader[21] is byte[] prefix) media.Add(rows[^1], prefix);
        }
        await reader.CloseAsync().ConfigureAwait(false);
        rows.Reverse();
        await AttachReferencedKeysAsync(connection, transaction, rows, cancellationToken).ConfigureAwait(false);
        media.LimitToReferencedRows(rows);
        if (media.Lsns.Any() && (!live || useVss))
        {
            if (paths is { Length: > 0 })
            {
                try
                {
                    foreach (string backupPath in paths)
                    {
                        if (Path.IsPathFullyQualified(backupPath) && File.Exists(backupPath))
                            media.ReadBackup(backupPath, cancellationToken);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Server-only media is still readable through fn_dump_dblog.
                    media = new LogMedia();
                }
            }
            else await VssReader.ReadAsync(connection, media, cancellationToken).ConfigureAwait(false);
            media.Apply(rows);
        }
        var ids = rows.Where(r => (r.Image != null || r.HasChanges) && r.AllocationId.HasValue)
            .Select(r => r.AllocationId!.Value).Distinct().ToArray();
        if (ids.Length == 0) return rows;

        // Only conventional in-row heaps and unique clustered indexes with a leading key.
        using var metadata = connection.CreateCommand();
        metadata.Transaction = transaction;
        metadata.CommandText = """
            SELECT a.allocation_unit_id, c.column_id, c.name,
                   TYPE_NAME(c.system_type_id), c.max_length, c.is_nullable,
                   CONVERT(int, COLLATIONPROPERTY(c.collation_name, 'CodePage')), c.is_identity,
                   QUOTENAME(DB_NAME()) + N'.' + QUOTENAME(SCHEMA_NAME(t.schema_id)) + N'.' + QUOTENAME(t.name),
                   CONVERT(int, COALESCE(k.key_ordinal, 0)), c.precision, c.scale,
                   pc.leaf_offset, pc.leaf_null_bit, pc.leaf_bit_position, layout.slots, layout.variables, c.is_computed
            FROM sys.allocation_units a
            JOIN sys.partitions p ON p.hobt_id = a.container_id
            JOIN sys.tables t ON t.object_id = p.object_id
            JOIN sys.indexes i ON i.object_id = t.object_id AND i.index_id = p.index_id
            JOIN sys.columns c ON c.object_id = t.object_id
            LEFT JOIN sys.computed_columns cc ON cc.object_id = c.object_id AND cc.column_id = c.column_id
            LEFT JOIN sys.system_internals_partition_columns pc ON pc.partition_id = p.partition_id
                AND pc.partition_column_id = c.column_id AND pc.is_dropped = 0
            CROSS APPLY (
                SELECT COUNT(*) AS slots, COUNT(CASE WHEN x.leaf_offset < 0 THEN 1 END) AS variables
                FROM sys.system_internals_partition_columns x WHERE x.partition_id = p.partition_id
            ) layout
            LEFT JOIN sys.indexes pk ON pk.object_id = t.object_id AND pk.is_primary_key = 1 AND pk.is_disabled = 0
            LEFT JOIN sys.index_columns k ON k.object_id = pk.object_id AND k.index_id = pk.index_id
                AND k.column_id = c.column_id AND k.key_ordinal > 0
            WHERE a.type = 1 AND p.data_compression = 0 AND t.is_ms_shipped = 0
              AND (c.is_computed = 0 OR cc.is_persisted = 1)
              AND NOT EXISTS (SELECT 1 FROM sys.indexes pri
                  JOIN sys.index_columns keycol ON pri.object_id = keycol.object_id AND pri.index_id = keycol.index_id
                  JOIN sys.computed_columns generated ON generated.object_id = keycol.object_id
                      AND generated.column_id = keycol.column_id
                  WHERE pri.object_id = t.object_id AND pri.is_primary_key = 1 AND keycol.key_ordinal > 0)
              AND a.allocation_unit_id IN (SELECT TRY_CONVERT(bigint, value) FROM STRING_SPLIT(@ids, ','))
              AND (i.type = 0 OR (i.type = 1 AND i.is_unique = 1 AND NOT EXISTS (
                  SELECT 1 FROM sys.index_columns ic WHERE ic.object_id = i.object_id
                    AND ic.index_id = i.index_id AND ic.key_ordinal <> ic.column_id)))
              AND NOT EXISTS (SELECT 1 FROM sys.columns x WHERE x.object_id = t.object_id
                  AND (x.is_sparse = 1 OR x.is_hidden = 1
                       OR x.encryption_type IS NOT NULL OR x.is_masked = 1))
            ORDER BY a.allocation_unit_id, c.column_id;
            """;
        metadata.Parameters.Add("@ids", SqlDbType.NVarChar, -1).Value = string.Join(",", ids);
        var tables = new Dictionary<long, string>();
        var layouts = new Dictionary<long, List<ColumnLayout>>();
        await using var schema = await metadata.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await schema.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var id = schema.GetInt64(0);
            if (!layouts.TryGetValue(id, out var columns))
            {
                layouts[id] = columns = new();
                if (!schema.IsDBNull(8)) tables[id] = schema.GetString(8);
            }
            columns.Add(new(schema.GetInt32(1), schema.GetString(2),
                schema.IsDBNull(3) ? "unknown" : schema.GetString(3), schema.GetInt16(4), schema.GetBoolean(5),
                schema.IsDBNull(6) ? null : schema.GetInt32(6), schema.GetBoolean(7), schema.GetInt32(9), schema.GetByte(10), schema.GetByte(11),
                schema.IsDBNull(12) ? null : new PhysicalColumn(schema.GetInt16(12), schema.GetInt16(13),
                    schema.GetByte(14), schema.GetInt32(15), schema.GetInt32(16)), schema.GetBoolean(17)));
        }
        await schema.CloseAsync().ConfigureAwait(false);
        var sample = rows.Select(r => (r.Image != null || r.HasChanges) && r.AllocationId is long id && layouts.TryGetValue(id, out var columns)
            ? r with
            {
                Columns = columns, QualifiedTable = tables.GetValueOrDefault(id),
                AllocationUnit = string.IsNullOrWhiteSpace(r.AllocationUnit) ? tables.GetValueOrDefault(id) : r.AllocationUnit
            } : r).ToArray();
        // Only exact physical page LSN matches can anchor backup replay. Never use SELECT here for backups.
        if (!insertsOnly && live)
            await CurrentRowReader.AttachAsync(connection, transaction, sample, cancellationToken).ConfigureAwait(false);
        else if (!insertsOnly && useBackupPages)
            await DbccPageReader.AttachAsync(connection, transaction, sample,
                UpdateHistory.MissingInserts(sample).Where(run => sample[run[0]].QualifiedTable != null),
                cancellationToken, backup: true).ConfigureAwait(false);
        return sample;
    }
}
