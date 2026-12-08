-- Install once in the application database that contains the business changes.
SET XACT_ABORT ON;
BEGIN TRANSACTION;

CREATE TABLE dbo.XaBranchRegistration
(
    Xid varchar(266) COLLATE Latin1_General_100_BIN2 NOT NULL PRIMARY KEY,
    -- NULL reserves this XID for a confirmed rollback before a data session was handed out.
    SqlTransactionId bigint NULL
);
CREATE INDEX IX_XaBranchRegistration_SqlTransactionId
    ON dbo.XaBranchRegistration (SqlTransactionId);

CREATE TABLE dbo.XaBranchCommit
(
    Xid varchar(266) COLLATE Latin1_General_100_BIN2 NOT NULL PRIMARY KEY,
    SqlTransactionId bigint NOT NULL
);

COMMIT;
