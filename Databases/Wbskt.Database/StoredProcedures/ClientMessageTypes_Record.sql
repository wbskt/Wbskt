-- Adds a batch of received messages, already summed per client and type, to dbo.ClientMessageTypes.
-- A new type is stored only while the client has fewer than @MaxPerClient, so a client cannot grow
-- the table without bound by varying types; the newest new types are kept first. A client deleted
-- meanwhile is skipped rather than failing the batch. A new type's FirstSeenAt is the earliest message
-- of the batch that first carried it.
-- One transaction, and the rows a batch reads are held (UPDLOCK, HOLDLOCK) until it commits, so two
-- batches recording the same type run one after the other. FORCESEEK keeps the UPDATE from scanning,
-- and so locking, the whole table when it is small. Without the hints a batch whose UPDATE found
-- no row could then find the row another batch had just inserted and insert nothing, losing its count
-- with no error. A batch that loses a deadlock rolls back whole and is retried, rather than keeping
-- counts it already added.
CREATE PROCEDURE dbo.ClientMessageTypes_Record
    @Tallies dbo.ClientMessageTypeTallyTableType READONLY,
    -- The previous image's batch, without first-seen times (taken as LastSeenAt). Only for the image
    -- running while the migrator is ahead of it; dropped in the release after (#1142).
    @Rows dbo.ClientMessageTypeTableType READONLY,
    @MaxPerClient INT = 100
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @Batch TABLE (
        ClientId      INT            NOT NULL,
        Type          NVARCHAR(100)  NOT NULL,
        MessageCount  INT            NOT NULL,
        FirstSeenAt   DATETIME2(3)   NOT NULL,
        LastSeenAt    DATETIME2(3)   NOT NULL,
        SamplePayload NVARCHAR(4000) NULL,
        PRIMARY KEY (ClientId, Type)
    );

    INSERT INTO @Batch (ClientId, Type, MessageCount, FirstSeenAt, LastSeenAt, SamplePayload)
    SELECT
        ClientId,
        Type,
        MessageCount,
        FirstSeenAt,
        LastSeenAt,
        SamplePayload
    FROM @Tallies
    UNION ALL
    SELECT
        ClientId,
        Type,
        MessageCount,
        LastSeenAt,
        LastSeenAt,
        SamplePayload
    FROM @Rows;

    BEGIN TRANSACTION;

    UPDATE t
    SET
        MessageCount = t.MessageCount + r.MessageCount,
        LastSeenAt = IIF(r.LastSeenAt > t.LastSeenAt, r.LastSeenAt, t.LastSeenAt),
        SamplePayload = IIF(r.LastSeenAt >= t.LastSeenAt AND r.SamplePayload IS NOT NULL, r.SamplePayload, t.SamplePayload)
    FROM dbo.ClientMessageTypes t WITH (UPDLOCK, HOLDLOCK, FORCESEEK)
    INNER JOIN @Batch r ON r.ClientId = t.ClientId AND r.Type = t.Type;

    INSERT INTO dbo.ClientMessageTypes (ClientId, Type, MessageCount, FirstSeenAt, LastSeenAt, SamplePayload)
    SELECT n.ClientId, n.Type, n.MessageCount, n.FirstSeenAt, n.LastSeenAt, n.SamplePayload
    FROM (
        SELECT r.ClientId, r.Type, r.MessageCount, r.FirstSeenAt, r.LastSeenAt, r.SamplePayload, ROW_NUMBER() OVER (PARTITION BY r.ClientId ORDER BY r.LastSeenAt DESC) AS Position
        FROM @Batch r
        WHERE NOT EXISTS (SELECT 1 FROM dbo.ClientMessageTypes t WITH (UPDLOCK, HOLDLOCK) WHERE t.ClientId = r.ClientId AND t.Type = r.Type)
          AND EXISTS (SELECT 1 FROM dbo.Clients c WHERE c.Id = r.ClientId)
    ) n
    WHERE n.Position + (SELECT COUNT(*) FROM dbo.ClientMessageTypes t WHERE t.ClientId = n.ClientId) <= @MaxPerClient;

    COMMIT TRANSACTION;
END
GO
