using System.Diagnostics.Metrics;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Wbskt.Auth.Host.Models;
using Wbskt.Auth.Host.Providers;
using Wbskt.Auth.Host.Services;
using Wbskt.Auth.Host.Services.Billing;
using Wbskt.Auth.Host.Telemetry;
using Wbskt.Auth.Models;
using Wbskt.Infrastructure;
using Wbskt.Infrastructure.Billing;
using Wbskt.Infrastructure.Events.Outbox;
using Wbskt.Models.Billing;

namespace Wbskt.Host.Tests.AuthHost;

/// <summary>
/// Payments on the auth host (#631): the webhook signature, what a subscription's state puts the tenant
/// on, the sync that acts on what the provider says (duplicates #682, operator plans #685, chargebacks
/// #686), the webhook's once-only handling, checkout's refusals and reuse, and Dodo's JSON.
/// </summary>
public sealed class BillingPaymentsTests
{
    // The example secret published with the Standard Webhooks specification, not a real key.
    private const string Secret = "whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw";
    private static readonly Guid TenantRef = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly DateTimeOffset Now = new(2026, 11, 9, 12, 0, 0, TimeSpan.Zero);

    private readonly Mock<IPaymentGateway> _gateway = new();
    private readonly Mock<ITenantBillingProvider> _billing = new();
    private readonly Mock<ITenantPlanProvider> _plans = new();
    private readonly Mock<ITenantPlanService> _planService = new();
    private readonly Mock<IAuditWorkspaces> _audit = new();
    private readonly Mock<IAccountProvider> _accounts = new();
    private readonly Mock<IBillingNotifier> _notifier = new();
    private readonly List<TenantSubscription> _stored = [];

    private readonly BillingOptions _options = new()
    {
        Plans = new()
        {
            [PlanCode.Maker] = new() { [BillingInterval.Monthly] = "prod_maker_m", [BillingInterval.Yearly] = "prod_maker_y" },
            [PlanCode.Pro] = new() { [BillingInterval.Monthly] = "prod_pro_m" }
        },
        CreditPacks = new() { ["Pack10k"] = new CreditPackOptions { ProductId = "prod_boost" } }
    };

