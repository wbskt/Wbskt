-- The previous image's batch shape, without FirstSeenAt. Kept so it can still record while the migrator
-- runs ahead of it; dropped in the release after, with ClientMessageTypes_Record's @Rows (#1142).
CREATE TYPE dbo.ClientMessageTypeTableType AS TABLE
(
    ClientId      INT            NOT NULL,
    Type          NVARCHAR(100)  NOT NULL,
    MessageCount  INT            NOT NULL,
    LastSeenAt    DATETIME2(3)   NOT NULL,
    SamplePayload NVARCHAR(4000) NULL,
    PRIMARY KEY (ClientId, Type)
);
GO
