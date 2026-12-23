using Wbskt.Infrastructure;
using Wbskt.Infrastructure.Billing;
using Wbskt.Management.Host.Models;
using Wbskt.Management.Host.Providers;
using Wbskt.Management.Models;
using Wbskt.Models;
using Wbskt.Models.Admin;

namespace Wbskt.Management.Host.Services.Billing;

internal sealed class CreditTopUpService(ICreditGrantProvider grants, IWorkspacePlans plans, TimeProvider clock) : ICreditTopUpService
{
    private const int DefaultPageSize = 50;

    public async Task<Result<Page<CreditTopUpResponse>>> ListAsync(int workspaceId, PageRequest page, CancellationToken ct)
    {
        Result<long?> after = page.AfterKey();
        if (after.IsFailure)
        {
            return after.Error;
        }

        if (after.Value is > int.MaxValue or < 0)
        {
            return PageRequest.CursorInvalid;
        }

        WorkspacePlan plan = await plans.GetAsync(workspaceId, ct);
        if (plan.TenantId is not { } tenantId)
        {
            return new Page<CreditTopUpResponse> { Items = [] };
        }

        // One more than the page, so the last page says so without an empty page after it.
        int take = page.LimitOr(DefaultPageSize);
        IReadOnlyCollection<CreditGrant> rows = await grants.GetByTenantAsync(tenantId, (int?)after.Value, take + 1, ct);
        List<CreditGrant> items = rows.Take(take).ToList();
        DateTime now = clock.GetUtcNow().UtcDateTime;
        return new Page<CreditTopUpResponse>
        {
            Items = items.Select(g => ToResponse(g, now)).ToList(),
            NextCursor = rows.Count > take ? PageRequest.KeyCursor(items[^1].Id) : null
        };
    }

    private static CreditTopUpResponse ToResponse(CreditGrant grant, DateTime now)
    {
        CreditTopUpStatus status = StatusOf(grant, now);
        decimal left = grant.Credits - grant.Drawn;
        return new CreditTopUpResponse(
            grant.Source == StaffCreditGrants.Source ? CreditTopUpKind.Given : CreditTopUpKind.Bought,
            grant.Credits,
            status is CreditTopUpStatus.Active or CreditTopUpStatus.OnHold ? left : 0m,
            grant.Drawn,
            grant.GrantedAt.ToUtcOffset(),
            grant.ExpiresAt.ToUtcOffset(),
            status);
    }

    // As dbo.TenantCreditGrantBalance counts a grant live: not revoked, not held, and expiring after now.
    // A hold only says why credits that would otherwise count don't, so a spent or expired grant is that.
    private static CreditTopUpStatus StatusOf(CreditGrant grant, DateTime now)
    {
        if (grant.RevokedAt is not null)
        {
            return CreditTopUpStatus.Refunded;
        }

        if (grant.Drawn >= grant.Credits)
        {
            return CreditTopUpStatus.UsedUp;
        }

        if (grant.ExpiresAt <= now)
        {
            return CreditTopUpStatus.Expired;
        }

        return grant.HeldAt is null ? CreditTopUpStatus.Active : CreditTopUpStatus.OnHold;
    }
}
