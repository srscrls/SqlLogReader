using Microsoft.Data.SqlClient;
using SqlLogReader.Core.Interfaces;
using SqlLogReader.Core.Models;
using System.Data;

namespace SqlLogReader.SqlServer.Readers;

public sealed class TransactionLogReader : ITransactionLogReader
{
    public async Task<IReadOnlyList<LogRecord>> ReadAsync(string server, string database,
        int limit, bool trustServerCertificate, CancellationToken cancellationToken, bool insertsOnly = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(server);
        ArgumentException.ThrowIfNullOrWhiteSpace(database);
        if (limit is < 1 or > 10000)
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
        using var command = connection.CreateCommand();
        // Avoid sorting the entire active log. This sample has no guaranteed order.
        command.CommandText = """
            SELECT TOP (@limit) [Current LSN], [Transaction ID], [Operation],
                [Context], [AllocUnitName], [Page ID], [Slot ID], [Log Record Length],
                [AllocUnitId], CASE WHEN [Operation] IN ('LOP_INSERT_ROWS', 'LOP_DELETE_ROWS')
                                    THEN [RowLog Contents 0] END
            FROM sys.fn_dblog(NULL, NULL)
            WHERE @insertsOnly = 0 OR [Operation] = 'LOP_INSERT_ROWS';
            """;
        command.Parameters.Add("@limit", SqlDbType.Int).Value = limit;
        command.Parameters.Add("@insertsOnly", SqlDbType.Bit).Value = insertsOnly;
        command.CommandTimeout = 30;

        var rows = new List<LogRecord>(limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        string? Value(int i) => reader.IsDBNull(i) ? null : reader.GetValue(i).ToString();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            rows.Add(new LogRecord(reader.GetString(0), Value(1), Value(2), Value(3),
                Value(4), Value(5), Value(6), Value(7))
            {
                AllocationId = reader.IsDBNull(8) ? null : Convert.ToInt64(reader.GetValue(8)),
                Image = reader.IsDBNull(9) ? null : (byte[])reader.GetValue(9)
            });
        }
        await reader.CloseAsync().ConfigureAwait(false);
        var ids = rows.Where(r => r.Image != null && r.AllocationId.HasValue)
            .Select(r => r.AllocationId!.Value).Distinct().ToArray();
        if (ids.Length == 0) return rows;

        // Only conventional in-row heaps and unique clustered indexes with a leading key.
        using var metadata = connection.CreateCommand();
        metadata.CommandText = """
            SELECT a.allocation_unit_id, c.column_id, c.name,
                   TYPE_NAME(c.system_type_id), c.max_length, c.is_nullable,
                   CONVERT(int, COLLATIONPROPERTY(c.collation_name, 'CodePage')), c.is_identity,
                   QUOTENAME(DB_NAME()) + N'.' + QUOTENAME(SCHEMA_NAME(t.schema_id)) + N'.' + QUOTENAME(t.name)
            FROM sys.allocation_units a
            JOIN sys.partitions p ON p.hobt_id = a.container_id
            JOIN sys.tables t ON t.object_id = p.object_id
            JOIN sys.indexes i ON i.object_id = t.object_id AND i.index_id = p.index_id
            JOIN sys.columns c ON c.object_id = t.object_id
            WHERE a.type = 1 AND p.data_compression = 0 AND t.is_ms_shipped = 0
              AND a.allocation_unit_id IN (SELECT TRY_CONVERT(bigint, value) FROM STRING_SPLIT(@ids, ','))
              AND (i.type = 0 OR (i.type = 1 AND i.is_unique = 1 AND NOT EXISTS (
                  SELECT 1 FROM sys.index_columns ic WHERE ic.object_id = i.object_id
                    AND ic.index_id = i.index_id AND ic.key_ordinal <> ic.column_id)))
              AND NOT EXISTS (SELECT 1 FROM sys.columns x WHERE x.object_id = t.object_id
                  AND (x.is_computed = 1 OR x.is_sparse = 1 OR x.is_hidden = 1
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
                schema.IsDBNull(6) ? null : schema.GetInt32(6), schema.GetBoolean(7)));
        }
        return rows.Select(r => r.Image != null && r.AllocationId is long id && layouts.TryGetValue(id, out var columns)
            ? r with { Columns = columns, QualifiedTable = tables.GetValueOrDefault(id) } : r).ToArray();
    }
}
