using Moq;
using Wbskt.Infrastructure;
using Wbskt.Management.Host.Models;
using Wbskt.Management.Host.Providers;
using Wbskt.Management.Host.Services.Billing;
using Wbskt.Management.Models;
using Wbskt.Models;
using Wbskt.Models.Admin;
using Wbskt.Models.Billing;

namespace Wbskt.Host.Tests.ManagementHost;

public sealed class CreditTopUpServiceTests
{
    private static readonly DateTime Now = new(2026, 12, 23, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Bought = new(2026, 10, 2, 0, 0, 0, DateTimeKind.Utc);
    private readonly Mock<ICreditGrantProvider> _grants = new();

    [Fact]
    public async Task Each_top_up_says_what_is_left_of_it_and_when_it_runs_out()
    {
        _grants.Setup(x => x.GetByTenantAsync(3, null, 51, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Grant(9, "dodo", 10_000m, 2_600m, Now.AddDays(10)), Grant(8, StaffCreditGrants.Source, 500m, 0m, Now.AddDays(40))]);

        Result<Page<CreditTopUpResponse>> result = await Service().ListAsync(7, new PageRequest(), CancellationToken.None);

        Assert.Equal(
            [
                new CreditTopUpResponse(CreditTopUpKind.Bought, 10_000m, 7_400m, 2_600m, new DateTimeOffset(Bought), new DateTimeOffset(Now.AddDays(10)), CreditTopUpStatus.Active),
                new CreditTopUpResponse(CreditTopUpKind.Given, 500m, 500m, 0m, new DateTimeOffset(Bought), new DateTimeOffset(Now.AddDays(40)), CreditTopUpStatus.Active)
            ],
            result.Value.Items);
        Assert.Null(result.Value.NextCursor);
    }

    // A refund beats used up, used up beats expired, and expired beats a hold: each says why what is left
    // can't be spent, and only a hold keeps it, since releasing the hold gives it back.
    [Theory]
    [InlineData(true, true, 10, 1, CreditTopUpStatus.Refunded, 0)]
    [InlineData(false, true, 10, 1, CreditTopUpStatus.OnHold, 6)]
    [InlineData(false, true, 10, -1, CreditTopUpStatus.Expired, 0)]
    [InlineData(false, true, 16, 1, CreditTopUpStatus.UsedUp, 0)]
    [InlineData(false, false, 10, -1, CreditTopUpStatus.Expired, 0)]
    [InlineData(false, false, 10, 0, CreditTopUpStatus.Expired, 0)]
    [InlineData(false, false, 16, -1, CreditTopUpStatus.UsedUp, 0)]
    [InlineData(false, false, 16, 1, CreditTopUpStatus.UsedUp, 0)]
    public async Task A_top_up_that_cannot_be_spent_says_why(bool revoked, bool held, int drawn, int expiresInDays, CreditTopUpStatus status, int remaining)
    {
        CreditGrant grant = Grant(1, "dodo", 16m, drawn, Now.AddDays(expiresInDays)) with
        {
            RevokedAt = revoked ? Now.AddDays(-1) : null,
            HeldAt = held ? Now.AddDays(-1) : null
        };
        _grants.Setup(x => x.GetByTenantAsync(3, null, 51, It.IsAny<CancellationToken>())).ReturnsAsync([grant]);

        Result<Page<CreditTopUpResponse>> result = await Service().ListAsync(7, new PageRequest(), CancellationToken.None);

        CreditTopUpResponse topUp = Assert.Single(result.Value.Items);
        Assert.Equal((status, (decimal)remaining, (decimal)drawn), (topUp.Status, topUp.Remaining, topUp.Spent));
    }

    [Fact]
    public async Task A_full_page_hands_out_its_last_top_up_as_the_cursor_and_reads_on_from_it()
    {
        _grants.Setup(x => x.GetByTenantAsync(3, null, 3, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Grant(9, "dodo", 1m, 0m, Now.AddDays(1)), Grant(7, "dodo", 1m, 0m, Now.AddDays(1)), Grant(4, "dodo", 1m, 0m, Now.AddDays(1))]);
        _grants.Setup(x => x.GetByTenantAsync(3, 7, 3, It.IsAny<CancellationToken>()))
            .ReturnsAsync([Grant(4, "dodo", 1m, 0m, Now.AddDays(1))]);

        Result<Page<CreditTopUpResponse>> first = await Service().ListAsync(7, new PageRequest { Limit = 2 }, CancellationToken.None);
        Result<Page<CreditTopUpResponse>> second = await Service().ListAsync(7, new PageRequest { Limit = 2, Cursor = first.Value.NextCursor }, CancellationToken.None);

        Assert.Equal((2, "7"), (first.Value.Items.Count(), first.Value.NextCursor));
        Assert.Equal((1, null), (second.Value.Items.Count(), second.Value.NextCursor));
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("-1")]
    [InlineData("99999999999")]
    public async Task A_cursor_that_is_not_a_top_ups_is_refused(string cursor)
    {
        Result<Page<CreditTopUpResponse>> result = await Service().ListAsync(7, new PageRequest { Cursor = cursor }, CancellationToken.None);

        Assert.Equal(PageRequest.CursorInvalid.Code, result.Error.Code);
        _grants.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_workspace_whose_account_is_not_copied_yet_has_no_top_ups()
    {
        var service = new CreditTopUpService(_grants.Object, new FixedWorkspacePlans(PlanCode.Free, tenantId: null), new FixedClock());

        Result<Page<CreditTopUpResponse>> result = await service.ListAsync(7, new PageRequest(), CancellationToken.None);

        Assert.Empty(result.Value.Items);
        _grants.VerifyNoOtherCalls();
    }

    private CreditTopUpService Service() => new(_grants.Object, new FixedWorkspacePlans(PlanCode.Maker, tenantId: 3), new FixedClock());

    private static CreditGrant Grant(int id, string source, decimal credits, decimal drawn, DateTime expiresAt) =>
        new(id, source, credits, drawn, Bought, expiresAt, null, null);

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(Now);
    }
}
