SET NOCOUNT ON;
SET XACT_ABORT ON;

IF @@TRANCOUNT <> 0 OR @Cutoff IS NULL OR @Cutoff > DATEADD(day, -30, SYSUTCDATETIME())
    OR @BatchLimit IS NULL OR @BatchLimit < 0
    THROW 51001, 'Invalid attempt retention parameters or ambient transaction.', 1;

DECLARE @LockResult int;
EXEC @LockResult = sys.sp_getapplock @Resource = 'PriceCollectionAttemptRetention',
    @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0;
IF @LockResult < 0
    THROW 51002, 'Attempt retention lock unavailable.', 1;

BEGIN TRY
    CREATE TABLE #Expired (Id uniqueidentifier NOT NULL PRIMARY KEY);
    WITH Ranked AS (
        SELECT Id, RecordedAt,
            ROW_NUMBER() OVER (
                PARTITION BY WatchedInstrumentId
                ORDER BY RecordedAt DESC, ScheduledFor DESC, Id DESC
            ) AS Position
        FROM dbo.PriceCollectionAttempts
    )
    INSERT #Expired (Id)
    SELECT Id FROM Ranked WHERE RecordedAt < @Cutoff AND Position > 1
    OPTION (MAXDOP 1);

    DECLARE @Eligible bigint = ROWCOUNT_BIG(), @Removed bigint = 0, @Batches int = 0;
    CREATE TABLE #Batch (Id uniqueidentifier NOT NULL PRIMARY KEY);
    WHILE @Batches < @BatchLimit AND @Removed < @Eligible
    BEGIN
        DELETE TOP (1000) FROM #Expired OUTPUT deleted.Id INTO #Batch;
        DECLARE @Expected int = @@ROWCOUNT;
        IF @Expected = 0 BREAK;

        DELETE attempt
        FROM #Batch AS batch
        INNER JOIN dbo.PriceCollectionAttempts AS attempt ON attempt.Id = batch.Id
        WHERE attempt.RecordedAt < @Cutoff
        OPTION (FORCE ORDER, LOOP JOIN, MAXDOP 1);

        DECLARE @Deleted int = @@ROWCOUNT;
        SET @Removed += @Deleted;
        SET @Batches += 1;
        TRUNCATE TABLE #Batch;
        IF @Deleted <> @Expected
            THROW 51003, 'Attempt retention candidates changed. Re-run preview.', 1;
        IF @Removed < @Eligible AND @Batches < @BatchLimit
            WAITFOR DELAY '00:00:00.100';
    END;

    DROP TABLE #Expired, #Batch;
    EXEC sys.sp_releaseapplock @Resource = 'PriceCollectionAttemptRetention', @LockOwner = 'Session';
    SELECT @Eligible AS Eligible, @Removed AS Removed, @Eligible - @Removed AS Remaining;
END TRY
BEGIN CATCH
    EXEC sys.sp_releaseapplock @Resource = 'PriceCollectionAttemptRetention', @LockOwner = 'Session';
    THROW;
END CATCH;
