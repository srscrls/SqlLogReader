using SqlLogReader.Core.Models;
using SqlLogReader.Engine;
using SqlLogReader.SqlServer.Readers;
using Xunit;

namespace SqlLogReader.IntegrationTests;

public partial class ProcedureTests
{
    // Regular backups advance the demo log chain. Retain all files for recovery.
    [DemoFact("SQLLOG_BACKUP_PAGES")]
    public async Task BackupPagesRequireAnExactPageBoundary()
    {
        using var db = Connect();
        await db.OpenAsync();
        using var cmd = db.CreateCommand();
        cmd.CommandTimeout = 300;
        cmd.CommandText = "SELECT CONVERT(nvarchar(260), SERVERPROPERTY('InstanceDefaultBackupPath'))";
        string folder = (string)(await cmd.ExecuteScalarAsync())!;
        string name = "BackupPage" + Guid.NewGuid().ToString("N");
        string table = "dbo." + name;
        async Task Execute(string sql)
        {
            cmd.Parameters.Clear();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync();
        }
        async Task<string> Backup(string suffix, bool regular = false)
        {
            string path = Path.Combine(folder, name + suffix + ".trn");
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("@file", path);
            cmd.CommandText = "BACKUP LOG SqlLogReaderDemo TO DISK=@file WITH CHECKSUM, COMPRESSION" +
                (regular ? "" : ", COPY_ONLY");
            await cmd.ExecuteNonQueryAsync();
            return path;
        }
        async Task<LogRecord[]> Read(string path, bool pages = true)
        {
            var rows = await new TransactionLogReader().ReadAsync("localhost", "SqlLogReaderDemo",
                1000, true, default, backupPath: path, filter: new(Table: name), useBackupPages: pages);
            Assert.DoesNotContain(rows, r => r.Operation == "LOP_INSERT_ROWS");
            return RowDecoder.DecodeSample(rows).Where(r => r.HasChanges || r.Operation == "LOP_DELETE_ROWS").ToArray();
        }
        void Basket(LogRecord row, string before, string after, int id = 6136494)
        {
            string Sql(string value) => $"UPDATE [SqlLogReaderDemo].[dbo].[{name}]\nSET [Basket] = N'{value}'\nWHERE [TransactionRef] = {id};";
            Assert.True(row.DecodeStatus == "Decoded", row.Details);
            Assert.Equal(Sql(after), row.CommandSql);
            Assert.Equal(Sql(before), row.UndoSql);
        }
        static void Version(LogRecord row)
        {
            Assert.True(row.DecodeStatus == "Rowversion only", row.Details);
            Assert.Contains(new DecodedValue("OrderActionRef", "tinyint", "1", "1"), row.Values);
            Assert.Null(row.CommandSql);
            Assert.Null(row.UndoSql);
        }
        static void Rejected(LogRecord row)
        {
            Assert.Contains("page LSN differs", row.CurrentImageError);
            Assert.Null(row.CurrentImage);
            Assert.Null(row.CommandSql);
            Assert.Null(row.UndoSql);
        }
        await Execute($"""
            CREATE TABLE {table} (TransactionRef int PRIMARY KEY CLUSTERED, LAT rowversion,
                Padding char(850), OrderActionRef tinyint, Narrative varchar(max), Basket varchar(40), Tail varchar(60));
            INSERT {table} (TransactionRef, OrderActionRef, Narrative, Basket, Tail)
                VALUES (6136494,1,'text','','tail'),(2,1,'text','','tail');
            """);
        try
        {
            await Backup("Seed", true);
            await Execute($"UPDATE {table} SET Basket='test123' WHERE TransactionRef=2");
            var first = await Backup("First", true);
            Basket(Assert.Single(await Read(first)), "", "test123", 2);
            await Execute($"UPDATE {table} SET OrderActionRef=1 WHERE TransactionRef=2");
            var second = await Backup("Second", true);
            Version(Assert.Single(await Read(second)));
            Rejected(Assert.Single(await Read(first)));

            async Task<LogRecord[]> Chain(string[] files, bool pages = false, int limit = 1000)
            {
                var rows = await new TransactionLogReader().ReadAsync("localhost", "SqlLogReaderDemo",
                    limit, true, default, backupPaths: files, filter: new(Table: name, TransactionStatus: "Committed"),
                    useBackupPages: pages);
                Assert.DoesNotContain(rows, r => r.Operation == "LOP_INSERT_ROWS");
                return RowDecoder.DecodeSample(rows);
            }
            var joined = await Chain([second, first], true);
            Assert.Equal(2, joined.Length);
            Basket(joined[0], "", "test123", 2);
            Version(joined[1]);
            Assert.Equal(joined[1].Lsn, Assert.Single(await Chain([first, second], limit: 1)).Lsn);
            Assert.Contains("duplicate", (await Assert.ThrowsAsync<InvalidDataException>(
                () => Chain([first, first]))).Message);

            await Execute($"UPDATE {table} SET Basket='test123' WHERE TransactionRef=6136494");
            await Execute($"UPDATE {table} SET OrderActionRef=1 WHERE TransactionRef=6136494");
            string both = await Backup("Both");
            var disabled = await Read(both, false);
            Assert.Equal(2, disabled.Length);
            Assert.All(disabled, r => Assert.True(!r.FromDbccPage && r.CommandSql == null && r.UndoSql == null));
            var pair = await Read(both);
            Assert.Equal(2, pair.Length);
            Assert.All(pair, r => Assert.True(r.FromDbccPage, r.CurrentImageError));
            Basket(pair[0], "", "test123");
            Version(pair[1]);

            await Execute($"UPDATE {table} SET Basket='other' WHERE TransactionRef=2");
            Assert.All(await Read(both), Rejected);
            var other = await Read(await Backup("Other"));
            Assert.Equal(3, other.Length);
            Assert.Equal(other[0].PageId, other[2].PageId);
            Basket(other[0], "", "test123");
            Version(other[1]);
            Basket(other[2], "test123", "other", 2);

            await Execute($"UPDATE {table} SET Basket='later' WHERE TransactionRef=6136494");
            string later = await Backup("Later");
            var next = await Read(later);
            Assert.Equal(4, next.Length);
            Basket(next[0], "", "test123");
            Basket(next[3], "test123", "later");
            var third = await Backup("Boundary", true);
            // Delete both before a background ghost cleanup can interrupt the page history.
            await Execute($"DELETE FROM {table} WHERE TransactionRef IN (6136494, 2)");
            Assert.All(await Read(later), Rejected);
            string final = await Backup("Deleted");
            Assert.Contains("Missing", (await Assert.ThrowsAsync<InvalidDataException>(
                () => Chain([first, final]))).Message);
            var deleted = (await Chain([third, final])).Where(r => r.SlotId == next[0].SlotId).ToArray();
            Assert.Equal(4, deleted.Length);
            Basket(deleted[0], "", "test123");
            Version(deleted[1]);
            Basket(deleted[2], "test123", "later");
            Assert.StartsWith("DELETE FROM", deleted[3].CommandSql);
            Assert.Contains("INSERT INTO", deleted[3].UndoSql);

            // A later DELETE supplies the reverse baseline across file boundaries.
            var history = await Chain([final, second, third, first]);
            var target = history.Where(r => r.SlotId == joined[0].SlotId && r.PageId == joined[0].PageId).ToArray();
            Assert.Equal(4, target.Length);
            Assert.All(target, r => Assert.False(r.FromDbccPage));
            Basket(target[0], "", "test123", 2);
            Version(target[1]);
            Basket(target[2], "test123", "other", 2);
            Assert.StartsWith("DELETE FROM", target[3].CommandSql);
            Assert.Contains("N'other'", target[3].UndoSql);
        }
        finally
        {
            await Execute($"DROP TABLE {table}");
        }
    }
}
