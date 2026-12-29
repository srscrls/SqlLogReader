using Microsoft.Data.SqlClient;
using SqlLogReader.Engine;
using SqlLogReader.SqlServer.Readers;
using Xunit;

namespace SqlLogReader.IntegrationTests;

public partial class ProcedureTests
{
    [DemoFact("SQLLOG_CONSTRAINTS")]
    public async Task ConstraintRoundTrip()
    {
        using var db = Connect();
        await db.OpenAsync();
        using var cmd = db.CreateCommand();
        cmd.CommandTimeout = 180;
        async Task<string> Scalar(string sql)
        {
            cmd.CommandText = sql;
            return Convert.ToString(await cmd.ExecuteScalarAsync())!;
        }
        async Task Execute(string sql)
        {
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync();
        }
        string suffix = Guid.NewGuid().ToString("N");
        string parent = $"[dbo].[Parent{suffix}]", child = $"[dbo].[Child{suffix}]";
        string survivor = $"[dbo].[Other{suffix}]";
        string snapshot = $"""
            DECLARE @id int=OBJECT_ID('{child}');
            SELECT (SELECT * FROM {child} ORDER BY Id FOR JSON PATH, INCLUDE_NULL_VALUES) +
                (SELECT name, parent_column_id, definition FROM sys.default_constraints
                 WHERE parent_object_id=@id ORDER BY name FOR JSON PATH) +
                (SELECT name, parent_column_id, definition, is_disabled, is_not_trusted FROM sys.check_constraints
                 WHERE parent_object_id=@id ORDER BY name FOR JSON PATH) +
                (SELECT f.name,OBJECT_NAME(f.referenced_object_id) AS target, k.constraint_column_id,
                    k.parent_column_id,k.referenced_column_id,f.delete_referential_action,f.update_referential_action
                 FROM sys.foreign_keys f JOIN sys.foreign_key_columns k ON f.object_id=k.constraint_object_id
                 WHERE f.parent_object_id=@id ORDER BY f.name,k.constraint_column_id FOR JSON PATH)
            """;
        var before = await Scalar("SELECT MAX([Current LSN]) FROM sys.fn_dblog(NULL,NULL)");
        try
        {
            await Execute($"""
                CREATE TABLE {survivor} (K int PRIMARY KEY);
                INSERT {survivor} VALUES (5);
                CREATE TABLE {parent} (A int NOT NULL,B int NOT NULL,PRIMARY KEY (B,A));
                INSERT {parent} VALUES (2,1);
                CREATE TABLE {child} (
                    Id int PRIMARY KEY, X int, Y int, OtherId int,
                    Stamp datetime2(7) DEFAULT SYSUTCDATETIME(),
                    Amount int CONSTRAINT [DF{suffix}] DEFAULT ((1+2)*3)
                        CONSTRAINT [Positive{suffix}] CHECK (Amount>0),
                    Label nvarchar(40) DEFAULT (UPPER(N'café; test')),
                    CONSTRAINT [Range{suffix}] CHECK (X<Y AND Amount BETWEEN 1 AND 99),
                    CONSTRAINT [Composite{suffix}] FOREIGN KEY(X,Y) REFERENCES {parent}(B,A)
                        ON DELETE CASCADE ON UPDATE SET NULL,
                    FOREIGN KEY(OtherId) REFERENCES {survivor}(K));
                INSERT {child}(Id,X,Y,OtherId) VALUES (1,1,2,5);
                """);
            string expected = await Scalar(snapshot);
            await Execute($"DROP TABLE {child}; DROP TABLE {parent};");
            string folder = await Scalar("SELECT CONVERT(nvarchar(260),SERVERPROPERTY('InstanceDefaultBackupPath'))");
            string path = Path.Combine(folder, "Constraints" + suffix + ".trn");
            cmd.Parameters.AddWithValue("@path", path);
            await Execute("BACKUP LOG SqlLogReaderDemo TO DISK=@path WITH COPY_ONLY,CHECKSUM,COMPRESSION");
            foreach (string? source in new string?[] { null, path })
            {
                var rows = (await new TransactionLogReader().ReadAsync("localhost", "SqlLogReaderDemo",
                    10000, true, default, backupPath: source)).Where(r => string.CompareOrdinal(r.Lsn, before) > 0).ToArray();
                var ddl = DdlDecoder.Decode(rows);
                var create = Assert.Single(ddl, o => o.ObjectName == child && o.Action == "CREATE");
                var drop = Assert.Single(ddl, o => o.ObjectName == child && o.Action == "DROP");
                var principal = Assert.Single(ddl, o => o.ObjectName == parent && o.Action == "DROP");
                Assert.Equal("Schema and 1 row", drop.Recovery);
                Assert.Contains("PRIMARY KEY CLUSTERED ([B] ASC, [A] ASC)", principal.Undo);
                Assert.Contains("VALUES (2, 1)", principal.Undo);
                Assert.StartsWith(create.Sql!, drop.Undo);
                Assert.Equal(drop.Sql, create.Undo);
                Assert.Contains("ON DELETE CASCADE ON UPDATE SET NULL", create.Sql);
                var incomplete = DdlDecoder.Decode(rows.Where(r => r.Catalog != "syssingleobjrefs"));
                Assert.Null(Assert.Single(incomplete, o => o.Row.Lsn == drop.Row.Lsn).Undo);
                using var tx = db.BeginTransaction();
                cmd.Transaction = tx;
                try
                {
                    await Execute(principal.Undo!);
                    await Execute(drop.Undo!);
                    Assert.Equal(expected, await Scalar(snapshot));
                    async Task Reject(string sql)
                    {
                        var error = await Assert.ThrowsAsync<SqlException>(() => Execute(sql));
                        Assert.Equal(547, error.Number);
                    }
                    await Reject($"UPDATE {child} SET Amount=-1");
                    await Reject($"UPDATE {child} SET Amount=100");
                    await Reject($"UPDATE {child} SET OtherId=999");
                    await Execute($"DELETE FROM {parent}");
                    Assert.Equal("0", await Scalar($"SELECT COUNT(*) FROM {child}"));
                    await Execute($"INSERT {parent} VALUES (2,1); INSERT {child}(Id,X,Y) VALUES (2,1,2)");
                    Assert.Equal("9", await Scalar($"SELECT Amount FROM {child} WHERE Stamp IS NOT NULL AND Label=UPPER(N'café; test')"));
                    await Execute($"UPDATE {parent} SET B=3");
                    Assert.Equal("1", await Scalar($"SELECT COUNT(*) FROM {child} WHERE X IS NULL AND Y IS NULL"));
                    await Execute(create.Undo!);
                    await Execute(create.Sql!);
                    await Execute(drop.Sql!);
                }
                finally { tx.Rollback(); cmd.Transaction = null; }
            }
        }
        finally
        {
            await Execute($"DROP TABLE IF EXISTS {child}; DROP TABLE IF EXISTS {parent}; DROP TABLE IF EXISTS {survivor};");
        }
    }
}
