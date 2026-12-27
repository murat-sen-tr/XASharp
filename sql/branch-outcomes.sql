-- Install once in the application database that contains the business changes.
-- For other names, create the schema and set both keys in the same session first:
--   EXEC sp_set_session_context N'xasharp.registration_table', N'ops.XaBranchRegistration';
--   EXEC sp_set_session_context N'xasharp.commit_table', N'ops.XaBranchCommit';
SET XACT_ABORT ON;
BEGIN TRANSACTION;

DECLARE @registration nvarchar(300) = ISNULL(CONVERT(nvarchar(300), SESSION_CONTEXT(N'xasharp.registration_table')), N'dbo.XaBranchRegistration'),
        @commit nvarchar(300) = ISNULL(CONVERT(nvarchar(300), SESSION_CONTEXT(N'xasharp.commit_table')), N'dbo.XaBranchCommit');
-- PARSENAME would silently ignore a database or server part.
DECLARE @parts int = LEN(CONCAT(PARSENAME(@registration, 3), PARSENAME(@commit, 3)));
SET @registration = QUOTENAME(PARSENAME(@registration, 2)) + N'.' + QUOTENAME(PARSENAME(@registration, 1));
SET @commit = QUOTENAME(PARSENAME(@commit, 2)) + N'.' + QUOTENAME(PARSENAME(@commit, 1));
IF @registration IS NULL OR @commit IS NULL OR @parts > 0
    THROW 51005, 'Name the XASharp outcome tables as schema.table.', 1;

DECLARE @sql nvarchar(max) = REPLACE(REPLACE(N'
CREATE TABLE {registration}
(
    Xid varchar(266) COLLATE Latin1_General_100_BIN2 NOT NULL PRIMARY KEY,
    -- NULL reserves this XID for a confirmed rollback before a data session was handed out.
    SqlTransactionId bigint NULL
);
CREATE INDEX IX_XaBranchRegistration_SqlTransactionId
    ON {registration} (SqlTransactionId);

CREATE TABLE {commit}
(
    Xid varchar(266) COLLATE Latin1_General_100_BIN2 NOT NULL PRIMARY KEY,
    SqlTransactionId bigint NOT NULL
);', N'{registration}', @registration), N'{commit}', @commit);
EXEC sys.sp_executesql @sql;

COMMIT;
