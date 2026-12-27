-- Run against the original business database before upgrading coordinator instances.
-- Quiesce XA writers for this schema change. Existing registrations and markers are retained.
-- For another name, set the session context key xasharp.registration_table first, as in branch-outcomes.sql.
SET XACT_ABORT ON;
BEGIN TRANSACTION;

DECLARE @registration nvarchar(300) = ISNULL(CONVERT(nvarchar(300), SESSION_CONTEXT(N'xasharp.registration_table')), N'dbo.XaBranchRegistration');
IF PARSENAME(@registration, 3) IS NOT NULL
    THROW 51005, 'Name the XASharp registration table as schema.table.', 1;
SET @registration = QUOTENAME(PARSENAME(@registration, 2)) + N'.' + QUOTENAME(PARSENAME(@registration, 1));
DECLARE @nullable int = COLUMNPROPERTY(OBJECT_ID(@registration), N'SqlTransactionId', 'AllowsNull');
IF @nullable IS NULL
    THROW 51004, 'Expected the SqlTransactionId column of the XASharp registration table in the participant database.', 1;

IF @nullable = 0
BEGIN
    DECLARE @sql nvarchar(max) = REPLACE(N'
    DROP INDEX IX_XaBranchRegistration_SqlTransactionId ON {registration};
    ALTER TABLE {registration} ALTER COLUMN SqlTransactionId bigint NULL;
    CREATE INDEX IX_XaBranchRegistration_SqlTransactionId ON {registration} (SqlTransactionId);', N'{registration}', @registration);
    EXEC sys.sp_executesql @sql;
END;

COMMIT;