    public BillingPaymentsTests()
    {
        _gateway.SetupGet(g => g.Name).Returns("dodo");
        _gateway.SetupGet(g => g.IsConfigured).Returns(true);
        _plans.Setup(p => p.FindByRefIdAsync(TenantRef, It.IsAny<CancellationToken>())).ReturnsAsync(() => Tenant);
        _plans.Setup(p => p.FindByIdAsync(9, It.IsAny<CancellationToken>())).ReturnsAsync(() => Tenant);
        _audit.Setup(a => a.OfTenantAsync(9, It.IsAny<CancellationToken>())).ReturnsAsync([31, 32]);
        _billing.Setup(b => b.UpsertSubscriptionAsync(It.IsAny<TenantSubscription>(), It.IsAny<DateTime>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((TenantSubscription s, DateTime now, DateTime? refunded, CancellationToken _) =>
            {
                TenantSubscription? before = _stored.Find(x => x.SubscriptionId == s.SubscriptionId);
                TenantSubscription saved = s with
                {
                    PastDueSince = s.Status is SubscriptionStatus.PastDue or SubscriptionStatus.OnHold ? now : null,
                    RefundedThrough = refunded ?? before?.RefundedThrough,
                    DuplicateAt = before?.DuplicateAt,
                    DuplicateRefundPaymentId = before?.DuplicateRefundPaymentId,
                    CreatedAt = before?.CreatedAt ?? now
                };
                _stored.RemoveAll(x => x.SubscriptionId == s.SubscriptionId);
                _stored.Add(saved);
                return saved;
            });
        _billing.Setup(b => b.GetSubscriptionsAsync(9, It.IsAny<CancellationToken>())).ReturnsAsync(() => _stored.ToList());
        _billing.Setup(b => b.ClaimDuplicateRefundAsync("dodo", It.IsAny<string>(), It.IsAny<string>(), false, It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _planService.Setup(p => p.SetAsync(TenantRef, It.IsAny<SetTenantPlanRequest>(), It.IsAny<PlanSource>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, SetTenantPlanRequest r, PlanSource source, CancellationToken _) => new TenantPlanResponse(TenantRef, r.PlanCode, r.LimitOverrides, 2, Now, source));
    }

    private TenantPlan Tenant { get; set; } = new(9, TenantRef, PlanCode.Free, new PlanLimitOverrides { Clients = 40 }, 1, null);

    // ----- Signature -------------------------------------------------------------------------------

    [Fact]
    public void A_signature_holds_for_its_body_and_nothing_else()
    {
        string timestamp = Now.ToUnixTimeSeconds().ToString();
        string header = StandardWebhookSignature.Sign(Secret, "msg_1", timestamp, "{\"a\":1}");

        Assert.True(StandardWebhookSignature.IsValid(Secret, "msg_1", timestamp, "{\"a\":1}", header, Now));
        Assert.True(StandardWebhookSignature.IsValid(Secret, "msg_1", timestamp, "{\"a\":1}", "v1,AAAA " + header, Now));
        Assert.False(StandardWebhookSignature.IsValid(Secret, "msg_1", timestamp, "{\"a\":2}", header, Now));
        Assert.False(StandardWebhookSignature.IsValid(Secret, "msg_2", timestamp, "{\"a\":1}", header, Now));
        Assert.False(StandardWebhookSignature.IsValid("whsec_" + Convert.ToBase64String(new byte[24]), "msg_1", timestamp, "{\"a\":1}", header, Now));
        Assert.False(StandardWebhookSignature.IsValid(Secret, "msg_1", timestamp, "{\"a\":1}", header.Replace("v1,", "v2,"), Now));
    }

    [Fact]
    public void A_signature_outside_five_minutes_of_now_is_refused_so_a_captured_delivery_cannot_be_replayed()
    {
        string old = Now.AddMinutes(-6).ToUnixTimeSeconds().ToString();
        string recent = Now.AddMinutes(-4).ToUnixTimeSeconds().ToString();

        Assert.False(StandardWebhookSignature.IsValid(Secret, "m", old, "{}", StandardWebhookSignature.Sign(Secret, "m", old, "{}"), Now));
        Assert.True(StandardWebhookSignature.IsValid(Secret, "m", recent, "{}", StandardWebhookSignature.Sign(Secret, "m", recent, "{}"), Now));
        Assert.False(StandardWebhookSignature.IsValid(Secret, "m", "not-a-number", "{}", "v1,AAAA", Now));
    }

    // ----- What a subscription puts the tenant on ----------------------------------------------------

    [Theory]
    [InlineData(SubscriptionStatus.Active, 0, null, PlanCode.Pro)]
    [InlineData(SubscriptionStatus.PastDue, 3, null, PlanCode.Pro)]
    [InlineData(SubscriptionStatus.PastDue, 8, null, PlanCode.Free)]
    [InlineData(SubscriptionStatus.OnHold, 8, null, PlanCode.Free)]
    [InlineData(SubscriptionStatus.Cancelled, 0, 5, PlanCode.Pro)]
    [InlineData(SubscriptionStatus.Cancelled, 0, -1, PlanCode.Free)]
    [InlineData(SubscriptionStatus.Failed, 0, null, PlanCode.Free)]
    [InlineData(SubscriptionStatus.Expired, 0, null, PlanCode.Free)]
    [InlineData(SubscriptionStatus.Paused, 0, null, PlanCode.Free)]
    [InlineData(SubscriptionStatus.Pending, 0, null, null)]
    public void A_subscription_keeps_its_plan_while_paid_within_grace_or_inside_a_cancelled_period(SubscriptionStatus status, int pastDueDays, int? periodEndDays, PlanCode? expected)
    {
        DateTime now = Now.UtcDateTime;
        var subscription = Subscription(status, periodEnd: now.AddDays(periodEndDays ?? 20)) with
        {
            PastDueSince = pastDueDays > 0 ? now.AddDays(-pastDueDays) : null
        };

        Assert.Equal(expected, SubscriptionPlan.Decide(subscription, now, TimeSpan.FromDays(7)));
    }

    [Fact]
    public void A_refunded_period_withholds_the_plan_until_the_subscription_is_paid_past_it()
    {
        DateTime now = Now.UtcDateTime;
        DateTime refundedThrough = SubscriptionPlan.RefundedThrough(now.AddDays(-2), BillingInterval.Monthly, now.AddDays(28));

        var refunded = Subscription(SubscriptionStatus.Active, periodEnd: now.AddDays(28)) with { RefundedThrough = refundedThrough };
        var renewed = refunded with { CurrentPeriodEnd = now.AddDays(58) };

        Assert.Equal(PlanCode.Free, SubscriptionPlan.Decide(refunded, now, TimeSpan.FromDays(7)));
        Assert.Equal(PlanCode.Pro, SubscriptionPlan.Decide(renewed, now, TimeSpan.FromDays(7)));
    }

    /// <summary>
    /// An upgrade's proration charge is made mid-period. Refunding it withholds the plan to the end of the
    /// period in force, not a whole month from the charge, so the next period the tenant pays for has it.
    /// A refund of an old period's charge read later is not moved forward to the period now in force.
    /// </summary>
    [Fact]
    public void A_refunded_charge_withholds_the_plan_no_further_than_the_period_in_force()
    {
        DateTime now = Now.UtcDateTime;

        Assert.Equal(now.AddDays(10), SubscriptionPlan.RefundedThrough(now.AddDays(-1), BillingInterval.Monthly, now.AddDays(10)));
        Assert.Equal(now.AddDays(-40).AddMonths(1).AddDays(1), SubscriptionPlan.RefundedThrough(now.AddDays(-40), BillingInterval.Monthly, now.AddDays(20)));
    }

    // ----- Sync --------------------------------------------------------------------------------------

    [Fact]
    public async Task An_active_subscription_moves_the_tenant_to_its_plan_and_keeps_its_overrides()
    {
        ProviderSays(new ProviderSubscription("sub_1", SubscriptionStatus.Active, "prod_maker_y", "cus_1", TenantRef, Now.AddYears(1), false));

        var result = await Sync().SyncSubscriptionAsync("sub_1", CancellationToken.None);

        Assert.Null(result.Reason);
        _billing.Verify(b => b.UpsertSubscriptionAsync(
            It.Is<TenantSubscription>(s => s.TenantId == 9 && s.PlanCode == PlanCode.Maker && s.Interval == BillingInterval.Yearly && s.CustomerId == "cus_1"),
            It.IsAny<DateTime>(), null, It.IsAny<CancellationToken>()));
        _planService.Verify(p => p.SetAsync(TenantRef,
            It.Is<SetTenantPlanRequest>(r => r.PlanCode == PlanCode.Maker && r.LimitOverrides!.Clients == 40 && r.ExpectedRevision == 1),
            It.IsAny<PlanSource>(), It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task A_failed_renewal_tells_the_billing_admins_until_when_the_plan_holds_and_a_paid_one_tells_nobody()
    {
        ProviderSays(new ProviderSubscription("sub_1", SubscriptionStatus.PastDue, "prod_pro_m", "cus_1", TenantRef, Now.AddDays(3), false));

        await Sync().SyncSubscriptionAsync("sub_1", CancellationToken.None);

        _notifier.Verify(n => n.NotifyAsync(9, It.Is<BillingNotice>(notice =>
            notice.Kind == BillingNoticeKind.PaymentFailed
            && notice.PeriodKey == "sub_1:" + Now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fff")
            && notice.Paragraphs.Any(p => p.Contains("keeps Pro until " + Now.UtcDateTime.AddDays(7).ToString("d MMMM yyyy")))), It.IsAny<CancellationToken>()), Times.Once);

        ProviderSays(new ProviderSubscription("sub_1", SubscriptionStatus.Active, "prod_pro_m", "cus_1", TenantRef, Now.AddMonths(1), false));
        await Sync().SyncSubscriptionAsync("sub_1", CancellationToken.None);

        _notifier.Verify(n => n.NotifyAsync(It.IsAny<int>(), It.IsAny<BillingNotice>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_notice_that_cannot_be_sent_does_not_fail_the_sync()
    {
        _notifier.Setup(n => n.NotifyAsync(It.IsAny<int>(), It.IsAny<BillingNotice>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("relay"));
        ProviderSays(new ProviderSubscription("sub_1", SubscriptionStatus.PastDue, "prod_pro_m", "cus_1", TenantRef, Now.AddDays(3), false));

        var result = await Sync().SyncSubscriptionAsync("sub_1", CancellationToken.None);

        Assert.Null(result.Reason);
    }

    [Fact]
    public async Task A_plan_changed_meanwhile_is_read_again_and_written_over()
    {
        ProviderSays(new ProviderSubscription("sub_1", SubscriptionStatus.Active, "prod_pro_m", "cus_1", TenantRef, Now.AddMonths(1), false));
        _planService.SetupSequence(p => p.SetAsync(TenantRef, It.IsAny<SetTenantPlanRequest>(), It.IsAny<PlanSource>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Error.Conflict("TENANT_PLAN_CHANGED", "changed"))
            .ReturnsAsync(new TenantPlanResponse(TenantRef, PlanCode.Pro, null, 3, Now));

        await Sync().SyncSubscriptionAsync("sub_1", CancellationToken.None);

        _planService.Verify(p => p.SetAsync(TenantRef, It.Is<SetTenantPlanRequest>(r => r.PlanCode == PlanCode.Pro), It.IsAny<PlanSource>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task An_older_subscription_ending_leaves_the_plan_to_the_tenants_newer_live_one()
    {
        _stored.Add(Subscription(SubscriptionStatus.Active, Now.UtcDateTime.AddDays(20)) with { SubscriptionId = "sub_new", CreatedAt = Now.UtcDateTime.AddDays(-3) });
        ProviderSays(new ProviderSubscription("sub_old", SubscriptionStatus.Cancelled, "prod_maker_m", "cus_1", TenantRef, Now.AddDays(-1), true));

        var result = await Sync().SyncSubscriptionAsync("sub_old", CancellationToken.None);

        Assert.Null(result.Reason);
        Assert.Equal(2, _stored.Count);
        _planService.Verify(p => p.SetAsync(TenantRef, It.Is<SetTenantPlanRequest>(r => r.PlanCode == PlanCode.Pro), PlanSource.Subscription, It.IsAny<CancellationToken>()));
        _planService.Verify(p => p.SetAsync(TenantRef, It.Is<SetTenantPlanRequest>(r => r.PlanCode == PlanCode.Free), It.IsAny<PlanSource>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_second_subscription_paid_beside_the_first_is_cancelled_and_the_first_keeps_deciding()
    {
        _stored.Add(Subscription(SubscriptionStatus.Active, Now.UtcDateTime.AddDays(28)) with { SubscriptionId = "sub_first", PlanCode = PlanCode.Maker, CreatedAt = Now.UtcDateTime.AddMinutes(-2) });
        ProviderSays(new ProviderSubscription("sub_second", SubscriptionStatus.Active, "prod_pro_m", "cus_1", TenantRef, Now.AddMonths(1), false));

        await Sync().SyncSubscriptionAsync("sub_second", CancellationToken.None);

        _billing.Verify(b => b.MarkDuplicateSubscriptionAsync("dodo", "sub_second", Now.UtcDateTime, It.IsAny<CancellationToken>()));
        _gateway.Verify(g => g.CancelSubscriptionAsync("sub_second", It.IsAny<CancellationToken>()));
        _gateway.Verify(g => g.CancelSubscriptionAsync("sub_first", It.IsAny<CancellationToken>()), Times.Never);
        _planService.Verify(p => p.SetAsync(TenantRef, It.Is<SetTenantPlanRequest>(r => r.PlanCode == PlanCode.Maker), PlanSource.Subscription, It.IsAny<CancellationToken>()));
        _planService.Verify(p => p.SetAsync(TenantRef, It.Is<SetTenantPlanRequest>(r => r.PlanCode == PlanCode.Pro), It.IsAny<PlanSource>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_duplicates_payment_is_refunded_once_and_a_refused_refund_gives_the_claim_back()
    {
        _stored.Add(Subscription(SubscriptionStatus.Active, Now.UtcDateTime.AddDays(28)) with { SubscriptionId = "sub_first", CreatedAt = Now.UtcDateTime.AddMinutes(-2) });
        _stored.Add(Subscription(SubscriptionStatus.Cancelled, Now.UtcDateTime.AddDays(30)) with { SubscriptionId = "sub_second", DuplicateAt = Now.UtcDateTime, CreatedAt = Now.UtcDateTime });
        ProviderSays(new ProviderSubscription("sub_second", SubscriptionStatus.Cancelled, "prod_pro_m", "cus_1", TenantRef, Now.AddMonths(1), false));
        PaymentSays(new ProviderPayment("pay_2", true, "cus_1", TenantRef, "sub_second", [new PaymentLine("prod_pro_m", 1)], false, Now));
        _gateway.SetupSequence(g => g.RefundPaymentAsync("pay_2", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("refused", null, HttpStatusCode.BadRequest))
            .Returns(Task.CompletedTask);

        await Assert.ThrowsAsync<HttpRequestException>(() => Sync().SyncPaymentAsync("pay_2", CancellationToken.None));
        await Sync().SyncPaymentAsync("pay_2", CancellationToken.None);

        _billing.Verify(b => b.ClaimDuplicateRefundAsync("dodo", "sub_second", "pay_2", true, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
        _gateway.Verify(g => g.RefundPaymentAsync("pay_2", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        _gateway.Verify(g => g.CancelSubscriptionAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// A refund that may have reached the provider (a timeout, a dropped connection, a server error, or a
    /// 409/422 that can mean it is already refunded) keeps its claim: asking again could refund twice.
    /// </summary>
    public static TheoryData<Exception> UnconfirmedRefunds => new()
    {
        new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout"),
        new HttpRequestException(HttpRequestError.ResponseEnded, "dropped"),
        new HttpRequestException("server error", null, HttpStatusCode.BadGateway),
        new HttpRequestException("conflict", null, HttpStatusCode.Conflict),
        new HttpRequestException("unprocessable", null, HttpStatusCode.UnprocessableEntity),
    };

    [Theory]
    [MemberData(nameof(UnconfirmedRefunds))]
    public async Task An_unconfirmed_refund_keeps_its_claim(Exception failure)
    {
        ArrangeDuplicatePayment();
        _gateway.Setup(g => g.RefundPaymentAsync("pay_2", It.IsAny<string>(), It.IsAny<CancellationToken>())).ThrowsAsync(failure);

        await Assert.ThrowsAnyAsync<Exception>(() => Sync().SyncPaymentAsync("pay_2", CancellationToken.None));

        _billing.Verify(b => b.ClaimDuplicateRefundAsync("dodo", "sub_second", "pay_2", true, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>A request that never reached the provider refunded nothing, so the claim is given back.</summary>
    [Fact]
    public async Task A_refund_that_never_connected_gives_the_claim_back()
    {
        ArrangeDuplicatePayment();
        _gateway.Setup(g => g.RefundPaymentAsync("pay_2", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException(HttpRequestError.ConnectionError, "refused"));

        await Assert.ThrowsAsync<HttpRequestException>(() => Sync().SyncPaymentAsync("pay_2", CancellationToken.None));

        _billing.Verify(b => b.ClaimDuplicateRefundAsync("dodo", "sub_second", "pay_2", true, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// The refund runs on the host's token, not the webhook request's, so a provider hanging up on its own
    /// delivery cannot cut it short and leave it unconfirmed.
    /// </summary>
    [Fact]
    public async Task The_refund_does_not_run_on_the_webhook_requests_token()
    {
        ArrangeDuplicatePayment();
        using var request = new CancellationTokenSource();

        await Sync().SyncPaymentAsync("pay_2", request.Token);

        _gateway.Verify(g => g.RefundPaymentAsync("pay_2", It.IsAny<string>(), CancellationToken.None), Times.Once);
    }

    private void ArrangeDuplicatePayment()
    {
        _stored.Add(Subscription(SubscriptionStatus.Active, Now.UtcDateTime.AddDays(28)) with { SubscriptionId = "sub_first", CreatedAt = Now.UtcDateTime.AddMinutes(-2) });
        _stored.Add(Subscription(SubscriptionStatus.Cancelled, Now.UtcDateTime.AddDays(30)) with { SubscriptionId = "sub_second", DuplicateAt = Now.UtcDateTime, CreatedAt = Now.UtcDateTime });
        ProviderSays(new ProviderSubscription("sub_second", SubscriptionStatus.Cancelled, "prod_pro_m", "cus_1", TenantRef, Now.AddMonths(1), false));
        PaymentSays(new ProviderPayment("pay_2", true, "cus_1", TenantRef, "sub_second", [new PaymentLine("prod_pro_m", 1)], false, Now));
    }

    /// <summary>
    /// A claim already on the payment is a refund asked for before, answered or not, so a later delivery
    /// does not ask again.
    /// </summary>
    [Fact]
    public async Task A_claim_already_on_the_payment_is_not_refunded_again()
    {
        _stored.Add(Subscription(SubscriptionStatus.Active, Now.UtcDateTime.AddDays(28)) with { SubscriptionId = "sub_first", CreatedAt = Now.UtcDateTime.AddMinutes(-2) });
        _stored.Add(Subscription(SubscriptionStatus.Cancelled, Now.UtcDateTime.AddDays(30)) with { SubscriptionId = "sub_second", DuplicateAt = Now.UtcDateTime, DuplicateRefundPaymentId = "pay_2", CreatedAt = Now.UtcDateTime });
        ProviderSays(new ProviderSubscription("sub_second", SubscriptionStatus.Cancelled, "prod_pro_m", "cus_1", TenantRef, Now.AddMonths(1), false));
        PaymentSays(new ProviderPayment("pay_2", true, "cus_1", TenantRef, "sub_second", [new PaymentLine("prod_pro_m", 1)], false, Now));

        await Sync().SyncPaymentAsync("pay_2", CancellationToken.None);

        _billing.Verify(b => b.ClaimDuplicateRefundAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
        _gateway.Verify(g => g.RefundPaymentAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// The provider refused, and giving the claim back failed too. The refusal is what surfaces, so the
    /// webhook is retried for the reason that matters.
    /// </summary>
    [Fact]
    public async Task A_failed_release_does_not_hide_the_refusal()
    {
        _stored.Add(Subscription(SubscriptionStatus.Active, Now.UtcDateTime.AddDays(28)) with { SubscriptionId = "sub_first", CreatedAt = Now.UtcDateTime.AddMinutes(-2) });
        _stored.Add(Subscription(SubscriptionStatus.Cancelled, Now.UtcDateTime.AddDays(30)) with { SubscriptionId = "sub_second", DuplicateAt = Now.UtcDateTime, CreatedAt = Now.UtcDateTime });
        ProviderSays(new ProviderSubscription("sub_second", SubscriptionStatus.Cancelled, "prod_pro_m", "cus_1", TenantRef, Now.AddMonths(1), false));
        PaymentSays(new ProviderPayment("pay_2", true, "cus_1", TenantRef, "sub_second", [new PaymentLine("prod_pro_m", 1)], false, Now));
        _gateway.Setup(g => g.RefundPaymentAsync("pay_2", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("refused", null, HttpStatusCode.BadRequest));
        _billing.Setup(b => b.ClaimDuplicateRefundAsync("dodo", "sub_second", "pay_2", true, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("database down"));

        var thrown = await Assert.ThrowsAsync<HttpRequestException>(() => Sync().SyncPaymentAsync("pay_2", CancellationToken.None));

        Assert.Equal(HttpStatusCode.BadRequest, thrown.StatusCode);
    }

    [Fact]
    public async Task An_operators_plan_is_left_alone_until_its_end_date()
    {
        Tenant = Tenant with { PlanCode = PlanCode.Business, Source = PlanSource.Operator, EndsAt = Now.UtcDateTime.AddDays(1) };
        ProviderSays(new ProviderSubscription("sub_1", SubscriptionStatus.Active, "prod_maker_m", "cus_1", TenantRef, Now.AddMonths(1), false));

        await Sync().SyncSubscriptionAsync("sub_1", CancellationToken.None);

        VerifyPlanNotSet();
    }

    [Fact]
    public async Task An_ended_operators_plan_goes_back_to_the_subscription_without_its_contract_overrides()
    {
        Tenant = Tenant with { PlanCode = PlanCode.Business, Source = PlanSource.Operator, EndsAt = Now.UtcDateTime.AddDays(-1) };
        ProviderSays(new ProviderSubscription("sub_1", SubscriptionStatus.Active, "prod_maker_m", "cus_1", TenantRef, Now.AddMonths(1), false));

        await Sync().SyncSubscriptionAsync("sub_1", CancellationToken.None);

        _planService.Verify(p => p.SetAsync(TenantRef, It.Is<SetTenantPlanRequest>(r => r.PlanCode == PlanCode.Maker && r.LimitOverrides == null), PlanSource.Subscription, It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task An_ended_operators_plan_with_no_subscription_goes_back_to_free()
    {
        Tenant = Tenant with { PlanCode = PlanCode.Pro, Source = PlanSource.Operator, EndsAt = Now.UtcDateTime.AddMinutes(-1) };

        await Sync().ReviewAsync(9, CancellationToken.None);

        _planService.Verify(p => p.SetAsync(TenantRef, It.Is<SetTenantPlanRequest>(r => r.PlanCode == PlanCode.Free && r.LimitOverrides == null), PlanSource.Default, It.IsAny<CancellationToken>()));
        _gateway.Verify(g => g.FindSubscriptionAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void The_deciding_subscription_is_the_oldest_billing_then_the_newest_live_then_the_newest()
    {
        DateTime t = Now.UtcDateTime;
        var oldBilling = Subscription(SubscriptionStatus.Active, t.AddDays(9)) with { SubscriptionId = "a", CreatedAt = t.AddDays(-9) };
        var newBilling = oldBilling with { SubscriptionId = "b", CreatedAt = t.AddDays(-1) };
        var cancelling = oldBilling with { SubscriptionId = "c", CancelAtPeriodEnd = true, CreatedAt = t.AddDays(-20) };
        var ended = Subscription(SubscriptionStatus.Expired, t.AddDays(-5)) with { SubscriptionId = "d", CreatedAt = t };
        var duplicate = newBilling with { SubscriptionId = "e", DuplicateAt = t, CreatedAt = t.AddDays(-30) };

        Assert.Equal("a", SubscriptionPlan.Deciding([newBilling, ended, oldBilling, cancelling, duplicate])!.SubscriptionId);
        Assert.Equal("c", SubscriptionPlan.Deciding([ended, cancelling, duplicate])!.SubscriptionId);
        Assert.Equal("d", SubscriptionPlan.Deciding([ended, duplicate])!.SubscriptionId);
        Assert.Null(SubscriptionPlan.Deciding([]));
        Assert.Equal(["b"], SubscriptionPlan.Duplicates([newBilling, oldBilling, cancelling, duplicate]).Select(d => d.SubscriptionId));
    }

    [Theory]
    [InlineData("prod_unknown", true)]
    [InlineData("prod_maker_m", false)]
    public async Task A_subscription_for_no_plan_or_no_tenant_here_is_set_aside(string productId, bool hasTenant)
    {
        ProviderSays(new ProviderSubscription("sub_1", SubscriptionStatus.Active, productId, "cus_1", hasTenant ? TenantRef : null, Now.AddMonths(1), false));

        var result = await Sync().SyncSubscriptionAsync("sub_1", CancellationToken.None);

        Assert.NotNull(result.Reason);
        VerifyPlanNotSet();
    }

    [Fact]
    public async Task A_credit_pack_payment_records_the_purchase_with_its_grant_once()
    {
        PaymentSays(new ProviderPayment("pay_1", true, "cus_1", TenantRef, null, [new PaymentLine("prod_boost", 2)], false, Now));
        OutboxMessage? queued = null;
        _billing.Setup(b => b.RecordCreditPurchaseAsync("dodo", "pay_1", 9, "cus_1", 20_000m, Now.UtcDateTime, Now.UtcDateTime.AddDays(365), It.IsAny<OutboxMessage>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, int, string, decimal, DateTime, DateTime, OutboxMessage, CancellationToken>((_, _, _, _, _, _, _, m, _) => queued = m)
            .ReturnsAsync(true);

        var result = await Sync().SyncPaymentAsync("pay_1", CancellationToken.None);

        Assert.Null(result.Reason);
        Assert.NotNull(queued);
        Assert.Equal("Wbskt.Events.Billing.TenantCreditsGrantedEvent", queued.MessageType);
        using JsonDocument payload = JsonDocument.Parse(queued.Payload);
        Assert.Equal(20_000m, payload.RootElement.GetProperty("credits").GetDecimal());
        Assert.Equal("dodo", payload.RootElement.GetProperty("source").GetString());
        Assert.Equal("pay_1", payload.RootElement.GetProperty("sourceRef").GetString());
        Assert.Equal([31, 32], payload.RootElement.GetProperty("workspaceIds").EnumerateArray().Select(e => e.GetInt32()));
    }

    [Fact]
    public async Task A_refunded_credit_pack_is_taken_back()
    {
        PaymentSays(new ProviderPayment("pay_1", true, "cus_1", TenantRef, null, [new PaymentLine("prod_boost", 1)], true, Now));
        _billing.Setup(b => b.FindCreditPurchaseAsync("dodo", "pay_1", It.IsAny<CancellationToken>())).ReturnsAsync(new TenantCreditPurchase(9, 10_000m, null));
        _billing.Setup(b => b.RefundCreditPurchaseAsync("dodo", "pay_1", It.IsAny<DateTime>(), It.IsAny<OutboxMessage>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        await Sync().SyncPaymentAsync("pay_1", CancellationToken.None);

        _billing.Verify(b => b.RefundCreditPurchaseAsync("dodo", "pay_1", It.IsAny<DateTime>(),
            It.Is<OutboxMessage>(m => m.MessageType == "Wbskt.Events.Billing.TenantCreditGrantRevokedEvent"), It.IsAny<CancellationToken>()));
        _billing.Verify(b => b.RecordCreditPurchaseAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<decimal>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<OutboxMessage>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_chargeback_holds_a_credit_pack_and_winning_it_releases_it()
    {
        _billing.Setup(b => b.RecordCreditPurchaseAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<decimal>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<OutboxMessage>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        _billing.Setup(b => b.SetCreditPurchaseHoldAsync("dodo", "pay_1", It.IsAny<bool>(), It.IsAny<DateTime>(), It.IsAny<int>(), It.IsAny<OutboxMessage>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        _billing.Setup(b => b.FindCreditPurchaseAsync("dodo", "pay_1", It.IsAny<CancellationToken>())).ReturnsAsync(new TenantCreditPurchase(9, 10_000m, null));
        PaymentSays(new ProviderPayment("pay_1", true, "cus_1", TenantRef, null, [new PaymentLine("prod_boost", 1)], false, Now, PaymentDispute.Open));
        await Sync().SyncPaymentAsync("pay_1", CancellationToken.None);

        _billing.Setup(b => b.FindCreditPurchaseAsync("dodo", "pay_1", It.IsAny<CancellationToken>())).ReturnsAsync(new TenantCreditPurchase(9, 10_000m, null, Now.UtcDateTime, 1));
        PaymentSays(new ProviderPayment("pay_1", true, "cus_1", TenantRef, null, [new PaymentLine("prod_boost", 1)], false, Now, PaymentDispute.None));
        await Sync().SyncPaymentAsync("pay_1", CancellationToken.None);

        _billing.Verify(b => b.SetCreditPurchaseHoldAsync("dodo", "pay_1", true, It.IsAny<DateTime>(), 0,
            It.Is<OutboxMessage>(m => m.MessageType == "Wbskt.Events.Billing.TenantCreditGrantHoldChangedEvent" && m.Payload.Contains("\"revision\":1")), It.IsAny<CancellationToken>()));
        _billing.Verify(b => b.SetCreditPurchaseHoldAsync("dodo", "pay_1", false, It.IsAny<DateTime>(), 1,
            It.Is<OutboxMessage>(m => m.Payload.Contains("\"held\":false") && m.Payload.Contains("\"revision\":2")), It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task A_lost_chargeback_takes_a_pack_back_and_withholds_a_subscriptions_period()
    {
        PaymentSays(new ProviderPayment("pay_1", true, "cus_1", TenantRef, null, [new PaymentLine("prod_boost", 1)], false, Now, PaymentDispute.Lost));
        _billing.Setup(b => b.FindCreditPurchaseAsync("dodo", "pay_1", It.IsAny<CancellationToken>())).ReturnsAsync(new TenantCreditPurchase(9, 10_000m, null, Now.UtcDateTime, 1));
        _billing.Setup(b => b.RefundCreditPurchaseAsync("dodo", "pay_1", It.IsAny<DateTime>(), It.IsAny<OutboxMessage>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        Tenant = Tenant with { PlanCode = PlanCode.Pro };
        PaymentSays(new ProviderPayment("pay_2", true, "cus_1", TenantRef, "sub_1", [new PaymentLine("prod_pro_m", 1)], false, Now.AddDays(-3), PaymentDispute.Lost));
        ProviderSays(new ProviderSubscription("sub_1", SubscriptionStatus.Active, "prod_pro_m", "cus_1", TenantRef, Now.AddDays(27), false));

        await Sync().SyncPaymentAsync("pay_1", CancellationToken.None);
        await Sync().SyncPaymentAsync("pay_2", CancellationToken.None);

        _billing.Verify(b => b.RefundCreditPurchaseAsync("dodo", "pay_1", It.IsAny<DateTime>(), It.IsAny<OutboxMessage>(), It.IsAny<CancellationToken>()));
        _planService.Verify(p => p.SetAsync(TenantRef, It.Is<SetTenantPlanRequest>(r => r.PlanCode == PlanCode.Free), PlanSource.Subscription, It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task A_failed_credit_pack_payment_grants_nothing_and_is_not_set_aside()
    {
        PaymentSays(new ProviderPayment("pay_1", false, "cus_1", TenantRef, null, [new PaymentLine("prod_boost", 1)], false, Now));

        var result = await Sync().SyncPaymentAsync("pay_1", CancellationToken.None);

        // Set aside, a declined card fired the alert for a payment that may have reached no tenant.
        Assert.Null(result.Reason);
        _billing.Verify(b => b.RecordCreditPurchaseAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<decimal>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<OutboxMessage>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_refunded_subscription_payment_marks_its_period_and_drops_the_tenant_to_free()
    {
        Tenant = Tenant with { PlanCode = PlanCode.Pro };
        PaymentSays(new ProviderPayment("pay_2", true, "cus_1", TenantRef, "sub_1", [new PaymentLine("prod_pro_m", 1)], true, Now.AddDays(-3)));
        ProviderSays(new ProviderSubscription("sub_1", SubscriptionStatus.Active, "prod_pro_m", "cus_1", TenantRef, Now.AddDays(27), false));

        await Sync().SyncPaymentAsync("pay_2", CancellationToken.None);

        DateTime expected = SubscriptionPlan.RefundedThrough(Now.UtcDateTime.AddDays(-3), BillingInterval.Monthly, Now.UtcDateTime.AddDays(27));
        _billing.Verify(b => b.UpsertSubscriptionAsync(It.IsAny<TenantSubscription>(), It.IsAny<DateTime>(), expected, It.IsAny<CancellationToken>()));
        _planService.Verify(p => p.SetAsync(TenantRef, It.Is<SetTenantPlanRequest>(r => r.PlanCode == PlanCode.Free), It.IsAny<PlanSource>(), It.IsAny<CancellationToken>()));
    }

    /// <summary>
    /// A subscription payment may come back with no product cart. Its refund still drops the plan, and the
    /// period it covered comes from the subscription's own product, here a yearly one.
    /// </summary>
    [Fact]
    public async Task A_refunded_subscription_payment_with_no_lines_still_marks_its_period()
    {
        Tenant = Tenant with { PlanCode = PlanCode.Maker };
        PaymentSays(new ProviderPayment("pay_3", true, "cus_1", TenantRef, "sub_1", [], true, Now.AddDays(-3)));
        ProviderSays(new ProviderSubscription("sub_1", SubscriptionStatus.Active, "prod_maker_y", "cus_1", TenantRef, Now.AddDays(360), false));

        await Sync().SyncPaymentAsync("pay_3", CancellationToken.None);

        DateTime expected = SubscriptionPlan.RefundedThrough(Now.UtcDateTime.AddDays(-3), BillingInterval.Yearly, Now.UtcDateTime.AddDays(360));
        _billing.Verify(b => b.UpsertSubscriptionAsync(It.IsAny<TenantSubscription>(), It.IsAny<DateTime>(), expected, It.IsAny<CancellationToken>()));
        _planService.Verify(p => p.SetAsync(TenantRef, It.Is<SetTenantPlanRequest>(r => r.PlanCode == PlanCode.Free), It.IsAny<PlanSource>(), It.IsAny<CancellationToken>()));
    }

    /// <summary>
    /// The payment paid for a month, and the subscription has since moved to a yearly product. The refunded
    /// period is the month the payment's lines name, not a year.
    /// </summary>
    [Fact]
    public async Task A_refunded_payment_marks_the_period_its_own_plan_paid_for()
    {
        Tenant = Tenant with { PlanCode = PlanCode.Maker };
        PaymentSays(new ProviderPayment("pay_4", true, "cus_1", TenantRef, "sub_1", [new PaymentLine("prod_maker_m", 1)], true, Now.AddDays(-3)));
        ProviderSays(new ProviderSubscription("sub_1", SubscriptionStatus.Active, "prod_maker_y", "cus_1", TenantRef, Now.AddDays(360), false));

        await Sync().SyncPaymentAsync("pay_4", CancellationToken.None);

        DateTime expected = SubscriptionPlan.RefundedThrough(Now.UtcDateTime.AddDays(-3), BillingInterval.Monthly, Now.UtcDateTime.AddDays(360));
        Assert.Equal(Now.UtcDateTime.AddDays(-3).AddMonths(1).AddDays(1), expected);
        _billing.Verify(b => b.UpsertSubscriptionAsync(It.IsAny<TenantSubscription>(), It.IsAny<DateTime>(), expected, It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task The_hourly_review_leaves_alone_a_tenant_whose_new_subscription_keeps_its_plan()
    {
        Tenant = Tenant with { PlanCode = PlanCode.Pro, Source = PlanSource.Subscription };
        DateTime t = Now.UtcDateTime;
        var ended = Subscription(SubscriptionStatus.Expired, t.AddDays(-10)) with { SubscriptionId = "old", CreatedAt = t.AddDays(-40) };
        _stored.Add(ended);
        _stored.Add(Subscription(SubscriptionStatus.Active, t.AddDays(25)) with { SubscriptionId = "new", CreatedAt = t.AddDays(-5) });

        await Sync().ReviewIfLapsedAsync(9, CancellationToken.None);

        _gateway.Verify(g => g.FindSubscriptionAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        VerifyPlanNotSet();
    }

    [Theory]
    [InlineData("refunded")]
    [InlineData("other-plan")]
    [InlineData("stale")]
    public async Task The_hourly_review_reads_a_tenant_whose_deciding_subscription_does_not_keep_its_plan(string why)
    {
        Tenant = Tenant with { PlanCode = PlanCode.Pro, Source = PlanSource.Subscription };
        DateTime t = Now.UtcDateTime;
        var deciding = Subscription(SubscriptionStatus.Active, t.AddDays(25)) with { CreatedAt = t.AddDays(-5) };
        _stored.Add(why switch
        {
            "refunded" => deciding with { RefundedThrough = t.AddMonths(2) },
            "other-plan" => deciding with { PlanCode = PlanCode.Maker },
            _ => deciding with { CurrentPeriodEnd = t.AddDays(-2) }
        });

        await Sync().ReviewIfLapsedAsync(9, CancellationToken.None);

        _gateway.Verify(g => g.FindSubscriptionAsync("sub_1", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_review_falls_back_to_the_stored_copy_when_the_provider_no_longer_knows_the_subscription()
    {
        Tenant = Tenant with { PlanCode = PlanCode.Maker };
        _stored.Add(Subscription(SubscriptionStatus.Cancelled, Now.UtcDateTime.AddDays(-1)) with { PlanCode = PlanCode.Maker });

        await Sync().ReviewAsync(9, CancellationToken.None);

        _planService.Verify(p => p.SetAsync(TenantRef, It.Is<SetTenantPlanRequest>(r => r.PlanCode == PlanCode.Free), It.IsAny<PlanSource>(), It.IsAny<CancellationToken>()));
    }

    // ----- Webhooks ----------------------------------------------------------------------------------

    [Fact]
    public async Task A_webhook_with_a_bad_signature_or_for_another_provider_is_refused_before_it_is_stored()
    {
        _gateway.Setup(g => g.ReadWebhook(It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<string>())).Returns((ProviderWebhook?)null);

        var unsigned = await Webhooks().ReceiveAsync("dodo", new Dictionary<string, string>(), "{}", CancellationToken.None);
        var other = await Webhooks().ReceiveAsync("stripe", new Dictionary<string, string>(), "{}", CancellationToken.None);

        Assert.Equal(ErrorType.Unauthorized, unsigned.Error.Type);
        Assert.Equal("BILLING_PROVIDER_NOT_FOUND", other.Error.Code);
        _billing.Verify(b => b.RecordWebhookAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// A secret rotated on one side only refuses every delivery, and the provider gives up after about a
    /// day, so each refusal is counted for the alert to see.
    /// </summary>
    [Fact]
    public async Task A_refused_signature_is_counted()
    {
        _gateway.Setup(g => g.ReadWebhook(It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<string>())).Returns((ProviderWebhook?)null);
        var metrics = new AuthMetrics();
        long refused = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (ReferenceEquals(instrument, metrics.BillingWebhooks))
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag is { Key: "outcome", Value: "signature_invalid" })
                {
                    Interlocked.Add(ref refused, value);
                }
            }
        });
        listener.Start();

        await new BillingWebhookService(_gateway.Object, _billing.Object, Sync(), metrics, NullLogger<BillingWebhookService>.Instance)
            .ReceiveAsync("dodo", new Dictionary<string, string> { ["webhook-signature"] = "v1,forged" }, "{}", CancellationToken.None);

        Assert.Equal(1, Interlocked.Read(ref refused));
    }

    /// <summary>
    /// A request with no signature at all is a scanner on a public URL, not a rotated secret, so it is
    /// counted apart and stays out of the alert's series.
    /// </summary>
    [Fact]
    public async Task A_request_with_no_signature_is_counted_apart()
    {
        _gateway.Setup(g => g.ReadWebhook(It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<string>())).Returns((ProviderWebhook?)null);
        var metrics = new AuthMetrics();
        var outcomes = new List<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (ReferenceEquals(instrument, metrics.BillingWebhooks))
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "outcome" && value > 0)
                {
                    lock (outcomes)
                    {
                        outcomes.Add((string)tag.Value!);
                    }
                }
            }
        });
        listener.Start();

        await new BillingWebhookService(_gateway.Object, _billing.Object, Sync(), metrics, NullLogger<BillingWebhookService>.Instance)
            .ReceiveAsync("dodo", new Dictionary<string, string>(), "{}", CancellationToken.None);

        Assert.Equal(["signature_missing"], outcomes);
    }

    [Fact]
    public async Task A_webhook_already_acted_on_is_answered_without_acting_again()
    {
        Delivered(new ProviderWebhook("evt_1", "subscription.active", "sub_1", null), processedAt: Now.UtcDateTime);

        var result = await Webhooks().ReceiveAsync("dodo", new Dictionary<string, string>(), "{}", CancellationToken.None);

        Assert.True(result.IsSuccess);
        _gateway.Verify(g => g.FindSubscriptionAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_webhook_that_fails_is_kept_unprocessed_and_failed_back_for_redelivery()
    {
        Delivered(new ProviderWebhook("evt_1", "subscription.active", "sub_1", null), processedAt: null);
        _gateway.Setup(g => g.FindSubscriptionAsync("sub_1", It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("down"));

        await Assert.ThrowsAsync<HttpRequestException>(() => Webhooks().ReceiveAsync("dodo", new Dictionary<string, string>(), "{}", CancellationToken.None));

        _billing.Verify(b => b.CompleteWebhookAsync(5, false, It.Is<string>(e => e.Contains("down")), It.IsAny<CancellationToken>()));
        _billing.Verify(b => b.CompleteWebhookAsync(5, true, It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_webhook_naming_a_payment_syncs_the_payment_and_is_marked_done_with_any_reason_it_was_set_aside()
    {
        Delivered(new ProviderWebhook("evt_1", "payment.succeeded", "sub_1", "pay_9"), processedAt: null);
        _gateway.Setup(g => g.FindPaymentAsync("pay_9", It.IsAny<CancellationToken>())).ReturnsAsync((ProviderPayment?)null);

        var result = await Webhooks().ReceiveAsync("dodo", new Dictionary<string, string>(), "{}", CancellationToken.None);

        Assert.True(result.IsSuccess);
        _billing.Verify(b => b.CompleteWebhookAsync(5, true, It.Is<string>(r => r.Contains("pay_9")), It.IsAny<CancellationToken>()));
    }

    /// <summary>
    /// Dodo sends checkout-session, customer and abandoned-checkout events around every checkout. They
    /// change nothing a tenant has, so they are recorded without a sync and stay out of the set-aside alert.
    /// </summary>
    [Fact]
    public async Task An_informational_webhook_is_recorded_without_a_sync_and_counted_as_ignored()
    {
        Delivered(new ProviderWebhook("evt_1", "abandoned_checkout.detected", null, "pay_never", Informational: true), processedAt: null);
        var metrics = new AuthMetrics();
        var outcomes = new List<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (ReferenceEquals(instrument, metrics.BillingWebhooks))
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == "outcome")
                {
                    lock (outcomes)
                    {
                        outcomes.Add((string)tag.Value!);
                    }
                }
            }
        });
        listener.Start();

        var result = await new BillingWebhookService(_gateway.Object, _billing.Object, Sync(), metrics, NullLogger<BillingWebhookService>.Instance)
            .ReceiveAsync("dodo", new Dictionary<string, string>(), "{}", CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(["ignored"], outcomes);
        _gateway.Verify(g => g.FindPaymentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _billing.Verify(b => b.CompleteWebhookAsync(5, true, null, It.IsAny<CancellationToken>()));
    }

    // ----- Checkout ----------------------------------------------------------------------------------

    [Theory]
    [InlineData(null, null, null, "BILLING_CHECKOUT_INVALID")]
    [InlineData(PlanCode.Maker, BillingInterval.Monthly, "Pack10k", "BILLING_CHECKOUT_INVALID")]
    [InlineData(PlanCode.Maker, null, null, "BILLING_CHECKOUT_INVALID")]
    [InlineData(PlanCode.Pro, BillingInterval.Yearly, null, "BILLING_OFFER_INVALID")]
    [InlineData(PlanCode.Free, BillingInterval.Monthly, null, "BILLING_OFFER_INVALID")]
    [InlineData(null, null, "Mega", "BILLING_OFFER_INVALID")]
    public async Task A_checkout_must_name_one_thing_on_offer(PlanCode? plan, BillingInterval? interval, string? pack, string code)
    {
        var result = await Billing().CheckoutAsync(9, 4, new BillingCheckoutRequest(plan, interval, pack), CancellationToken.None);

        Assert.Equal(code, result.Error.Code);
        _gateway.Verify(g => g.CreateCheckoutAsync(It.IsAny<BillingCheckout>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_tenant_already_subscribed_changes_its_plan_in_the_portal_not_a_second_checkout()
    {
        _stored.Add(Subscription(SubscriptionStatus.Active, Now.UtcDateTime.AddDays(10)));

        var plan = await Billing().CheckoutAsync(9, 4, new BillingCheckoutRequest(PlanCode.Pro, BillingInterval.Monthly), CancellationToken.None);
        _accounts.Setup(a => a.GetByIdAsync(4, It.IsAny<CancellationToken>())).ReturnsAsync(new User { Id = 4, Email = "a@example.com", Username = "ann" });
        _accounts.Setup(a => a.FindByIdAsync(4, It.IsAny<CancellationToken>())).ReturnsAsync(new User { Id = 4, Email = "a@example.com", Username = "ann" });
        _gateway.Setup(g => g.CreateCheckoutAsync(It.IsAny<BillingCheckout>(), It.IsAny<CancellationToken>())).ReturnsAsync("https://pay/1");
        var pack = await Billing().CheckoutAsync(9, 4, new BillingCheckoutRequest(CreditPack: "Pack10k"), CancellationToken.None);

        Assert.Equal("BILLING_SUBSCRIPTION_ACTIVE", plan.Error.Code);
        Assert.True(pack.IsSuccess);
    }

    [Fact]
    public async Task A_subscription_cancelled_but_still_paid_for_is_resumed_not_paid_for_again_with_a_second_checkout()
    {
        _stored.Add(Subscription(SubscriptionStatus.Active, Now.UtcDateTime.AddDays(10)) with { CancelAtPeriodEnd = true });

        var plan = await Billing().CheckoutAsync(9, 4, new BillingCheckoutRequest(PlanCode.Pro, BillingInterval.Monthly), CancellationToken.None);

        Assert.Equal("BILLING_SUBSCRIPTION_ACTIVE", plan.Error.Code);
        Assert.Contains("Revoke the cancellation", plan.Error.Message);
        _gateway.Verify(g => g.CreateCheckoutAsync(It.IsAny<BillingCheckout>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_checkout_is_paid_by_the_caller_for_the_tenant_and_a_provider_outage_is_a_503()
    {
        _accounts.Setup(a => a.GetByIdAsync(4, It.IsAny<CancellationToken>())).ReturnsAsync(new User { Id = 4, Email = "a@example.com", Username = "ann" });
        _accounts.Setup(a => a.FindByIdAsync(4, It.IsAny<CancellationToken>())).ReturnsAsync(new User { Id = 4, Email = "a@example.com", Username = "ann" });
        _gateway.SetupSequence(g => g.CreateCheckoutAsync(It.IsAny<BillingCheckout>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://checkout.example/session")
            .ThrowsAsync(new HttpRequestException("down"));

        var started = await Billing().CheckoutAsync(9, 4, new BillingCheckoutRequest(PlanCode.Maker, BillingInterval.Monthly), CancellationToken.None);
        var down = await Billing().CheckoutAsync(9, 4, new BillingCheckoutRequest(PlanCode.Maker, BillingInterval.Monthly), CancellationToken.None);

        Assert.Equal("https://checkout.example/session", started.Value.CheckoutUrl);
        _gateway.Verify(g => g.CreateCheckoutAsync(new BillingCheckout("prod_maker_m", TenantRef, "a@example.com", "ann", null), It.IsAny<CancellationToken>()));
        Assert.Equal("BILLING_PROVIDER_UNAVAILABLE", down.Error.Code);
        Assert.Equal(ErrorType.Unavailable, down.Error.Type);
    }

    [Theory]
    [InlineData(null, false, null)]
    [InlineData("cus_own", false, "cus_own")]
    [InlineData("cus_shared", true, null)]
    public async Task A_checkout_pays_as_the_tenants_own_customer_and_never_as_one_another_tenant_shares(string? stored, bool shared, string? sent)
    {
        _accounts.Setup(a => a.GetByIdAsync(4, It.IsAny<CancellationToken>())).ReturnsAsync(new User { Id = 4, Email = "a@example.com", Username = "ann" });
        _accounts.Setup(a => a.FindByIdAsync(4, It.IsAny<CancellationToken>())).ReturnsAsync(new User { Id = 4, Email = "a@example.com", Username = "ann" });
        _gateway.Setup(g => g.CreateCheckoutAsync(It.IsAny<BillingCheckout>(), It.IsAny<CancellationToken>())).ReturnsAsync("https://pay/1");
        _billing.Setup(b => b.FindCustomerAsync(9, "dodo", It.IsAny<CancellationToken>())).ReturnsAsync(stored is null ? null : new BillingCustomer(stored, shared));

        await Billing().CheckoutAsync(9, 4, new BillingCheckoutRequest(CreditPack: "Pack10k"), CancellationToken.None);

        _gateway.Verify(g => g.CreateCheckoutAsync(It.Is<BillingCheckout>(c => c.CustomerId == sent), It.IsAny<CancellationToken>()));
    }

    [Fact]
    public async Task A_plan_checkout_still_open_is_handed_out_again_and_a_new_one_is_kept_for_reuse()
    {
        _accounts.Setup(a => a.GetByIdAsync(4, It.IsAny<CancellationToken>())).ReturnsAsync(new User { Id = 4, Email = "a@example.com", Username = "ann" });
        _accounts.Setup(a => a.FindByIdAsync(4, It.IsAny<CancellationToken>())).ReturnsAsync(new User { Id = 4, Email = "a@example.com", Username = "ann" });
        _gateway.Setup(g => g.CreateCheckoutAsync(It.IsAny<BillingCheckout>(), It.IsAny<CancellationToken>())).ReturnsAsync("https://pay/new");
        _billing.Setup(b => b.FindOpenCheckoutAsync(9, "dodo", "prod_pro_m", Now.UtcDateTime, It.IsAny<CancellationToken>())).ReturnsAsync("https://pay/open");

        var reused = await Billing().CheckoutAsync(9, 4, new BillingCheckoutRequest(PlanCode.Pro, BillingInterval.Monthly), CancellationToken.None);
        var fresh = await Billing().CheckoutAsync(9, 4, new BillingCheckoutRequest(PlanCode.Maker, BillingInterval.Monthly), CancellationToken.None);
        var pack = await Billing().CheckoutAsync(9, 4, new BillingCheckoutRequest(CreditPack: "Pack10k"), CancellationToken.None);

        Assert.Equal("https://pay/open", reused.Value.CheckoutUrl);
        Assert.Equal("https://pay/new", fresh.Value.CheckoutUrl);
        Assert.Equal("https://pay/new", pack.Value.CheckoutUrl);
        _gateway.Verify(g => g.CreateCheckoutAsync(It.Is<BillingCheckout>(c => c.ProductId == "prod_pro_m"), It.IsAny<CancellationToken>()), Times.Never);
        _billing.Verify(b => b.RecordCheckoutAsync(9, "dodo", "prod_maker_m", "https://pay/new", Now.UtcDateTime, Now.UtcDateTime.AddMinutes(30), It.IsAny<CancellationToken>()));
        _billing.Verify(b => b.RecordCheckoutAsync(9, "dodo", "prod_boost", It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Without_credentials_nothing_is_offered_and_checkout_is_unavailable()
    {
        _gateway.SetupGet(g => g.IsConfigured).Returns(false);

        var read = await Billing().GetAsync(9, CancellationToken.None);
        var checkout = await Billing().CheckoutAsync(9, 4, new BillingCheckoutRequest(PlanCode.Maker, BillingInterval.Monthly), CancellationToken.None);

        Assert.Empty(read.Value.Plans);
        Assert.Empty(read.Value.CreditPacks);
        Assert.Equal("BILLING_UNAVAILABLE", checkout.Error.Code);
    }

    [Fact]
    public async Task A_plan_or_pack_without_a_catalogue_price_is_neither_offered_nor_sold()
    {
        _options.Plans[PlanCode.Business] = new() { [BillingInterval.Yearly] = "prod_business" };
        _options.CreditPacks["Unpriced"] = new CreditPackOptions { ProductId = "prod_unpriced" };

        var read = await Billing().GetAsync(9, CancellationToken.None);
        var plan = await Billing().CheckoutAsync(9, 4, new BillingCheckoutRequest(PlanCode.Business, BillingInterval.Yearly), CancellationToken.None);
        var pack = await Billing().CheckoutAsync(9, 4, new BillingCheckoutRequest(null, null, "Unpriced"), CancellationToken.None);

        Assert.DoesNotContain(read.Value.Plans, o => o.Plan == PlanCode.Business);
        Assert.DoesNotContain(read.Value.CreditPacks, o => o.Name == "Unpriced");
        Assert.Equal(("BILLING_OFFER_INVALID", "BILLING_OFFER_INVALID"), (plan.Error.Code, pack.Error.Code));
    }

    [Fact]
    public async Task The_billing_read_lists_what_is_on_offer_and_the_subscription()
    {
        _stored.Add(Subscription(SubscriptionStatus.PastDue, Now.UtcDateTime.AddDays(3)) with { PastDueSince = Now.UtcDateTime });

        var read = await Billing().GetAsync(9, CancellationToken.None);

        Assert.Equal(
            [
                new PlanOffer(PlanCode.Maker, BillingInterval.Monthly, 5m, PlanCatalog.BuiltIn[PlanCode.Maker]),
                new PlanOffer(PlanCode.Maker, BillingInterval.Yearly, 50m, PlanCatalog.BuiltIn[PlanCode.Maker]),
                new PlanOffer(PlanCode.Pro, BillingInterval.Monthly, 24m, PlanCatalog.BuiltIn[PlanCode.Pro])
            ],
            read.Value.Plans);
        Assert.Equal((PlanSource.Default, (DateTimeOffset?)null), (read.Value.Source, read.Value.EndsAt));
        Assert.Equal(40, read.Value.Limits.Clients);
        Assert.Equal([new CreditPackOffer("Pack10k", 10_000m, 5m)], read.Value.CreditPacks);
        Assert.Equal(SubscriptionStatus.PastDue, read.Value.Subscription!.Status);
        Assert.Equal(Now, read.Value.Subscription.PastDueSince);
    }

    /// <summary>
    /// While Wbskt has set the plan, the sync leaves it alone, so a subscription would be charged and
    /// change nothing: no plan is offered or sold, and the read says who set it and until when. Credit
    /// packs are still sold. Once that plan has ended, plans are on sale again.
    /// </summary>
    [Fact]
    public async Task A_plan_wbskt_set_is_shown_with_its_end_and_no_plan_is_sold_beside_it()
    {
        Tenant = Tenant with { PlanCode = PlanCode.Business, Source = PlanSource.Operator, EndsAt = Now.UtcDateTime.AddDays(30) };

        var read = await Billing().GetAsync(9, CancellationToken.None);
        var plan = await Billing().CheckoutAsync(9, 4, new BillingCheckoutRequest(PlanCode.Pro, BillingInterval.Monthly), CancellationToken.None);

        Assert.Empty(read.Value.Plans);
        Assert.NotEmpty(read.Value.CreditPacks);
        Assert.Equal((PlanSource.Operator, (DateTimeOffset?)Now.AddDays(30)), (read.Value.Source, read.Value.EndsAt));
        Assert.Equal("BILLING_PLAN_SET_BY_OPERATOR", plan.Error.Code);
        Assert.Equal(ErrorType.Conflict, plan.Error.Type);
        _gateway.Verify(g => g.CreateCheckoutAsync(It.IsAny<BillingCheckout>(), It.IsAny<CancellationToken>()), Times.Never);

        Tenant = Tenant with { EndsAt = Now.UtcDateTime.AddDays(-1) };
        Assert.NotEmpty((await Billing().GetAsync(9, CancellationToken.None)).Value.Plans);
    }

    // ----- Changing plan -----------------------------------------------------------------------------

    [Theory]
    [InlineData(PlanCode.Pro, BillingInterval.Monthly, PlanCode.Maker, BillingInterval.Monthly, PlanChangeTiming.AtPeriodEnd)]
    [InlineData(PlanCode.Maker, BillingInterval.Monthly, PlanCode.Pro, BillingInterval.Monthly, PlanChangeTiming.Now)]
    [InlineData(PlanCode.Maker, BillingInterval.Monthly, PlanCode.Maker, BillingInterval.Yearly, PlanChangeTiming.Now)]
    [InlineData(PlanCode.Maker, BillingInterval.Yearly, PlanCode.Maker, BillingInterval.Monthly, PlanChangeTiming.AtPeriodEnd)]
    public async Task An_upgrade_changes_the_plan_at_once_and_a_downgrade_at_the_end_of_the_period(
        PlanCode from, BillingInterval fromInterval, PlanCode to, BillingInterval toInterval, PlanChangeTiming timing)
    {
        _stored.Add(Subscription(SubscriptionStatus.Active, Now.UtcDateTime.AddDays(10)) with { PlanCode = from, Interval = fromInterval });
        ProviderSays(new ProviderSubscription("sub_1", SubscriptionStatus.Active, _options.Plans[from][fromInterval], "cus_1", TenantRef, Now.AddDays(10), false));

        var result = await Billing().ChangePlanAsync(9, new ChangePlanRequest(to, toInterval), CancellationToken.None);

        Assert.True(result.IsSuccess);
        _gateway.Verify(g => g.ChangePlanAsync("sub_1", _options.Plans[to][toInterval], timing, It.IsAny<CancellationToken>()), Times.Once);
        _gateway.Verify(g => g.FindSubscriptionAsync("sub_1", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task An_upgrade_is_refused_while_wbskt_has_set_the_plan()
    {
        // Moved by staff to a contract plan, still subscribed: an upgrade would charge a proration and
        // leave the tenant on the contract until it ends.
        Tenant = Tenant with { PlanCode = PlanCode.Business, Source = PlanSource.Operator, EndsAt = Now.UtcDateTime.AddDays(30) };
        _stored.Add(Subscription(SubscriptionStatus.Active, Now.UtcDateTime.AddDays(10)) with { PlanCode = PlanCode.Maker, Interval = BillingInterval.Monthly });
        ProviderSays(new ProviderSubscription("sub_1", SubscriptionStatus.Active, _options.Plans[PlanCode.Maker][BillingInterval.Monthly], "cus_1", TenantRef, Now.AddDays(10), false));

        var result = await Billing().ChangePlanAsync(9, new ChangePlanRequest(PlanCode.Pro, BillingInterval.Monthly), CancellationToken.None);

        Assert.Equal("BILLING_PLAN_SET_BY_OPERATOR", result.Error.Code);
        _gateway.Verify(g => g.ChangePlanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<PlanChangeTiming>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_scheduled_downgrade_shows_on_the_billing_read_and_asking_for_the_current_plan_drops_it()
    {
        _stored.Add(Subscription(SubscriptionStatus.Active, Now.UtcDateTime.AddDays(10)));
        ProviderSays(new ProviderSubscription("sub_1", SubscriptionStatus.Active, "prod_pro_m", "cus_1", TenantRef, Now.AddDays(10), false,
            new ProviderScheduledChange("prod_maker_m", Now.AddDays(10))));

        var scheduled = await Billing().ChangePlanAsync(9, new ChangePlanRequest(PlanCode.Maker, BillingInterval.Monthly), CancellationToken.None);
        ProviderSays(new ProviderSubscription("sub_1", SubscriptionStatus.Active, "prod_pro_m", "cus_1", TenantRef, Now.AddDays(10), false));
        var kept = await Billing().ChangePlanAsync(9, new ChangePlanRequest(PlanCode.Pro, BillingInterval.Monthly), CancellationToken.None);

        Assert.Equal((PlanCode.Maker, BillingInterval.Monthly, Now.AddDays(10)),
            (scheduled.Value.Subscription!.ScheduledPlan, scheduled.Value.Subscription.ScheduledInterval, scheduled.Value.Subscription.ScheduledAt));
        Assert.Null(kept.Value.Subscription!.ScheduledPlan);
        _gateway.Verify(g => g.CancelScheduledChangeAsync("sub_1", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task An_upgrade_drops_a_scheduled_downgrade_first_so_the_period_end_does_not_undo_it()
    {
        _stored.Add(Subscription(SubscriptionStatus.Active, Now.UtcDateTime.AddDays(10)) with
        {
            PlanCode = PlanCode.Maker, ProductId = "prod_maker_y", Interval = BillingInterval.Yearly, ScheduledPlan = PlanCode.Maker, ScheduledInterval = BillingInterval.Monthly, ScheduledAt = Now.UtcDateTime.AddDays(10)
        });
        ProviderSays(new ProviderSubscription("sub_1", SubscriptionStatus.Active, "prod_pro_m", "cus_1", TenantRef, Now.AddDays(30), false));
        var order = new List<string>();
        _gateway.Setup(g => g.CancelScheduledChangeAsync("sub_1", It.IsAny<CancellationToken>())).Callback(() => order.Add("cancel")).Returns(Task.CompletedTask);
        _gateway.Setup(g => g.ChangePlanAsync("sub_1", "prod_pro_m", PlanChangeTiming.Now, It.IsAny<CancellationToken>())).Callback(() => order.Add("change")).Returns(Task.CompletedTask);

        var result = await Billing().ChangePlanAsync(9, new ChangePlanRequest(PlanCode.Pro, BillingInterval.Monthly), CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(["cancel", "change"], order);
    }

    [Fact]
    public async Task A_failed_upgrade_puts_back_the_downgrade_it_dropped_so_the_customer_does_not_renew_on_the_plan_they_left()
    {
        _stored.Add(Subscription(SubscriptionStatus.Active, Now.UtcDateTime.AddDays(10)) with
        {
            PlanCode = PlanCode.Maker, ProductId = "prod_maker_y", Interval = BillingInterval.Yearly, ScheduledPlan = PlanCode.Maker, ScheduledInterval = BillingInterval.Monthly, ScheduledAt = Now.UtcDateTime.AddDays(10)
        });
        _gateway.Setup(g => g.ChangePlanAsync("sub_1", "prod_pro_m", PlanChangeTiming.Now, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("card declined", null, HttpStatusCode.PaymentRequired));

        var result = await Billing().ChangePlanAsync(9, new ChangePlanRequest(PlanCode.Pro, BillingInterval.Monthly), CancellationToken.None);

        Assert.Equal("BILLING_PROVIDER_REFUSED", result.Error.Code);
        Assert.Equal(ErrorType.Conflict, result.Error.Type);
        _gateway.Verify(g => g.CancelScheduledChangeAsync("sub_1", It.IsAny<CancellationToken>()), Times.Once);
        _gateway.Verify(g => g.ChangePlanAsync("sub_1", "prod_maker_m", PlanChangeTiming.AtPeriodEnd, It.IsAny<CancellationToken>()), Times.Once);
        _gateway.Verify(g => g.FindSubscriptionAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never, "a refusal did nothing, so there is nothing to read");
    }

    [Theory]
    [InlineData("prod_maker_y", true)]
    [InlineData("prod_pro_m", false)]
    public async Task An_upgrade_that_timed_out_puts_back_the_downgrade_only_if_it_did_not_go_through(string productAfter, bool putBack)
    {
        _stored.Add(Subscription(SubscriptionStatus.Active, Now.UtcDateTime.AddDays(10)) with
        {
            PlanCode = PlanCode.Maker, ProductId = "prod_maker_y", Interval = BillingInterval.Yearly, ScheduledPlan = PlanCode.Maker, ScheduledInterval = BillingInterval.Monthly, ScheduledAt = Now.UtcDateTime.AddDays(10)
        });
        _gateway.Setup(g => g.ChangePlanAsync("sub_1", "prod_pro_m", PlanChangeTiming.Now, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("no answer", new TimeoutException()));
        ProviderSays(new ProviderSubscription("sub_1", SubscriptionStatus.Active, productAfter, "cus_1", TenantRef, Now.AddDays(30), false));

        var result = await Billing().ChangePlanAsync(9, new ChangePlanRequest(PlanCode.Pro, BillingInterval.Monthly), CancellationToken.None);

        Assert.Equal("BILLING_PROVIDER_UNAVAILABLE", result.Error.Code);
        _gateway.Verify(g => g.ChangePlanAsync("sub_1", "prod_maker_m", PlanChangeTiming.AtPeriodEnd, It.IsAny<CancellationToken>()), putBack ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "BILLING_PROVIDER_REFUSED")]
    [InlineData(HttpStatusCode.UnprocessableEntity, "BILLING_PROVIDER_REFUSED")]
    [InlineData(HttpStatusCode.Unauthorized, "BILLING_PROVIDER_UNAVAILABLE")]
    [InlineData(HttpStatusCode.TooManyRequests, "BILLING_PROVIDER_UNAVAILABLE")]
    [InlineData(HttpStatusCode.BadGateway, "BILLING_PROVIDER_UNAVAILABLE")]
    public async Task A_provider_refusal_is_a_conflict_and_anything_else_a_503(HttpStatusCode status, string code)
    {
        _accounts.Setup(a => a.GetByIdAsync(4, It.IsAny<CancellationToken>())).ReturnsAsync(new User { Id = 4, Email = "a@example.com", Username = "ann" });
        _accounts.Setup(a => a.FindByIdAsync(4, It.IsAny<CancellationToken>())).ReturnsAsync(new User { Id = 4, Email = "a@example.com", Username = "ann" });
        _gateway.Setup(g => g.CreateCheckoutAsync(It.IsAny<BillingCheckout>(), It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("no", null, status));

        var result = await Billing().CheckoutAsync(9, 4, new BillingCheckoutRequest(PlanCode.Maker, BillingInterval.Monthly), CancellationToken.None);

        Assert.Equal(code, result.Error.Code);
    }

    [Fact]
    public async Task A_provider_that_does_not_answer_in_time_is_a_provider_failure_and_a_cancelled_caller_is_not()
    {
        using var quick = new HttpMessageInvoker(new ProviderTimeoutHandler(TimeSpan.FromMilliseconds(50)) { InnerHandler = new HangingHandler() });

        var timedOut = await Assert.ThrowsAsync<HttpRequestException>(() => quick.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://provider.test/subscriptions/sub_1"), CancellationToken.None));
        Assert.IsType<TimeoutException>(timedOut.InnerException);

        // A provider timeout far beyond the caller's, so a busy runner cannot fire the two out of order.
        using var patient = new HttpMessageInvoker(new ProviderTimeoutHandler(TimeSpan.FromHours(1)) { InnerHandler = new HangingHandler() });
        using var caller = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => patient.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://provider.test/subscriptions/sub_1"), caller.Token));
    }

    [Fact]
    public async Task A_body_that_never_finishes_is_timed_out_too()
    {
        using var invoker = new HttpMessageInvoker(new ProviderTimeoutHandler(TimeSpan.FromMilliseconds(50)) { InnerHandler = new HangingBodyHandler() });

        await Assert.ThrowsAsync<HttpRequestException>(() => invoker.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://provider.test/subscriptions/sub_1"), CancellationToken.None));
    }

    private sealed class HangingBodyHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage { Content = new StreamContent(new HangingStream()) });
    }

    private sealed class HangingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    private sealed class HangingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage();
        }
    }

    [Fact]
    public async Task A_change_made_but_not_read_back_is_still_a_success_so_it_is_not_asked_for_twice()
    {
        _stored.Add(Subscription(SubscriptionStatus.Active, Now.UtcDateTime.AddDays(10)) with { PlanCode = PlanCode.Maker, ProductId = "prod_maker_m" });
        _gateway.Setup(g => g.FindSubscriptionAsync("sub_1", It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("timeout"));

        var result = await Billing().ChangePlanAsync(9, new ChangePlanRequest(PlanCode.Pro, BillingInterval.Monthly), CancellationToken.None);

        Assert.True(result.IsSuccess);
        _gateway.Verify(g => g.ChangePlanAsync("sub_1", "prod_pro_m", PlanChangeTiming.Now, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_plan_change_needs_an_offer_a_live_paid_up_subscription_and_the_provider()
    {
        var offer = await Billing().ChangePlanAsync(9, new ChangePlanRequest(PlanCode.Pro, BillingInterval.Yearly), CancellationToken.None);
        var none = await Billing().ChangePlanAsync(9, new ChangePlanRequest(PlanCode.Pro, BillingInterval.Monthly), CancellationToken.None);
        _stored.Add(Subscription(SubscriptionStatus.PastDue, Now.UtcDateTime.AddDays(10)) with { PlanCode = PlanCode.Maker, PastDueSince = Now.UtcDateTime });
        var pastDue = await Billing().ChangePlanAsync(9, new ChangePlanRequest(PlanCode.Pro, BillingInterval.Monthly), CancellationToken.None);
        _stored.Clear();
        _stored.Add(Subscription(SubscriptionStatus.Active, Now.UtcDateTime.AddDays(10)) with { PlanCode = PlanCode.Maker });
        _gateway.Setup(g => g.ChangePlanAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<PlanChangeTiming>(), It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("down"));
        var down = await Billing().ChangePlanAsync(9, new ChangePlanRequest(PlanCode.Pro, BillingInterval.Monthly), CancellationToken.None);

        Assert.Equal("BILLING_OFFER_INVALID", offer.Error.Code);
        Assert.Equal("BILLING_SUBSCRIPTION_REQUIRED", none.Error.Code);
        Assert.Equal("BILLING_SUBSCRIPTION_NOT_CHANGEABLE", pastDue.Error.Code);
        Assert.Equal("BILLING_PROVIDER_UNAVAILABLE", down.Error.Code);
    }

    [Fact]
    public async Task Dodo_changes_plan_and_drops_a_scheduled_change_with_the_documented_calls()
    {
        var handler = new StubHandler(request => request.Method == HttpMethod.Delete ? new HttpResponseMessage(HttpStatusCode.NotFound) : Json("{}"));
        var gateway = Dodo(handler);

        await gateway.ChangePlanAsync("sub_1", "prod_pro_m", PlanChangeTiming.Now, CancellationToken.None);
        await gateway.ChangePlanAsync("sub_1", "prod_maker_m", PlanChangeTiming.AtPeriodEnd, CancellationToken.None);
        await gateway.CancelScheduledChangeAsync("sub_1", CancellationToken.None);

        Assert.Equal("/subscriptions/sub_1/change-plan", handler.Requests[0].RequestUri!.AbsolutePath);
        JsonElement upgrade = JsonDocument.Parse(handler.Bodies[0]).RootElement;
        Assert.Equal(("prod_pro_m", 1, "prorated_immediately", "immediately", "prevent_change"),
            (upgrade.GetProperty("product_id").GetString(), upgrade.GetProperty("quantity").GetInt32(), upgrade.GetProperty("proration_billing_mode").GetString(),
             upgrade.GetProperty("effective_at").GetString(), upgrade.GetProperty("on_payment_failure").GetString()));
        JsonElement downgrade = JsonDocument.Parse(handler.Bodies[1]).RootElement;
        Assert.Equal(("full_immediately", "next_billing_date", true),
            (downgrade.GetProperty("proration_billing_mode").GetString(), downgrade.GetProperty("effective_at").GetString(), downgrade.GetProperty("cancel_scheduled_change_plan").GetBoolean()));
        Assert.Equal(HttpMethod.Delete, handler.Requests[2].Method);
        Assert.Equal("/subscriptions/sub_1/change-plan/scheduled", handler.Requests[2].RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task The_portal_needs_a_tenant_that_has_paid()
    {
        var none = await Billing().PortalAsync(9, CancellationToken.None);

        Assert.Equal("BILLING_CUSTOMER_NOT_FOUND", none.Error.Code);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task The_portal_of_a_customer_another_tenant_pays_as_too_or_beside_a_live_subscription_under_one_is_refused(bool shared, bool liveShared)
    {
        _billing.Setup(b => b.FindCustomerAsync(9, "dodo", It.IsAny<CancellationToken>())).ReturnsAsync(new BillingCustomer("cus_x", shared, liveShared));

        var refused = await Billing().PortalAsync(9, CancellationToken.None);

        Assert.Equal((ErrorType.Conflict, "BILLING_CUSTOMER_SHARED"), (refused.Error.Type, refused.Error.Code));
        _gateway.Verify(g => g.CreatePortalLinkAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ----- Invoices (#1129) ---------------------------------------------------------------------------

    [Fact]
    public async Task A_tenant_that_never_paid_has_no_invoices_and_the_provider_is_not_asked()
    {
        _gateway.SetupGet(g => g.IsConfigured).Returns(false);

        var page = await Billing().GetInvoicesAsync(9, new PageRequest(), CancellationToken.None);

        Assert.Empty(page.Value.Items);
        Assert.Null(page.Value.NextCursor);
        _gateway.Verify(g => g.ListCustomerPaymentsAsync(It.IsAny<string>(), It.IsAny<DateTimeOffset>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Invoices_read_the_tenants_customer_a_provider_page_at_a_time_up_to_when_the_first_page_was_read()
    {
        DateTimeOffset firstRead = Now.AddMinutes(-5);
        _billing.Setup(b => b.FindCustomerAsync(9, "dodo", It.IsAny<CancellationToken>())).ReturnsAsync(new BillingCustomer("cus_9", false));
        _gateway.Setup(g => g.ListCustomerPaymentsAsync("cus_9", firstRead, 2, 5, It.IsAny<CancellationToken>())).ReturnsAsync(new ProviderPaymentPage(
            [
                new ProviderPaymentSummary("pay_3", Now, 19m, "USD", ProviderPaymentState.Succeeded, "sub_1", null, Now, Now.AddMonths(1)),
                new ProviderPaymentSummary("pay_2", Now.AddDays(-2), 10m, "USD", ProviderPaymentState.Succeeded, null, null),
                new ProviderPaymentSummary("pay_1", Now.AddDays(-3), 10m, "USD", ProviderPaymentState.Failed, null, null)
            ],
            Full: true));
        _billing.Setup(b => b.FindCreditPurchaseAsync("dodo", "pay_2", It.IsAny<CancellationToken>())).ReturnsAsync(new TenantCreditPurchase(9, 10_000m, null));
        _billing.Setup(b => b.FindCreditPurchaseAsync("dodo", "pay_1", It.IsAny<CancellationToken>())).ReturnsAsync(new TenantCreditPurchase(77, 10_000m, null));

        var page = await Billing().GetInvoicesAsync(9, new PageRequest { Cursor = $"2.{firstRead.ToUnixTimeMilliseconds()}", Limit = 5 }, CancellationToken.None);

        Assert.Equal(
            [
                new BillingInvoiceResponse("pay_3", Now, 19m, "USD", BillingInvoiceStatus.Paid, BillingInvoiceKind.Subscription, true, Now, Now.AddMonths(1)),
                new BillingInvoiceResponse("pay_2", Now.AddDays(-2), 10m, "USD", BillingInvoiceStatus.Paid, BillingInvoiceKind.CreditPack, true, Credits: 10_000m),
                new BillingInvoiceResponse("pay_1", Now.AddDays(-3), 10m, "USD", BillingInvoiceStatus.Failed, BillingInvoiceKind.CreditPack, false)
            ],
            page.Value.Items);
        Assert.Equal($"3.{firstRead.ToUnixTimeMilliseconds()}", page.Value.NextCursor);
    }

    [Fact]
    public async Task The_first_page_of_invoices_reads_up_to_now()
    {
        _billing.Setup(b => b.FindCustomerAsync(9, "dodo", It.IsAny<CancellationToken>())).ReturnsAsync(new BillingCustomer("cus_9", false));
        _gateway.Setup(g => g.ListCustomerPaymentsAsync("cus_9", Now, 0, 20, It.IsAny<CancellationToken>())).ReturnsAsync(new ProviderPaymentPage([], Full: true));

        var page = await Billing().GetInvoicesAsync(9, new PageRequest(), CancellationToken.None);

        Assert.Equal($"1.{Now.ToUnixTimeMilliseconds()}", page.Value.NextCursor);
    }

    [Fact]
    public async Task Invoices_of_a_customer_another_tenant_pays_as_too_are_only_those_naming_this_tenant()
    {
        _billing.Setup(b => b.FindCustomerAsync(9, "dodo", It.IsAny<CancellationToken>())).ReturnsAsync(new BillingCustomer("cus_x", true));
        _gateway.Setup(g => g.ListCustomerPaymentsAsync("cus_x", Now, 0, 20, It.IsAny<CancellationToken>())).ReturnsAsync(new ProviderPaymentPage(
            [
                new ProviderPaymentSummary("pay_mine", Now, 19m, "USD", ProviderPaymentState.Succeeded, "sub_1", TenantRef),
                new ProviderPaymentSummary("pay_theirs", Now, 19m, "USD", ProviderPaymentState.Succeeded, "sub_2", Guid.NewGuid()),
                new ProviderPaymentSummary("pay_unnamed", Now, 19m, "USD", ProviderPaymentState.Succeeded, "sub_2", null)
            ],
            Full: false));

        var page = await Billing().GetInvoicesAsync(9, new PageRequest(), CancellationToken.None);

        Assert.Equal(["pay_mine"], page.Value.Items.Select(i => i.PaymentId));
        Assert.Null(page.Value.NextCursor);
    }

    [Fact]
    public async Task Invoices_are_a_503_while_the_provider_cannot_be_reached_and_a_bad_cursor_is_a_400()
    {
        _billing.Setup(b => b.FindCustomerAsync(9, "dodo", It.IsAny<CancellationToken>())).ReturnsAsync(new BillingCustomer("cus_9", false));
        _gateway.Setup(g => g.ListCustomerPaymentsAsync("cus_9", Now, 0, 20, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("down", null, HttpStatusCode.BadGateway));

        var down = await Billing().GetInvoicesAsync(9, new PageRequest(), CancellationToken.None);
        var bad = await Billing().GetInvoicesAsync(9, new PageRequest { Cursor = "2" }, CancellationToken.None);

        Assert.Equal((ErrorType.Unavailable, "BILLING_PROVIDER_UNAVAILABLE"), (down.Error.Type, down.Error.Code));
        Assert.Equal("PAGE_CURSOR_INVALID", bad.Error.Code);
    }

    [Theory]
    [InlineData("next")]
    [InlineData("1")]
    [InlineData("1.2.3")]
    [InlineData("-1.5")]
    [InlineData("2147483647.5")]
    public void An_invoice_cursor_not_handed_out_is_refused(string cursor)
    {
        Assert.Equal("PAGE_CURSOR_INVALID", InvoiceCursor.Read(cursor, Now).Error.Code);
    }

    [Fact]
    public async Task An_invoice_pdf_is_served_for_the_tenants_own_payment()
    {
        _billing.Setup(b => b.FindCustomerAsync(9, "dodo", It.IsAny<CancellationToken>())).ReturnsAsync(new BillingCustomer("cus_9", false));
        PaymentSays(new ProviderPayment("pay_1", true, "cus_9", null, "sub_1", [], false, new DateTimeOffset(2026, 10, 2, 8, 0, 0, TimeSpan.Zero)));
        _gateway.Setup(g => g.FindInvoicePdfAsync("pay_1", It.IsAny<CancellationToken>())).ReturnsAsync("%PDF-1.7"u8.ToArray());

        var pdf = await Billing().GetInvoicePdfAsync(9, "pay_1", CancellationToken.None);

        Assert.Equal("wbskt-invoice-2026-10-02-pay_1.pdf", pdf.Value.FileName);
        Assert.Equal("%PDF-1.7"u8.ToArray(), pdf.Value.Content);
    }

    [Theory]
    [InlineData("cus_other", true, false)]
    [InlineData("cus_9", true, true)]
    [InlineData("cus_9", false, false)]
    public async Task An_invoice_pdf_of_another_customers_or_tenants_payment_or_one_not_paid_is_not_found(string customerId, bool succeeded, bool shared)
    {
        _billing.Setup(b => b.FindCustomerAsync(9, "dodo", It.IsAny<CancellationToken>())).ReturnsAsync(new BillingCustomer("cus_9", shared));
        PaymentSays(new ProviderPayment("pay_1", succeeded, customerId, Guid.NewGuid(), null, [], false, Now));

        var pdf = await Billing().GetInvoicePdfAsync(9, "pay_1", CancellationToken.None);

        Assert.Equal((ErrorType.NotFound, "BILLING_INVOICE_NOT_FOUND"), (pdf.Error.Type, pdf.Error.Code));
        _gateway.Verify(g => g.FindInvoicePdfAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("pay_1")]
    [InlineData("../payments")]
    public async Task An_invoice_pdf_for_a_tenant_that_never_paid_or_an_id_of_another_shape_is_not_found(string paymentId)
    {
        if (paymentId == "../payments")
        {
            _billing.Setup(b => b.FindCustomerAsync(9, "dodo", It.IsAny<CancellationToken>())).ReturnsAsync(new BillingCustomer("cus_9", false));
        }

        var pdf = await Billing().GetInvoicePdfAsync(9, paymentId, CancellationToken.None);

        Assert.Equal("BILLING_INVOICE_NOT_FOUND", pdf.Error.Code);
        _gateway.Verify(g => g.FindPaymentAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Dodo_lists_a_customers_payments_newest_first_up_to_a_moment_without_unpaid_checkouts()
    {
        var handler = new StubHandler(_ => Json($$$"""
            {"items":[
              {"payment_id":"pay_old","status":"succeeded","total_amount":1900,"currency":"USD","created_at":"2026-10-01T00:00:00Z","subscription_id":"sub_1","refund_status":"partial",
               "service_periods":[{"subscription_id":"sub_1","starts_at":"2026-10-01T00:00:00Z","ends_at":"2026-11-01T00:00:00Z","proration_factor":1}]},
              {"payment_id":"pay_new","status":"succeeded","total_amount":4900,"currency":"USD","created_at":"2026-11-01T00:00:00Z","subscription_id":"","metadata":{"tenant_ref":"{{{TenantRef}}}"}},
              {"payment_id":"pay_open","status":"requires_payment_method","total_amount":1900,"currency":"USD","created_at":"2026-11-02T00:00:00Z"},
              {"payment_id":"pay_future","status":"some_new_status","total_amount":1900,"currency":"USD","created_at":"2026-11-02T00:00:00Z"},
              {"payment_id":"pay_fail","status":"failed","total_amount":1900,"currency":"USD","created_at":"2026-10-15T00:00:00Z"},
              {"payment_id":"pay_cb","status":"succeeded","total_amount":1900,"currency":"USD","created_at":"2026-09-01T00:00:00Z","dispute_status":"dispute_opened"},
              {"payment_id":"pay_lost","status":"succeeded","total_amount":1900,"currency":"USD","created_at":"2026-08-01T00:00:00Z","dispute_status":"dispute_lost","refund_status":"partial"}
            ]}
            """));
        var gateway = Dodo(handler);

        ProviderPaymentPage page = await gateway.ListCustomerPaymentsAsync("cus 1", Now, 3, 7, CancellationToken.None);

        Assert.Equal("/payments", handler.Requests[0].RequestUri!.AbsolutePath);
        Assert.Equal("?customer_id=cus%201&created_at_lte=2026-11-09T12%3A00%3A00.000Z&page_size=7&page_number=3", handler.Requests[0].RequestUri!.Query);
        Assert.True(page.Full);
        Assert.Equal(
            [
                new ProviderPaymentSummary("pay_new", new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero), 49m, "USD", ProviderPaymentState.Succeeded, null, TenantRef),
                new ProviderPaymentSummary("pay_fail", new DateTimeOffset(2026, 10, 15, 0, 0, 0, TimeSpan.Zero), 19m, "USD", ProviderPaymentState.Failed, null, null),
                new ProviderPaymentSummary("pay_old", new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero), 19m, "USD", ProviderPaymentState.PartiallyRefunded, "sub_1", null,
                    new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero)),
                new ProviderPaymentSummary("pay_cb", new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero), 19m, "USD", ProviderPaymentState.Disputed, null, null),
                new ProviderPaymentSummary("pay_lost", new DateTimeOffset(2026, 8, 1, 0, 0, 0, TimeSpan.Zero), 19m, "USD", ProviderPaymentState.Refunded, null, null)
            ],
            page.Payments);
    }

    [Fact]
    public async Task Dodo_serves_a_payments_invoice_pdf_and_none_for_a_payment_without_one()
    {
        byte[] pdf = "%PDF-1.7\n"u8.ToArray();
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath == "/invoices/payments/pay_1"
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(pdf) }
            : new HttpResponseMessage(HttpStatusCode.NotFound));
        var gateway = Dodo(handler);

        Assert.Equal(pdf, await gateway.FindInvoicePdfAsync("pay_1", CancellationToken.None));
        Assert.Null(await gateway.FindInvoicePdfAsync("pay_2", CancellationToken.None));
    }

    [Fact]
    public async Task An_invoice_that_is_not_a_pdf_or_is_too_large_is_a_provider_failure()
    {
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath == "/invoices/payments/pay_json"
            ? Json("""{"message":"generating"}""")
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[11 * 1024 * 1024]) });
        var gateway = Dodo(handler);

        await Assert.ThrowsAsync<HttpRequestException>(() => gateway.FindInvoicePdfAsync("pay_json", CancellationToken.None));
        await Assert.ThrowsAsync<HttpRequestException>(() => gateway.FindInvoicePdfAsync("pay_big", CancellationToken.None));
    }

    // ----- Dodo's JSON -------------------------------------------------------------------------------

    [Fact]
    public async Task Dodo_subscriptions_and_payments_are_read_with_the_tenant_from_their_metadata()
    {
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/subscriptions/sub_1" => Json($$"""
                {"subscription_id":"sub_1","status":"past_due","product_id":"prod_pro_m","customer":{"customer_id":"cus_1"},
                 "metadata":{"tenant_ref":"{{TenantRef}}"},"next_billing_date":"2026-12-09T12:00:00Z","cancel_at_next_billing_date":true,
                 "scheduled_change":{"id":"sc_1","product_id":"prod_maker_m","quantity":1,"effective_at":"2026-12-09T12:00:00Z","created_at":"2026-11-09T12:00:00Z","addons":[]} }
                """),
            "/payments/pay_1" => Json("""
                {"payment_id":"pay_1","status":"succeeded","customer":{"customer_id":"cus_1"},"metadata":{"tenant_ref":42},
                 "subscription_id":null,"product_cart":[{"product_id":"prod_boost","quantity":3}],"refund_status":"full","created_at":"2026-11-01T00:00:00Z"}
                """),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });
        var gateway = Dodo(handler);

        ProviderSubscription? subscription = await gateway.FindSubscriptionAsync("sub_1", CancellationToken.None);
        ProviderPayment? payment = await gateway.FindPaymentAsync("pay_1", CancellationToken.None);
        ProviderPayment? missing = await gateway.FindPaymentAsync("pay_x", CancellationToken.None);

        Assert.Equal(new ProviderSubscription("sub_1", SubscriptionStatus.PastDue, "prod_pro_m", "cus_1", TenantRef, new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero), true,
            new ProviderScheduledChange("prod_maker_m", new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero))), subscription);
        Assert.NotNull(payment);
        Assert.Null(payment.TenantRef);
        Assert.Null(payment.SubscriptionId);
        Assert.True(payment.Succeeded && payment.FullyRefunded);
        Assert.Equal([new PaymentLine("prod_boost", 3)], payment.Lines);
        Assert.Null(missing);
        Assert.Equal("Bearer", handler.Requests[0].Headers.Authorization?.Scheme);
    }

    [Fact]
    public async Task Dodo_reads_a_payments_latest_dispute_and_cancels_and_refunds_with_the_documented_calls()
    {
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/payments/pay_1" => Json("""
                {"payment_id":"pay_1","status":"succeeded","customer":{"customer_id":"cus_1"},"product_cart":[],"refund_status":null,
                 "disputes":[{"dispute_id":"dis_2","dispute_status":"dispute_lost","created_at":"2026-11-08T00:00:00Z"},
                             {"dispute_id":"dis_1","dispute_status":"dispute_won","created_at":"2026-11-02T00:00:00Z"}]}
                """),
            "/payments/pay_2" => Json("""{"payment_id":"pay_2","status":"succeeded","disputes":[{"dispute_status":"dispute_challenged","created_at":"2026-11-08T00:00:00Z"}]}"""),
            _ => Json("{}")
        });
        var gateway = Dodo(handler);

        ProviderPayment? lost = await gateway.FindPaymentAsync("pay_1", CancellationToken.None);
        ProviderPayment? open = await gateway.FindPaymentAsync("pay_2", CancellationToken.None);
        await gateway.CancelSubscriptionAsync("sub_1", CancellationToken.None);
        await gateway.RefundPaymentAsync("pay_3", "Duplicate", CancellationToken.None);

        Assert.Equal(PaymentDispute.Lost, lost!.Dispute);
        Assert.True(lost.Reversed);
        Assert.Equal(PaymentDispute.Open, open!.Dispute);
        Assert.False(open.Reversed);
        Assert.Equal(HttpMethod.Patch, handler.Requests[2].Method);
        Assert.Equal("/subscriptions/sub_1", handler.Requests[2].RequestUri!.AbsolutePath);
        Assert.Equal("cancelled", JsonDocument.Parse(handler.Bodies[2]).RootElement.GetProperty("status").GetString());
        Assert.Equal("/refunds", handler.Requests[3].RequestUri!.AbsolutePath);
        Assert.Equal("pay_3", JsonDocument.Parse(handler.Bodies[3]).RootElement.GetProperty("payment_id").GetString());
    }

    [Theory]
    [InlineData("cancelled", false)]
    [InlineData("active", true)]
    public async Task Cancelling_a_subscription_dodo_already_ended_is_not_a_failure(string status, bool throws)
    {
        var handler = new StubHandler(request => request.Method == HttpMethod.Patch
            ? new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
            : Json($$"""{"subscription_id":"sub_1","status":"{{status}}","product_id":"prod_pro_m","next_billing_date":"2026-12-09T12:00:00Z"}"""));
        var gateway = Dodo(handler);

        Exception? thrown = await Record.ExceptionAsync(() => gateway.CancelSubscriptionAsync("sub_1", CancellationToken.None));

        Assert.Equal(throws, thrown is HttpRequestException);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, true)]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    public async Task A_key_the_provider_refuses_is_reported_at_start(HttpStatusCode status, bool accepted)
    {
        var gateway = Dodo(new StubHandler(_ => new HttpResponseMessage(status) { Content = new StringContent("{}") }));

        Assert.Equal(accepted, await gateway.AcceptsCredentialsAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData("test_mode", true)]
    [InlineData("live_mode", true)]
    [InlineData("live", false)]
    public void An_unknown_dodo_mode_stops_the_host_at_start(string mode, bool valid)
    {
        var options = new DodoOptions { Environment = mode };

        if (valid)
        {
            options.EnsureValid();
        }
        else
        {
            Assert.Throws<InvalidOperationException>(options.EnsureValid);
        }
    }

    [Fact]
    public async Task A_dodo_checkout_carries_the_tenant_in_its_metadata()
    {
        var handler = new StubHandler(_ => Json("""{"session_id":"cks_1","checkout_url":"https://test.checkout.dodopayments.com/cks_1"}"""));

        string url = await Dodo(handler).CreateCheckoutAsync(new BillingCheckout("prod_maker_m", TenantRef, "a@example.com", "ann", "https://console.example"), CancellationToken.None);

        Assert.Equal("https://test.checkout.dodopayments.com/cks_1", url);
        using JsonDocument sent = JsonDocument.Parse(handler.Bodies[0]);
        Assert.Equal("prod_maker_m", sent.RootElement.GetProperty("product_cart")[0].GetProperty("product_id").GetString());
        Assert.Equal(TenantRef.ToString(), sent.RootElement.GetProperty("metadata").GetProperty("tenant_ref").GetString());
        Assert.Equal("a@example.com", sent.RootElement.GetProperty("customer").GetProperty("email").GetString());
        Assert.True(sent.RootElement.GetProperty("feature_flags").GetProperty("always_create_new_customer").GetBoolean());
        Assert.Equal("https://console.example", sent.RootElement.GetProperty("return_url").GetString());
    }

    [Fact]
    public async Task A_dodo_checkout_with_an_empty_customer_id_makes_a_new_customer()
    {
        var handler = new StubHandler(_ => Json("""{"session_id":"cks_1","checkout_url":"https://test.checkout.dodopayments.com/cks_1"}"""));

        await Dodo(handler).CreateCheckoutAsync(new BillingCheckout("prod_boost", TenantRef, "a@example.com", "ann", null, ""), CancellationToken.None);

        using JsonDocument sent = JsonDocument.Parse(handler.Bodies[0]);
        Assert.Equal("a@example.com", sent.RootElement.GetProperty("customer").GetProperty("email").GetString());
        Assert.True(sent.RootElement.GetProperty("feature_flags").GetProperty("always_create_new_customer").GetBoolean());
    }

    [Fact]
    public async Task A_dodo_checkout_for_a_tenant_with_a_customer_attaches_that_customer()
    {
        var handler = new StubHandler(_ => Json("""{"session_id":"cks_1","checkout_url":"https://test.checkout.dodopayments.com/cks_1"}"""));

        await Dodo(handler).CreateCheckoutAsync(new BillingCheckout("prod_boost", TenantRef, "a@example.com", "ann", null, "cus_own"), CancellationToken.None);

        using JsonDocument sent = JsonDocument.Parse(handler.Bodies[0]);
        JsonElement customer = sent.RootElement.GetProperty("customer");
        Assert.Equal("cus_own", customer.GetProperty("customer_id").GetString());
        Assert.False(customer.TryGetProperty("email", out _));
        Assert.False(sent.RootElement.TryGetProperty("feature_flags", out _));
    }

    [Fact]
    public void A_dodo_webhook_is_read_only_with_a_valid_signature()
    {
        const string body = """{"business_id":"bus_1","type":"payment.succeeded","timestamp":"2026-11-09T12:00:00Z","data":{"payload_type":"Payment","payment_id":"pay_1","subscription_id":"sub_1"}}""";
        string timestamp = Now.ToUnixTimeSeconds().ToString();
        var headers = new Dictionary<string, string>
        {
            ["webhook-id"] = "evt_1",
            ["webhook-timestamp"] = timestamp,
            ["webhook-signature"] = StandardWebhookSignature.Sign(Secret, "evt_1", timestamp, body)
        };
        var gateway = Dodo(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)));

        Assert.Equal(new ProviderWebhook("evt_1", "payment.succeeded", "sub_1", "pay_1"), gateway.ReadWebhook(headers, body));
        Assert.Null(gateway.ReadWebhook(headers, body.Replace("pay_1", "pay_2")));
        Assert.Null(gateway.ReadWebhook(new Dictionary<string, string>(headers) { ["webhook-id"] = "evt_2" }, body));
    }

    [Theory]
    [InlineData("payment.succeeded", false)]
    [InlineData("subscription.active", false)]
    [InlineData("refund.succeeded", false)]
    [InlineData("dispute.opened", false)]
    [InlineData("checkout_session.created", true)]
    [InlineData("customer.updated", true)]
    [InlineData("abandoned_checkout.detected", true)]
    public void A_dodo_webhook_is_informational_unless_it_can_change_what_a_tenant_has(string type, bool informational)
    {
        string body = $$$"""{"type":"{{{type}}}","data":{"payment_id":"pay_1"}}""";
        string timestamp = Now.ToUnixTimeSeconds().ToString();
        var headers = new Dictionary<string, string>
        {
            ["webhook-id"] = "evt_1",
            ["webhook-timestamp"] = timestamp,
            ["webhook-signature"] = StandardWebhookSignature.Sign(Secret, "evt_1", timestamp, body)
        };

        ProviderWebhook? webhook = Dodo(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK))).ReadWebhook(headers, body);

        Assert.Equal(informational, webhook?.Informational);
    }

    [Fact]
    public async Task Dodo_lists_what_was_made_since_a_time_page_by_page_until_a_short_page()
    {
        string Page(int count, string prefix) =>
            "{\"items\":[" + string.Join(",", Enumerable.Range(0, count).Select(i => $"{{\"{prefix}_id\":\"{prefix}_{i}\"}}")) + "]}";
        var handler = new StubHandler(request => request.RequestUri!.Query.Contains("page_number=0") ? Json(Page(100, "subscription")) : Json(Page(1, "subscription")));
        var gateway = Dodo(handler);

        ProviderIdList listed = await gateway.ListSubscriptionIdsAsync(new DateTimeOffset(2026, 11, 6, 12, 0, 0, TimeSpan.Zero), CancellationToken.None);

        // The second page's one item shifted down from the first while it paged, so it is kept once.
        Assert.Equal(100, listed.Ids.Count);
        Assert.True(listed.Complete);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal("/subscriptions", handler.Requests[0].RequestUri!.AbsolutePath);
        Assert.Equal("?created_at_gte=2026-11-06T12%3A00%3A00.000Z&page_size=100&page_number=1", handler.Requests[1].RequestUri!.Query);
    }

    [Fact]
    public async Task Dodo_leaves_a_checkout_never_paid_for_out_of_the_subscriptions_listed()
    {
        var gateway = Dodo(new StubHandler(_ => Json("""{"items":[{"subscription_id":"sub_open","status":"pending"},{"subscription_id":"sub_paid","status":"active"}]}""")));

        ProviderIdList listed = await gateway.ListSubscriptionIdsAsync(Now, CancellationToken.None);

        Assert.Equal(["sub_paid"], listed.Ids);
    }

    [Fact]
    public async Task Dodo_stops_listing_at_the_page_cap_and_says_the_list_is_cut_short()
    {
        int next = 0;
        var gateway = Dodo(new StubHandler(_ => Json("{\"items\":[" + string.Join(",", Enumerable.Range(0, 100).Select(_ => $"{{\"payment_id\":\"pay_{next++}\"}}")) + "]}")));

        ProviderIdList listed = await gateway.ListPaymentIdsAsync(Now, CancellationToken.None);

        Assert.False(listed.Complete);
        Assert.Equal(5000, listed.Ids.Count);
    }

    [Fact]
    public async Task Dodo_refuses_a_list_answer_without_items_rather_than_reading_it_as_empty()
    {
        var gateway = Dodo(new StubHandler(_ => Json("""{"data":[]}""")));

        await Assert.ThrowsAsync<InvalidOperationException>(() => gateway.ListPaymentIdsAsync(Now, CancellationToken.None));
    }

    [Fact]
    public async Task The_reconcile_reads_each_recent_subscription_and_payment_again_and_one_failing_stops_none_of_the_rest()
    {
        GivenReconcileDue();
        _gateway.Setup(g => g.ListSubscriptionIdsAsync(Now - _options.ReconcileWindow, It.IsAny<CancellationToken>())).ReturnsAsync(new ProviderIdList(["sub_bad", "sub_gone"], Complete: true));
        _gateway.Setup(g => g.ListPaymentIdsAsync(Now - _options.ReconcileWindow, It.IsAny<CancellationToken>())).ReturnsAsync(new ProviderIdList(["pay_1"], Complete: true));
        _gateway.Setup(g => g.FindSubscriptionAsync("sub_bad", It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("down"));
        var metrics = new AuthMetrics();
        List<string> recorded = RecordReconciles(metrics, out MeterListener listener);
        using (listener)
        {
            await Reconcile(metrics).RunAsync(CancellationToken.None);
        }

        _gateway.Verify(g => g.FindSubscriptionAsync("sub_gone", It.IsAny<CancellationToken>()), Times.Once);
        _gateway.Verify(g => g.FindPaymentAsync("pay_1", It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(["subscription/failed", "subscription/set_aside", "payment/set_aside"], recorded);
    }

    [Fact]
    public async Task The_reconcile_reads_the_payments_behind_recent_refunds_and_disputes_once_each()
    {
        GivenReconcileDue();
        _gateway.Setup(g => g.ListSubscriptionIdsAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ProviderIdList([], Complete: true));
        _gateway.Setup(g => g.ListPaymentIdsAsync(Now - _options.ReconcileWindow, It.IsAny<CancellationToken>())).ReturnsAsync(new ProviderIdList(["pay_new"], Complete: true));
        _gateway.Setup(g => g.ListRefundedPaymentIdsAsync(Now - _options.ReconcileWindow, It.IsAny<CancellationToken>())).ReturnsAsync(new ProviderIdList(["pay_new", "pay_old"], Complete: true));
        _gateway.Setup(g => g.ListDisputedPaymentIdsAsync(Now - _options.DisputeReconcileWindow, It.IsAny<CancellationToken>())).ReturnsAsync(new ProviderIdList(["pay_old", "pay_disputed"], Complete: true));
        var metrics = new AuthMetrics();
        List<string> recorded = RecordReconciles(metrics, out MeterListener listener);
        using (listener)
        {
            await Reconcile(metrics).RunAsync(CancellationToken.None);
        }

        _gateway.Verify(g => g.FindPaymentAsync("pay_new", It.IsAny<CancellationToken>()), Times.Once);
        _gateway.Verify(g => g.FindPaymentAsync("pay_old", It.IsAny<CancellationToken>()), Times.Once);
        _gateway.Verify(g => g.FindPaymentAsync("pay_disputed", It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(["payment/set_aside", "refund/set_aside", "dispute/set_aside"], recorded);
    }

    [Fact]
    public async Task Dodo_lists_refunds_and_disputes_by_the_payment_they_reverse()
    {
        var handler = new StubHandler(request => request.RequestUri!.AbsolutePath == "/refunds"
            ? Json("""{"items":[{"refund_id":"rfn_1","payment_id":"pay_1","status":"succeeded"}]}""")
            : Json("""{"items":[{"dispute_id":"dsp_1","payment_id":"pay_2","dispute_status":"dispute_lost"}]}"""));
        var gateway = Dodo(handler);

        ProviderIdList refunded = await gateway.ListRefundedPaymentIdsAsync(Now, CancellationToken.None);
        ProviderIdList disputed = await gateway.ListDisputedPaymentIdsAsync(Now, CancellationToken.None);

        Assert.Equal(["pay_1"], refunded.Ids);
        Assert.Equal(["pay_2"], disputed.Ids);
        Assert.Equal(["/refunds", "/disputes"], handler.Requests.Select(r => r.RequestUri!.AbsolutePath));
    }

    [Fact]
    public async Task A_list_the_provider_refuses_is_counted_and_the_other_kind_still_runs()
    {
        GivenReconcileDue();
        _gateway.Setup(g => g.ListSubscriptionIdsAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("401"));
        _gateway.Setup(g => g.ListPaymentIdsAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ProviderIdList(["pay_1"], Complete: false));
        var metrics = new AuthMetrics();
        List<string> recorded = RecordReconciles(metrics, out MeterListener listener);
        using (listener)
        {
            await Reconcile(metrics).RunAsync(CancellationToken.None);
        }

        _gateway.Verify(g => g.FindPaymentAsync("pay_1", It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(["subscription_list/failed", "payment_list/truncated", "payment/set_aside"], recorded);
    }

    [Fact]
    public async Task A_provider_timeout_is_counted_as_a_failure_and_the_rest_still_run()
    {
        GivenReconcileDue();
        _gateway.Setup(g => g.ListSubscriptionIdsAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ThrowsAsync(new TaskCanceledException("timeout"));
        _gateway.Setup(g => g.ListPaymentIdsAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ProviderIdList(["pay_slow", "pay_1"], Complete: true));
        _gateway.Setup(g => g.FindPaymentAsync("pay_slow", It.IsAny<CancellationToken>())).ThrowsAsync(new TaskCanceledException("timeout"));
        var metrics = new AuthMetrics();
        List<string> recorded = RecordReconciles(metrics, out MeterListener listener);
        using (listener)
        {
            await Reconcile(metrics).RunAsync(CancellationToken.None);
        }

        _gateway.Verify(g => g.FindPaymentAsync("pay_1", It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(["subscription_list/failed", "payment/failed", "payment/set_aside"], recorded);
    }

    [Fact]
    public async Task A_run_stopped_partway_gives_its_claim_back()
    {
        GivenReconcileDue();
        using var stopping = new CancellationTokenSource();
        _gateway.Setup(g => g.ListSubscriptionIdsAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                stopping.Cancel();
                return Task.FromException<ProviderIdList>(new OperationCanceledException(stopping.Token));
            });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Reconcile(new AuthMetrics()).RunAsync(stopping.Token));

        _billing.Verify(b => b.ReleaseReconcileAsync("dodo", Now.UtcDateTime, CancellationToken.None), Times.Once);
        _gateway.Verify(g => g.ListPaymentIdsAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task The_reconcile_does_nothing_when_another_replica_or_an_earlier_start_already_ran_it()
    {
        _gateway.Setup(g => g.IsConfigured).Returns(true);
        _gateway.Setup(g => g.Name).Returns("dodo");
        _billing.Setup(b => b.ClaimReconcileAsync("dodo", Now.UtcDateTime, _options.ReconcileEvery, It.IsAny<CancellationToken>())).ReturnsAsync(false);

        await Reconcile(new AuthMetrics()).RunAsync(CancellationToken.None);

        _gateway.Verify(g => g.ListSubscriptionIdsAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task The_reconcile_does_nothing_without_a_provider()
    {
        _gateway.Setup(g => g.IsConfigured).Returns(false);

        await Reconcile(new AuthMetrics()).RunAsync(CancellationToken.None);

        _gateway.Verify(g => g.ListSubscriptionIdsAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()), Times.Never);
        _billing.Verify(b => b.ClaimReconcileAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private void GivenReconcileDue()
    {
        _options.ReconcilePause = TimeSpan.Zero;
        _gateway.Setup(g => g.IsConfigured).Returns(true);
        _gateway.Setup(g => g.Name).Returns("dodo");
        _billing.Setup(b => b.ClaimReconcileAsync("dodo", Now.UtcDateTime, _options.ReconcileEvery, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _gateway.Setup(g => g.ListRefundedPaymentIdsAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ProviderIdList([], Complete: true));
        _gateway.Setup(g => g.ListDisputedPaymentIdsAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ProviderIdList([], Complete: true));
    }

    private BillingReconcile Reconcile(AuthMetrics metrics) =>
        new(_gateway.Object, Sync(), _billing.Object, Options.Create(_options), new FixedClock(Now), metrics, NullLogger<BillingReconcile>.Instance);

    // Counts of one, in order: the zeroes each series starts at are not what the reconcile did.
    private static List<string> RecordReconciles(AuthMetrics metrics, out MeterListener listener)
    {
        List<string> recorded = [];
        listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (ReferenceEquals(instrument, metrics.BillingReconciles))
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            if (value > 0)
            {
                Dictionary<string, object?> byKey = tags.ToArray().ToDictionary(t => t.Key, t => t.Value);
                recorded.Add($"{byKey["kind"]}/{byKey["outcome"]}");
            }
        });
        listener.Start();
        return recorded;
    }

    [Fact]
    public async Task Dodo_reads_a_products_price_in_dollars_and_its_billing_interval()
    {
        var gateway = Dodo(new StubHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/products/prod_y" => Json("""{"product_id":"prod_y","is_recurring":true,"price":{"type":"recurring_price","price":5000,"currency":"USD","payment_frequency_count":1,"payment_frequency_interval":"Year"}}"""),
            "/products/prod_q" => Json("""{"product_id":"prod_q","is_recurring":true,"price":{"type":"recurring_price","price":1500,"currency":"USD","payment_frequency_count":3,"payment_frequency_interval":"Month"}}"""),
            "/products/prod_pack" => Json("""{"product_id":"prod_pack","is_recurring":false,"price":{"type":"one_time_price","price":500,"currency":"EUR"}}"""),
            "/products/prod_12m" => Json("""{"product_id":"prod_12m","is_recurring":true,"price":{"type":"recurring_price","price":24000,"currency":"USD","payment_frequency_count":12,"payment_frequency_interval":"month","discount_bps":1000,"trial_period_days":14}}"""),
            "/products/prod_usage" => Json("""{"product_id":"prod_usage","is_recurring":true,"price":{"type":"usage_based_price","fixed_price":2400,"currency":"USD","payment_frequency_count":1,"payment_frequency_interval":"Month"}}"""),
            "/products/prod_bad" => new HttpResponseMessage(HttpStatusCode.UnprocessableEntity),
            "/products/prod_pwyw" => Json("""{"product_id":"prod_pwyw","is_recurring":false,"price":{"type":"one_time_price","price":500,"currency":"USD","pay_what_you_want":true}}"""),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        }));

        Assert.Equal(new ProviderProduct(50m, "USD", true, BillingInterval.Yearly), await gateway.FindProductAsync("prod_y", CancellationToken.None));
        Assert.Equal(new ProviderProduct(15m, "USD", true, null), await gateway.FindProductAsync("prod_q", CancellationToken.None));
        Assert.Equal(new ProviderProduct(5m, "EUR", false, null), await gateway.FindProductAsync("prod_pack", CancellationToken.None));
        Assert.Equal(new ProviderProduct(240m, "USD", true, BillingInterval.Yearly, Discounted: true, TrialDays: 14), await gateway.FindProductAsync("prod_12m", CancellationToken.None));
        Assert.Equal(new ProviderProduct(24m, "USD", true, BillingInterval.Monthly, UsageBased: true), await gateway.FindProductAsync("prod_usage", CancellationToken.None));
        Assert.Equal(new ProviderProduct(5m, "USD", false, null, BuyerSetsAmount: true), await gateway.FindProductAsync("prod_pwyw", CancellationToken.None));
        await Assert.ThrowsAsync<HttpRequestException>(() => gateway.FindProductAsync("prod_bad", CancellationToken.None));
        Assert.Null(await gateway.FindProductAsync("prod_gone", CancellationToken.None));
    }

    [Fact]
    public async Task The_start_check_names_each_product_priced_otherwise_than_the_catalogue()
    {
        var options = new BillingOptions
        {
            Plans = new()
            {
                [PlanCode.Maker] = new() { [BillingInterval.Monthly] = "prod_ok", [BillingInterval.Yearly] = "prod_monthly_as_yearly" },
                [PlanCode.Pro] = new() { [BillingInterval.Monthly] = "prod_maker", [BillingInterval.Yearly] = "" },
                [PlanCode.Team] = new() { [BillingInterval.Monthly] = "prod_trial", [BillingInterval.Yearly] = "prod_gone" },
                [PlanCode.Business] = new() { [BillingInterval.Yearly] = "prod_business" }
            },
            CreditPacks = new()
            {
                ["Pack10k"] = new CreditPackOptions { ProductId = "prod_pack" },
                ["Unpriced"] = new CreditPackOptions { ProductId = "prod_unpriced" }
            }
        };
        _gateway.Setup(g => g.FindProductAsync("prod_ok", It.IsAny<CancellationToken>())).ReturnsAsync(new ProviderProduct(5m, "USD", true, BillingInterval.Monthly));
        _gateway.Setup(g => g.FindProductAsync("prod_monthly_as_yearly", It.IsAny<CancellationToken>())).ReturnsAsync(new ProviderProduct(50m, "USD", true, BillingInterval.Monthly));
        _gateway.Setup(g => g.FindProductAsync("prod_maker", It.IsAny<CancellationToken>())).ReturnsAsync(new ProviderProduct(5m, "USD", true, BillingInterval.Monthly));
        _gateway.Setup(g => g.FindProductAsync("prod_pack", It.IsAny<CancellationToken>())).ReturnsAsync(new ProviderProduct(5m, "usd", false, null, BuyerSetsAmount: true));
        _gateway.Setup(g => g.FindProductAsync("prod_gone", It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("Dodo refused to read a product: 422."));
        _gateway.Setup(g => g.FindProductAsync("prod_trial", It.IsAny<CancellationToken>())).ReturnsAsync(new ProviderProduct(99m, "USD", true, BillingInterval.Monthly, Discounted: true, TrialDays: 30));

        IReadOnlyCollection<string> problems = await PaymentGatewayCheck.FindPriceProblemsAsync(_gateway.Object, options, CancellationToken.None);

        Assert.Equal(
            [
                "Maker Yearly (prod_monthly_as_yearly) is billed Monthly, not Yearly.",
                "Pro Monthly (prod_maker) costs 5 USD, not 24 USD.",
                "Team Monthly (prod_trial) has a discount, so it sells for less than 99 USD.",
                "Team Monthly (prod_trial) has a 30-day free trial, which the plan catalogue does not give.",
                "Team Yearly (prod_gone) could not be read: Dodo refused to read a product: 422.",
                "Business Yearly (prod_business) is configured, but the catalogue has no price for it, so it is not offered.",
                "credit pack Pack10k (prod_pack) lets the buyer choose the amount, so 5 usd is only the least it sells for.",
                "credit pack Unpriced (prod_unpriced) is configured, but the catalogue has no pack by that name, so it is not offered."
            ],
            problems);
    }

    [Fact]
    public void An_empty_product_id_finds_no_plan_and_no_pack()
    {
        var options = new BillingOptions
        {
            Plans = new() { [PlanCode.Maker] = new() { [BillingInterval.Monthly] = "" } },
            CreditPacks = new() { ["Pack10k"] = new CreditPackOptions { ProductId = "" } }
        };

        Assert.Null(options.FindPlan(""));
        Assert.Null(options.FindCreditPack(""));
    }

    // ----- Helpers -----------------------------------------------------------------------------------

    private TenantBillingSync Sync() => new(
        _gateway.Object, _billing.Object, _plans.Object, _planService.Object, _audit.Object, _notifier.Object,
        Options.Create(_options), new FixedClock(Now), new AuthMetrics(), NullLogger<TenantBillingSync>.Instance);

    private BillingWebhookService Webhooks() => new(_gateway.Object, _billing.Object, Sync(), new AuthMetrics(), NullLogger<BillingWebhookService>.Instance);

    private TenantBillingService Billing() => new(
        _gateway.Object, _billing.Object, _plans.Object, _accounts.Object, Options.Create(_options), new FixedClock(Now), Sync(),
        new PlanCatalog(Options.Create(new PlanCatalogOptions())), NullLogger<TenantBillingService>.Instance);

    private static DodoPaymentGateway Dodo(StubHandler handler)
    {
        var options = new DodoOptions { ApiKey = "test-key", WebhookSecret = Secret };
        var http = new HttpClient(handler) { BaseAddress = options.ResolveBaseAddress() };
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", options.ApiKey);
        return new DodoPaymentGateway(http, Options.Create(options), new FixedClock(Now), NullLogger<DodoPaymentGateway>.Instance);
    }

    private void ProviderSays(ProviderSubscription subscription) =>
        _gateway.Setup(g => g.FindSubscriptionAsync(subscription.Id, It.IsAny<CancellationToken>())).ReturnsAsync(subscription);

    private void PaymentSays(ProviderPayment payment) =>
        _gateway.Setup(g => g.FindPaymentAsync(payment.Id, It.IsAny<CancellationToken>())).ReturnsAsync(payment);

    private void Delivered(ProviderWebhook webhook, DateTime? processedAt)
    {
        _gateway.Setup(g => g.ReadWebhook(It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<string>())).Returns(webhook);
        _billing.Setup(b => b.RecordWebhookAsync("dodo", webhook.EventId, webhook.Type, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BillingWebhookDelivery(5, processedAt));
    }

    private void VerifyPlanNotSet() =>
        _planService.Verify(p => p.SetAsync(It.IsAny<Guid>(), It.IsAny<SetTenantPlanRequest>(), It.IsAny<PlanSource>(), It.IsAny<CancellationToken>()), Times.Never);

    private static TenantSubscription Subscription(SubscriptionStatus status, DateTime periodEnd) =>
        new(9, "dodo", "sub_1", "cus_1", "prod_pro_m", PlanCode.Pro, BillingInterval.Monthly, status, periodEnd, false, null, null);

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            return respond(request);
        }
    }
}
