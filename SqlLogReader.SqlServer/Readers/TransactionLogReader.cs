using Microsoft.Data.SqlClient;
using SqlLogReader.Core.Interfaces;
using SqlLogReader.Core.Models;
using System.Data;

namespace SqlLogReader.SqlServer.Readers;

public sealed class TransactionLogReader : ITransactionLogReader
{
    public async Task<IReadOnlyList<LogRecord>> ReadAsync(string server, string database,
        int limit, bool trustServerCertificate, CancellationToken cancellationToken)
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
                [Context], [AllocUnitName], [Page ID], [Slot ID], [Log Record Length]
            FROM sys.fn_dblog(NULL, NULL);
            """;
        command.Parameters.Add("@limit", SqlDbType.Int).Value = limit;
        command.CommandTimeout = 30;

        var rows = new List<LogRecord>(limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        string? Value(int i) => reader.IsDBNull(i) ? null : reader.GetValue(i).ToString();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            rows.Add(new LogRecord(reader.GetString(0), Value(1), Value(2), Value(3),
                Value(4), Value(5), Value(6), Value(7)));
        }
        return rows;
    }
}
