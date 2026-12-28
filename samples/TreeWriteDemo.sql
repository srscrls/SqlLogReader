-- Use unused names and an established log backup chain. Run TreeWriteWithoutInsert
-- with SQLLOG_TREE_FROM below and SQLLOG_TREE_MODE=Raw or Compressed.
USE SqlLogReaderDemo;
GO
SET XACT_ABORT ON;
SET IMPLICIT_TRANSACTIONS OFF;
IF @@TRANCOUNT <> 0 OR DB_NAME() <> N'SqlLogReaderDemo' OR OBJECT_ID('dbo.TreeWriteH431') IS NOT NULL
    THROW 50000, 'Use an unused fixture and no enclosing transaction.', 1;
CREATE TABLE dbo.TreeWriteH431(Id int PRIMARY KEY CLUSTERED, V varchar(max), N nvarchar(max), B varbinary(max));
INSERT dbo.TreeWriteH431 VALUES(1, REPLICATE(CAST('abcd' AS varchar(max)),6500000),
    REPLICATE(CAST(N'ABCD' AS nvarchar(max)),3250000),
    CONVERT(varbinary(max),REPLICATE(CAST('1234' AS varchar(max)),6500000)));
WAITFOR DELAY '00:00:01';
SELECT CONVERT(varchar(23),DATEADD(millisecond,-100,GETDATE()),121) AS SQLLOG_TREE_FROM;

UPDATE dbo.TreeWriteH431 SET V.WRITE('X''YZQR',8037,6) WHERE Id=1;
UPDATE dbo.TreeWriteH431 SET V.WRITE('XY',100,10) WHERE Id=1;
UPDATE dbo.TreeWriteH431 SET V.WRITE('XYZ123',200,3) WHERE Id=1;
UPDATE dbo.TreeWriteH431 SET N.WRITE(NCHAR(945)+NCHAR(26481)+N'XYZQ',4017,6) WHERE Id=1;
UPDATE dbo.TreeWriteH431 SET N.WRITE(N'XY',100,10) WHERE Id=1;
UPDATE dbo.TreeWriteH431 SET N.WRITE(NCHAR(945)+NCHAR(26481)+N'X123',200,3) WHERE Id=1;
UPDATE dbo.TreeWriteH431 SET B.WRITE(0x00ff80270102,8037,6) WHERE Id=1;
UPDATE dbo.TreeWriteH431 SET B.WRITE(0x00FF,100,10) WHERE Id=1;
UPDATE dbo.TreeWriteH431 SET B.WRITE(0xFF8000010203,200,3) WHERE Id=1;
DELETE dbo.TreeWriteH431 WHERE Id=1;

DECLARE @folder nvarchar(260) = CONVERT(nvarchar(260), SERVERPROPERTY('InstanceDefaultBackupPath'));
DECLARE @compressed nvarchar(512) = @folder + N'\TreeWriteH431.trn';
DECLARE @raw nvarchar(512) = @folder + N'\TreeWriteH431Raw.trn';
BACKUP LOG SqlLogReaderDemo TO DISK=@compressed WITH COPY_ONLY, COMPRESSION, CHECKSUM;
BACKUP LOG SqlLogReaderDemo TO DISK=@raw WITH COPY_ONLY, NO_COMPRESSION, CHECKSUM;
