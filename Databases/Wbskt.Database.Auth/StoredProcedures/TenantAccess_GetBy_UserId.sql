-- What @UserId holds tenant-wide in each tenant they are an unsuspended member of, for the tenants list:
-- one row per role (Kind 'Role', the role's name) and per permission (Kind 'Permission', its slug).
-- Tenant-wide means no workspace (WorkspaceId NULL), so these are the roles and permissions the tenant
-- routes check; roles reached through groups count, as dbo.User_EffectivePermissions counts them.
-- A suspended member is left out here as dbo.Tenant_GetForUser leaves the tenant out.
CREATE PROCEDURE dbo.TenantAccess_GetBy_UserId
    @UserId INT
AS
BEGIN
    SET NOCOUNT ON;

    SELECT
        tm.TenantId,
        N'Role' AS Kind,
        r.Name
    FROM dbo.TenantMembers tm
    CROSS APPLY dbo.User_EffectiveRoles(@UserId, tm.TenantId, NULL, 1) er
    INNER JOIN dbo.Roles r ON r.Id = er.RoleId AND r.TenantId = tm.TenantId
    WHERE tm.UserId = @UserId
      AND tm.IsSuspended = 0

    UNION ALL

    SELECT
        tm.TenantId,
        N'Permission' AS Kind,
        ep.Slug AS Name
    FROM dbo.TenantMembers tm
    CROSS APPLY dbo.User_EffectivePermissions(@UserId, tm.TenantId, NULL, 1) ep
    WHERE tm.UserId = @UserId
      AND tm.IsSuspended = 0
    ORDER BY TenantId, Kind, Name;
END
GO
