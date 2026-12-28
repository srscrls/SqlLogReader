using SqlLogReader.Engine;
using SqlLogReader.SqlServer.Readers;
using Xunit;

namespace SqlLogReader.IntegrationTests;

public partial class ProcedureTests
{
    // Use a fresh suffix for each fixture. Prepare creates a demo table and two copy-only
    // backups. Reuse that suffix for Raw, Compressed and VSS while the log is retained.
    [DemoFact("SQLLOG_MIXED_MODE")]
    public async Task MixedTypesRoundTrip()
    {
        var mode = Environment.GetEnvironmentVariable("SQLLOG_MIXED_MODE");
        Assert.Contains(mode, new[] { "Prepare", "Raw", "Compressed", "VSS" });
        string suffix = Guid.Parse(Environment.GetEnvironmentVariable("SQLLOG_MIXED_ID")!).ToString("N");
        string name = "Mixed" + suffix;
        string table = "dbo." + name;
        using var db = Connect();
        await db.OpenAsync();
        using var cmd = db.CreateCommand();
        cmd.CommandTimeout = 180;
        cmd.CommandText = "SELECT CONVERT(nvarchar(260), SERVERPROPERTY('InstanceDefaultBackupPath'))";
        var folder = (string)(await cmd.ExecuteScalarAsync())!;
        string Backup(string kind) => Path.Combine(folder, name + kind + ".trn");
        const string fields = "Id,A,C,B,U,X,D,N,M,S,F,R,DayValue,ClockValue,DT,SD,DT2,Z,Payload,Flag";
        string insert = $"""
            INSERT {table} ({fields}) VALUES
            (1,1,'a''b',0,N'東京',0x010203,-123456789012345678901234567890.12345678,123.45,
             -1234567.8912,987.6543,1.2345678901234567,0.12345,'00010101','23:59:59.9999999',
             '1899-12-31T17:25:36.997','20250101','2024-02-29T14:32:01.1234',
             '2024-03-01T01:02:03.123+05:30',CONVERT(varbinary(max),REPLICATE(CAST('a' AS varchar(max)),17001)),NULL)
            """;
        string update = $"""
            UPDATE {table} SET A=0,C='xyz',B=1,U=N'αβ',X=0xFF00,D=0.00000001,N=-12.34,
              M=12345.6789,S=-10.0001,F=-9.12345678912345E60,R=-1.23E-10,DayValue='99991231',
              ClockValue='00:00:00.0000001',DT='2001-01-01T00:00:00.003',SD='2079-06-06T23:59:00',
              DT2='0001-01-01T00:00:00.0001',Z='2026-12-31T23:30:00.999-07:00',
              Payload=CONVERT(varbinary(max),REPLICATE(CAST('b' AS varchar(max)),20012)),Flag=1 WHERE Id=1
            """;
        string delete = $"DELETE FROM {table} WHERE Id=1";
        async Task Execute(string sql)
        {
            cmd.CommandText = sql;
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
        }
        if (mode == "Prepare")
        {
            cmd.CommandText = $"""
                CREATE TABLE {table} (Id int PRIMARY KEY CLUSTERED,A bit,C char(6),B bit,U nchar(5),
                  X binary(5),D decimal(38,8),N numeric(9,2),M money,S smallmoney,F float,R real,
                  DayValue date,ClockValue time(7),DT datetime,SD smalldatetime,DT2 datetime2(4),
                  Z datetimeoffset(3),Payload varbinary(max),Flag bit NULL,RV rowversion)
                """;
            await cmd.ExecuteNonQueryAsync();
            await Execute(insert);
            await Execute(update);
            await Execute(delete);
            foreach (string kind in new[] { "Compressed", "Raw" })
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("@path", Backup(kind));
                cmd.CommandText = "BACKUP LOG SqlLogReaderDemo TO DISK=@path WITH COPY_ONLY,CHECKSUM," +
                    (kind == "Raw" ? "NO_COMPRESSION" : "COMPRESSION");
                await cmd.ExecuteNonQueryAsync();
            }
            return;
        }

        var rows = await new TransactionLogReader().ReadAsync("localhost", "SqlLogReaderDemo", 1000, true,
            default, backupPath: mode == "VSS" ? null : Backup(mode!),
            filter: new(Table: name, TransactionStatus: "Committed"), useVss: mode == "VSS");
        var changes = RowDecoder.DecodeSample(rows).Where(r => r.TableName == table &&
            r.Context is "LCX_CLUSTERED" or "LCX_MARK_AS_GHOST" &&
            (r.IsUpdate || r.Operation is "LOP_INSERT_ROWS" or "LOP_DELETE_ROWS")).ToArray();
        foreach (var row in changes)
            output.WriteLine($"{row.Operation} {row.DecodeStatus} {row.Details?[..Math.Min(400, row.Details.Length)]}");
        Assert.Equal(3, changes.Length);
        Assert.All(changes, r =>
        {
            Assert.Equal("Decoded", r.DecodeStatus);
            Assert.Contains("RV (timestamp)", r.Details);
            Assert.DoesNotContain("[RV]", r.CommandSql);
            Assert.DoesNotContain("[RV]", r.UndoSql);
        });
        var reverse = RowDecoder.DecodeSample(rows.Where(r => r.TransactionId != changes[0].TransactionId).ToArray());
        foreach (var change in changes.Skip(1))
        {
            var recovered = Assert.Single(reverse, r => r.Lsn == change.Lsn);
            Assert.Equal(change.CommandSql, recovered.CommandSql);
            Assert.Equal(change.UndoSql, recovered.UndoSql);
        }

        using var tx = db.BeginTransaction();
        cmd.Transaction = tx;
        async Task<string[]> State()
        {
            cmd.CommandText = "SELECT " + string.Join(",", fields.Split(',').Select(f =>
                $"CONVERT(varbinary(max),[{f}])")) + $" FROM {table} WHERE Id=1";
            using var reader = await cmd.ExecuteReaderAsync();
            if (!await reader.ReadAsync()) return [];
            return Enumerable.Range(0, reader.FieldCount).Select(i =>
                reader.IsDBNull(i) ? "NULL" : Convert.ToHexString((byte[])reader[i])).ToArray();
        }
        await Execute(insert);
        var before = await State();
        await Execute(update);
        var after = await State();
        await Execute(delete);
        var statements = changes.Select(r => r.CommandSql).Concat(changes.Reverse().Select(r => r.UndoSql));
        foreach (var (sql, expected) in statements.Zip(new string[][] { before, after, [], after, before, [] }))
        {
            await Execute(sql!);
            Assert.Equal(expected, await State());
        }
        tx.Rollback();
    }
}
