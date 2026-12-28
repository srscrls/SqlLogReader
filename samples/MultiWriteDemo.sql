-- Run once with unused table and backup names. Supply SQLLOG_MULTI_FROM
-- to MultiFragmentWriteWithoutInsert with SQLLOG_MULTI_MODE=Raw or Compressed.
USE SqlLogReaderDemo;
GO
SET XACT_ABORT ON;
SET IMPLICIT_TRANSACTIONS OFF;
IF @@TRANCOUNT <> 0 OR DB_NAME() <> N'SqlLogReaderDemo' OR OBJECT_ID('dbo.MultiWriteE428') IS NOT NULL
    THROW 50000, 'Use an unused fixture and no enclosing transaction.', 1;

CREATE TABLE dbo.MultiWriteE428(Id int PRIMARY KEY CLUSTERED,
    V varchar(max) NOT NULL, N nvarchar(max) NOT NULL, B varbinary(max) NOT NULL);
INSERT dbo.MultiWriteE428 VALUES(1, REPLICATE(CAST('abcd' AS varchar(max)),5000),
    REPLICATE(CAST(N'ABCD' AS nvarchar(max)),2500),
    CONVERT(varbinary(max),REPLICATE(CAST('1234' AS varchar(max)),5000)));
WAITFOR DELAY '00:00:01';
SELECT CONVERT(varchar(23),DATEADD(millisecond,-100,GETDATE()),121) AS SQLLOG_MULTI_FROM;
DECLARE @v varchar(max) = REPLICATE(CAST('Z''XY' AS varchar(max)),2100);
DECLARE @n nvarchar(max) = REPLICATE(CAST(NCHAR(945)+NCHAR(26481) AS nvarchar(max)),2100);
DECLARE @b varbinary(max) = 0x00FF80 + CONVERT(varbinary(max),REPLICATE(CAST('Q' AS varchar(max)),8397));
UPDATE dbo.MultiWriteE428 SET V.WRITE(@v,7891,8400) WHERE Id=1;
UPDATE dbo.MultiWriteE428 SET N.WRITE(@n,3921,4200) WHERE Id=1;
UPDATE dbo.MultiWriteE428 SET B.WRITE(@b,7801,8400) WHERE Id=1;
DELETE dbo.MultiWriteE428 WHERE Id=1;

DECLARE @folder nvarchar(260) = CONVERT(nvarchar(260), SERVERPROPERTY('InstanceDefaultBackupPath'));
DECLARE @compressed nvarchar(512) = @folder + N'\MultiWriteE428.trn';
DECLARE @raw nvarchar(512) = @folder + N'\MultiWriteE428Raw.trn';
BACKUP LOG SqlLogReaderDemo TO DISK=@compressed WITH COPY_ONLY, COMPRESSION, CHECKSUM;
BACKUP LOG SqlLogReaderDemo TO DISK=@raw WITH COPY_ONLY, NO_COMPRESSION, CHECKSUM;
