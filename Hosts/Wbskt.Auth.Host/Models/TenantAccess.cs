namespace Wbskt.Auth.Host.Models;

/// <summary>What a row of <c>dbo.TenantAccess_GetBy_UserId</c> names: a role the user holds, or a permission.</summary>
public enum TenantAccessKind
{
    Role,
    Permission
}

/// <summary>A role (its name) or a permission (its slug) a user holds tenant-wide in a tenant.</summary>
public sealed record TenantAccessGrant(int TenantId, TenantAccessKind Kind, string Name);
