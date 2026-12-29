using SqlLogReader.Engine;
using SqlLogReader.SqlServer.Readers;
using Xunit;

namespace SqlLogReader.IntegrationTests;

public partial class ProcedureTests
{
    // Point SQLLOG_ORDER_STATUS at the trusted demo script. Never overwrite an existing table.
    [DemoFact("SQLLOG_ORDER_STATUS")]
    public async Task DroppedTableRoundTrip()
    {
        var script = await File.ReadAllTextAsync(Environment.GetEnvironmentVariable("SQLLOG_ORDER_STATUS")!);
        int end = script.LastIndexOf("drop table Order_Status", StringComparison.OrdinalIgnoreCase);
        Assert.True(end > 0);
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
        const string snapshot = """
            SELECT (SELECT * FROM dbo.Order_Status ORDER BY OrderStatusRef FOR JSON PATH, INCLUDE_NULL_VALUES) +
                (SELECT c.name,c.system_type_id,c.max_length,c.is_nullable,c.is_identity,d.name AS df,d.definition
                 FROM sys.columns c LEFT JOIN sys.default_constraints d ON d.object_id=c.default_object_id
                 WHERE c.object_id=OBJECT_ID('dbo.Order_Status') ORDER BY c.column_id FOR JSON PATH) +
                (SELECT i.name,i.type,i.is_primary_key,i.is_unique_constraint,ic.column_id,ic.key_ordinal,ic.is_descending_key
                 FROM sys.indexes i JOIN sys.index_columns ic ON i.index_id=ic.index_id AND i.object_id=ic.object_id
                 WHERE i.object_id=OBJECT_ID('dbo.Order_Status') ORDER BY i.name,ic.key_ordinal FOR JSON PATH)
            """;
        Assert.Equal("", await Scalar("SELECT OBJECT_ID('dbo.Order_Status')"));
        var before = await Scalar("SELECT MAX([Current LSN]) FROM sys.fn_dblog(NULL,NULL)");
        var probe = "Recovered" + Guid.NewGuid().ToString("N");
        await Execute(script[..end]);
        string expected;
        try { expected = await Scalar(snapshot); }
        finally { await Execute("DROP TABLE dbo.Order_Status"); }
        await Execute($"""
            CREATE TABLE dbo.[{probe}] (Id int IDENTITY(10,2) PRIMARY KEY, Amount int,
                Label nvarchar(18) DEFAULT ('hi'), INDEX ix NONCLUSTERED (Amount DESC,Label ASC));
            INSERT dbo.[{probe}] (Amount) VALUES (10),(20);
            UPDATE dbo.[{probe}] SET Amount=30 WHERE Id=10;
            DELETE dbo.[{probe}] WHERE Id=12;
            DROP TABLE dbo.[{probe}];
            CREATE TABLE dbo.[{probe}Heap] (Id int, Label varchar(12), INDEX ix NONCLUSTERED (Id));
            INSERT dbo.[{probe}Heap] VALUES (1,'example');
            DROP TABLE dbo.[{probe}Heap];
            """);
        string folder = await Scalar("SELECT CONVERT(nvarchar(260),SERVERPROPERTY('InstanceDefaultBackupPath'))");
        string path = Path.Combine(folder, probe + ".trn");
        cmd.Parameters.AddWithValue("@path", path);
        await Execute("BACKUP LOG SqlLogReaderDemo TO DISK=@path WITH COPY_ONLY,CHECKSUM,COMPRESSION");
        foreach (var source in new string?[] { null, path })
        {
            var sample = await new TransactionLogReader().ReadAsync("localhost", "SqlLogReaderDemo", 10000,
                true, default, backupPath: source);
            var rows = sample.Where(r => string.CompareOrdinal(r.Lsn, before) > 0).ToArray();
            var operations = DdlDecoder.Decode(rows);
            var create = Assert.Single(operations, o => o.ObjectName == "[dbo].[Order_Status]" && o.Action == "CREATE");
            var drop = Assert.Single(operations, o => o.ObjectName == create.ObjectName && o.Action == "DROP");
            Assert.Equal("Schema and 55 rows", drop.Recovery);
            Assert.Equal("DROP TABLE [dbo].[Order_Status];", create.Undo);
            Assert.Equal(create.Undo, drop.Sql);
            var decoded = RowDecoder.DecodeSample(rows);
            var commands = LogCommand.Group(decoded);
            var inserts = commands.Where(c => c.Row.TableName == "dbo.Order_Status").ToArray();
            Assert.Equal(55, inserts.Length);
            Assert.All(inserts, c =>
            {
                Assert.Equal("INSERT", c.Name);
                Assert.Equal(3, c.Entries.Count);
                Assert.StartsWith("INSERT INTO", c.Row.CommandSql);
                Assert.StartsWith("DELETE FROM [dbo].[Order_Status]\nWHERE [OrderStatusRef] =", c.Row.UndoSql);
            });
            var heap = Assert.Single(operations, o => o.ObjectName == $"[dbo].[{probe}Heap]" && o.Action == "DROP");
            Assert.Equal("Schema and 1 row", heap.Recovery);
            var extra = Assert.Single(operations, o => o.ObjectName == $"[dbo].[{probe}]" && o.Action == "DROP");
            Assert.Equal("Schema and 1 row", extra.Recovery);
            Assert.Contains("IDENTITY(10,2)", extra.Undo);
            Assert.Contains("[Amount] DESC", extra.Undo);
            var changes = commands.Where(c => c.Row.TableName == "dbo." + probe).Select(c => c.Row).ToArray();
            Assert.Contains(changes, r => r.IsUpdate && r.CommandSql!.Contains("[Amount] = 30") && r.UndoSql!.Contains("[Amount] = 10"));
            Assert.Contains(changes, r => r.Operation == "LOP_DELETE_ROWS" && r.UndoSql!.Contains("IDENTITY_INSERT"));

            var partial = DdlDecoder.Decode(rows.Where(r => r.Lsn != inserts[0].Row.Lsn));
            Assert.Contains(partial, o => o.Row.Lsn == drop.Row.Lsn && o.Recovery.StartsWith("Schema only"));
            using var tx = db.BeginTransaction();
            cmd.Transaction = tx;
            try
            {
                await Execute(drop.Undo!);
                Assert.Equal(expected, await Scalar(snapshot));
                await Execute(string.Join("\n", inserts.Reverse().Select(c => c.Row.UndoSql)));
                Assert.Equal("0", await Scalar("SELECT COUNT(*) FROM dbo.Order_Status"));
                await Execute(create.Undo!);
                await Execute(create.Sql!);
                await Execute(string.Join("\n", inserts.Select(c => c.Row.CommandSql)));
                Assert.Equal(expected, await Scalar(snapshot));
                await Execute(heap.Undo!);
                Assert.Equal("example", await Scalar($"SELECT Label FROM dbo.[{probe}Heap] WHERE Id=1"));
                await Execute(extra.Undo!);
                Assert.Equal("30", await Scalar($"SELECT Amount FROM dbo.[{probe}] WHERE Id=10"));
            }
            finally { tx.Rollback(); cmd.Transaction = null; }
        }
    }
}
