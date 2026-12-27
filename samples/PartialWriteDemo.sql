-- Run once per case on a fresh SqlLogReaderDemo with an established backup chain.
-- Use an unused backup filename. Set @large=1 for the VSS-sized patches.
-- Run PartialWriteWithoutInsert with SQLLOG_WRITE_MODE=VSS, Raw or Compressed,
-- SQLLOG_WRITE_LARGE=0 or 1 and SQLLOG_WRITE_FROM set to the returned timestamp.
USE SqlLogReaderDemo;
GO
SET XACT_ABORT ON;
SET IMPLICIT_TRANSACTIONS OFF;
DECLARE @large bit = 0;
DECLARE @name sysname = CASE @large WHEN 1 THEN 'LobWriteDemoC426' ELSE 'LobWriteDemoB425' END;
IF @@TRANCOUNT <> 0 OR DB_NAME() <> N'SqlLogReaderDemo' OR OBJECT_ID(N'dbo.'+@name) IS NOT NULL
    THROW 50000, 'Use an empty fixture name and a session without an active transaction.', 1;
DECLARE @table nvarchar(260) = N'dbo.' + QUOTENAME(@name);
EXEC(N'CREATE TABLE '+@table+N'(Id int NOT NULL PRIMARY KEY CLUSTERED, V varchar(max) NOT NULL, N nvarchar(max) NOT NULL)');
DECLARE @v varchar(max) = REPLICATE(CAST('initial ''abc'' 0123456789|' AS varchar(max)),600)+'end1';
DECLARE @n nvarchar(max) = REPLICATE(CAST(N'initial ''abc'' '+NCHAR(26481)+NCHAR(20140)+N'|' AS nvarchar(max)),600)+N'end1';
DECLARE @sql nvarchar(max) = N'INSERT '+@table+N' VALUES(1,@v,@n)';
EXEC sys.sp_executesql @sql, N'@v varchar(max), @n nvarchar(max)', @v, @n;
WAITFOR DELAY '00:00:01';
SELECT CONVERT(varchar(23),DATEADD(millisecond,-100,GETDATE()),121) AS SQLLOG_WRITE_FROM;
IF @large=1
    EXEC(N'UPDATE '+@table+N' SET V.WRITE(REPLICATE(CAST(''Z'' AS varchar(max)),8040),0,8040),
        N.WRITE(REPLICATE(CAST(NCHAR(945) AS nvarchar(max)),4020),4020,4020) WHERE Id=1');
ELSE
    EXEC(N'UPDATE '+@table+N' SET V.WRITE(''Patch''''42'',125,8), N.WRITE(NCHAR(945)+NCHAR(946)+N''XY'',4250,4) WHERE Id=1');
EXEC(N'DELETE '+@table+N' WHERE Id=1');
DECLARE @folder nvarchar(260) = CONVERT(nvarchar(260), SERVERPROPERTY('InstanceDefaultBackupPath'));
DECLARE @compressed nvarchar(512) = @folder + N'\' + @name + N'.trn';
DECLARE @raw nvarchar(512) = @folder + N'\' + @name + N'Raw.trn';
BACKUP LOG SqlLogReaderDemo TO DISK=@compressed WITH COPY_ONLY, COMPRESSION, CHECKSUM;
BACKUP LOG SqlLogReaderDemo TO DISK=@raw WITH COPY_ONLY, NO_COMPRESSION, CHECKSUM;
