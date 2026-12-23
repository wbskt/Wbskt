-- @TenantId's credit grants, newest first, @Take at a time: those before @BeforeId, or from the newest
-- when it is NULL. Each with what it held, what has been drawn of it, and whether it was revoked or is
-- held, so the caller can say what is left of it and why (the console's Plan & usage top-ups).
CREATE PROCEDURE dbo.TenantCreditGrants_GetByTenant
    @TenantId INT,
    @BeforeId INT = NULL,
    @Take     INT
AS
BEGIN
    SET NOCOUNT ON;

    SELECT TOP (@Take)
        g.Id,
        g.Source,
        g.Credits,
        g.Drawn,
        g.GrantedAt,
        g.ExpiresAt,
        g.RevokedAt,
        g.HeldAt
    FROM dbo.TenantCreditGrants g
    WHERE g.TenantId = @TenantId
      AND (@BeforeId IS NULL OR g.Id < @BeforeId)
    ORDER BY g.Id DESC;
END
GO
