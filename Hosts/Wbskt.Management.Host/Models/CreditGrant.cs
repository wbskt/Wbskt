namespace Wbskt.Management.Host.Models;

/// <summary>One of a tenant's credit grants as stored (<c>dbo.TenantCreditGrants_GetByTenant</c>).</summary>
public sealed record CreditGrant(
    int Id,
    string Source,
    decimal Credits,
    decimal Drawn,
    DateTime GrantedAt,
    DateTime ExpiresAt,
    DateTime? RevokedAt,
    DateTime? HeldAt);
