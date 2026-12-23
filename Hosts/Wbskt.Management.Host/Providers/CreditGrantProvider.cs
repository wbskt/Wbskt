using System.Data;
using System.Text.Json;
using Wbskt.Infrastructure;
using Wbskt.Management.Host.Models;

namespace Wbskt.Management.Host.Providers;

internal sealed class CreditGrantProvider : BaseSqlProvider, ICreditGrantProvider
{
    public CreditGrantProvider(IConfiguration configuration) : base(configuration) { }

    public async Task<IReadOnlyCollection<CreditGrantState>> GetBySourcesAsync(IReadOnlyCollection<CreditGrantSource> sources, CancellationToken ct)
    {
        if (sources.Count == 0)
        {
            return [];
        }

        return await ExecuteCollectionAsync("dbo.TenantCreditGrants_GetBySources",
            p => p.Add("@Sources", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(sources),
            r => new CreditGrantState(
                r.GetString(r.GetOrdinal("Source")),
                r.GetString(r.GetOrdinal("SourceRef")),
                r.GetBoolean(r.GetOrdinal("Revoked")),
                r.GetInt32(r.GetOrdinal("HoldRevision"))),
            ct);
    }

    public Task<IReadOnlyCollection<CreditGrant>> GetByTenantAsync(int tenantId, int? beforeId, int take, CancellationToken ct)
    {
        return ExecuteCollectionAsync("dbo.TenantCreditGrants_GetByTenant", p =>
        {
            p.AddWithValue("@TenantId", tenantId);
            p.Add("@BeforeId", SqlDbType.Int).Value = (object?)beforeId ?? DBNull.Value;
            p.AddWithValue("@Take", take);
        }, r => new CreditGrant(
            r.GetInt32(r.GetOrdinal("Id")),
            r.GetString(r.GetOrdinal("Source")),
            r.GetDecimal(r.GetOrdinal("Credits")),
            r.GetDecimal(r.GetOrdinal("Drawn")),
            r.GetUtcDateTime("GrantedAt"),
            r.GetUtcDateTime("ExpiresAt"),
            r.GetNullableUtcDateTime("RevokedAt"),
            r.GetNullableUtcDateTime("HeldAt")), ct);
    }

    public async Task<bool> InsertAsync(int tenantId, decimal credits, DateTime grantedAtUtc, DateTime expiresAtUtc, string source, string sourceRef, CancellationToken ct)
    {
        return await ExecuteScalarAsync<int>("dbo.TenantCreditGrant_Insert", p =>
        {
            p.AddWithValue("@TenantId", tenantId);
            p.Add("@Credits", SqlDbType.Decimal).Value = credits;
            p.Add("@GrantedAt", SqlDbType.DateTime2).Value = grantedAtUtc;
            p.Add("@ExpiresAt", SqlDbType.DateTime2).Value = expiresAtUtc;
            p.AddWithValue("@Source", source);
            p.AddWithValue("@SourceRef", sourceRef);
        }, ct) == 1;
    }

    public async Task<bool> RevokeAsync(string source, string sourceRef, DateTime revokedAtUtc, CancellationToken ct)
    {
        return await ExecuteScalarAsync<int>("dbo.TenantCreditGrant_Revoke", p =>
        {
            p.AddWithValue("@Source", source);
            p.AddWithValue("@SourceRef", sourceRef);
            p.Add("@RevokedAt", SqlDbType.DateTime2).Value = revokedAtUtc;
        }, ct) == 1;
    }

    public async Task<bool> SetHoldAsync(string source, string sourceRef, bool held, int revision, DateTime atUtc, CancellationToken ct)
    {
        return await ExecuteScalarAsync<int>("dbo.TenantCreditGrant_SetHold", p =>
        {
            p.AddWithValue("@Source", source);
            p.AddWithValue("@SourceRef", sourceRef);
            p.AddWithValue("@Held", held);
            p.AddWithValue("@Revision", revision);
            p.Add("@At", SqlDbType.DateTime2).Value = atUtc;
        }, ct) == 1;
    }

    public Task<IReadOnlyCollection<ExpiringCreditGrant>> ClaimExpiringAsync(DateTime fromUtc, DateTime toUtc, DateTime atUtc, CancellationToken ct)
    {
        return ExecuteCollectionAsync("dbo.TenantCreditGrants_ClaimExpiring", p =>
        {
            p.Add("@From", SqlDbType.DateTime2).Value = fromUtc;
            p.Add("@To", SqlDbType.DateTime2).Value = toUtc;
            p.Add("@At", SqlDbType.DateTime2).Value = atUtc;
        }, r =>
        {
            int workspaces = r.GetOrdinal("WorkspaceIds");
            return new ExpiringCreditGrant(
                r.GetInt32(r.GetOrdinal("TenantId")),
                r.GetString(r.GetOrdinal("Source")),
                r.GetString(r.GetOrdinal("SourceRef")),
                r.GetDecimal(r.GetOrdinal("Remaining")),
                r.GetUtcDateTime("ExpiresAt"),
                r.IsDBNull(workspaces) ? [] : r.GetString(workspaces).Split(',').Select(int.Parse).ToArray());
        }, ct);
    }

    public Task ReleaseExpiryWarningAsync(string source, string sourceRef, CancellationToken ct)
    {
        return ExecuteNonQueryAsync("dbo.TenantCreditGrant_ReleaseExpiryWarning", p =>
        {
            p.AddWithValue("@Source", source);
            p.AddWithValue("@SourceRef", sourceRef);
        }, ct);
    }
}
