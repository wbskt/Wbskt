using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using Wbskt.Auth.Host.Models;
using Wbskt.Auth.Host.Providers;
using Wbskt.Auth.Models;
using Wbskt.Infrastructure;
using Wbskt.Infrastructure.Billing;
using Wbskt.Models;
using Wbskt.Models.Billing;

namespace Wbskt.Auth.Host.Services.Billing;

internal sealed class TenantBillingService(
    IPaymentGateway gateway,
    ITenantBillingProvider billing,
    ITenantPlanProvider plans,
    IAccountProvider accounts,
    IOptions<BillingOptions> options,
    TimeProvider clock,
    TenantBillingSync sync,
    PlanCatalog catalog,
    ILogger<TenantBillingService> logger) : ITenantBillingService
{
    private static readonly Error TenantNotFound = Error.Forbidden("TENANT_NOT_FOUND", "Tenant not found.");
    private static readonly Error PlanSetByOperator = Error.Conflict(
        "BILLING_PLAN_SET_BY_OPERATOR",
        "Wbskt has set this tenant's plan, so a subscription would charge beside it and change nothing. Contact us to change the plan; credit packs can still be bought.");
    private static readonly Error InvoiceNotFound = Error.NotFound("BILLING_INVOICE_NOT_FOUND", "No invoice of this account has that payment id.");
    private static readonly Regex PaymentIdShape = new("^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant);
    private const int InvoicePageSize = 20;
    private const int ProviderMaxPageSize = 100;

    private static readonly Error NotConfigured = Error.Unavailable("BILLING_UNAVAILABLE", "Payments are not set up on this deployment.");

    public async Task<Result<Page<CreditPurchaseResponse>>> GetCreditPurchasesAsync(PageRequest page, DateTimeOffset? expiresAfter, CancellationToken ct)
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

        int take = page.LimitOr(Paging.MaxPageSize);
        IReadOnlyCollection<CreditPurchaseResponse> rows = await billing.GetCreditPurchasesAsync((int?)after.Value, take, expiresAfter?.UtcDateTime, ct);
        return new Page<CreditPurchaseResponse>
        {
            Items = rows,
            NextCursor = rows.Count == take ? PageRequest.KeyCursor(rows.Last().Id) : null
        };
    }

    public async Task<Result<TenantBillingResponse>> GetAsync(int tenantId, CancellationToken ct)
    {
        if (await plans.FindByIdAsync(tenantId, ct) is not { } tenant)
        {
            return TenantNotFound;
        }

        TenantSubscription? subscription = SubscriptionPlan.Deciding(await billing.GetSubscriptionsAsync(tenantId, ct));
        BillingOptions offers = options.Value;
        bool operatorPlan = tenant.IsOperatorPlanAt(clock.GetUtcNow().UtcDateTime);
        return new TenantBillingResponse(
            tenant.PlanCode,
            subscription is null ? null : new TenantSubscriptionResponse(
                subscription.PlanCode,
                subscription.Interval,
                subscription.Status,
                subscription.CurrentPeriodEnd.ToUtcOffset(),
                subscription.CancelAtPeriodEnd,
                subscription.PastDueSince?.ToUtcOffset(),
                subscription.ScheduledPlan,
                subscription.ScheduledInterval,
                subscription.ScheduledAt?.ToUtcOffset()),
            gateway.IsConfigured && !operatorPlan
                ? offers.Plans
                    .SelectMany(p => p.Value.Keys
                        .Where(interval => offers.FindOfferedPlanProduct(p.Key, interval) is not null)
                        .Select(interval => new PlanOffer(p.Key, interval, PlanPrices.UsdFor(p.Key, interval) ?? 0m, catalog.LimitsFor(p.Key))))
                    .OrderBy(o => o.Plan).ThenBy(o => o.Interval).ToList()
                : [],
            gateway.IsConfigured
                ? offers.OfferedCreditPacks().Select(p => new CreditPackOffer(p.Name, p.Pack.Credits, p.Pack.Usd)).OrderBy(o => o.Credits).ToList()
                : [],
            tenant.Source,
            tenant.Source == PlanSource.Operator ? tenant.EndsAt?.ToUtcOffset() : null,
            catalog.LimitsFor(tenant.PlanCode, tenant.LimitOverrides));
    }

    public async Task<Result<BillingCheckoutResponse>> CheckoutAsync(int tenantId, int userId, BillingCheckoutRequest request, CancellationToken ct)
    {
        if (!gateway.IsConfigured)
        {
            return NotConfigured;
        }

        Result<string> product = await ResolveProductAsync(tenantId, request, ct);
        if (product.IsFailure)
        {
            return product.Error;
        }

        if (await plans.FindByIdAsync(tenantId, ct) is not { } tenant)
        {
            return TenantNotFound;
        }

        // A plan checkout still open is handed out again, so two tabs or two admins pay for one subscription.
        DateTime now = clock.GetUtcNow().UtcDateTime;
        bool plan = request.Plan is not null;

        // The sync never moves a plan an operator set (TenantBillingSync.ApplyAsync), so a subscription
        // would be paid for and change nothing until that plan ends. Credit packs are still sold.
        if (plan && tenant.IsOperatorPlanAt(now))
        {
            return PlanSetByOperator;
        }
        if (plan && await billing.FindOpenCheckoutAsync(tenantId, gateway.Name, product.Value, now, ct) is { } open)
        {
            return new BillingCheckoutResponse(open);
        }

        // The tenant pays as its own customer once it has one. One it shares with another tenant (from a
        // checkout before this) is not used again: the checkout makes the tenant a customer of its own.
        User buyer = await accounts.GetByIdAsync(userId, ct);
        BillingCustomer? customer = await billing.FindCustomerAsync(tenantId, gateway.Name, ct);
        string? customerId = customer is { Shared: false } ? customer.CustomerId : null;
        if (customer is { Shared: true })
        {
            logger.LogInformation("Tenant {TenantId} pays {Provider} as customer {CustomerId}, which another tenant pays as too; its checkout makes it a customer of its own.", tenantId, gateway.Name, customer.CustomerId);
        }

        try
        {
            string url = await gateway.CreateCheckoutAsync(new BillingCheckout(product.Value, tenant.TenantRefId, buyer.Email, buyer.Username, options.Value.ReturnUrl, customerId), ct);
            if (plan)
            {
                await billing.RecordCheckoutAsync(tenantId, gateway.Name, product.Value, url, now, now + options.Value.CheckoutReuseWindow, ct);
            }

            logger.LogInformation("User {UserId} started a {Provider} checkout for product {ProductId} for tenant {TenantId}.", userId, gateway.Name, product.Value, tenantId);
            return new BillingCheckoutResponse(url);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "{Provider} refused or could not take a checkout for tenant {TenantId}.", gateway.Name, tenantId);
            return ProviderFailure.ToError(ex);
        }
    }

    public async Task<Result<TenantBillingResponse>> ChangePlanAsync(int tenantId, ChangePlanRequest request, CancellationToken ct)
    {
        if (!gateway.IsConfigured)
        {
            return NotConfigured;
        }

        if (options.Value.FindOfferedPlanProduct(request.Plan, request.Interval) is not { } productId)
        {
            return Error.Validation("BILLING_OFFER_INVALID", $"{request.Plan} billed {request.Interval} is not offered.");
        }

        if (SubscriptionPlan.Deciding(await billing.GetSubscriptionsAsync(tenantId, ct)) is not { } current || !SubscriptionPlan.IsBilling(current))
        {
            return Error.Conflict("BILLING_SUBSCRIPTION_REQUIRED", "The tenant has no subscription to change. Start one with a checkout.");
        }

        if (current.CancelAtPeriodEnd || current.PastDueSince is not null)
        {
            return Error.Conflict(
                "BILLING_SUBSCRIPTION_NOT_CHANGEABLE",
                "The subscription is cancelled or has a failed payment. Resume it or settle the payment in the billing portal first.");
        }

        bool same = current.PlanCode == request.Plan && current.Interval == request.Interval;
        bool upgrade = request.Plan > current.PlanCode
            || (request.Plan == current.PlanCode && current.Interval == BillingInterval.Monthly && request.Interval == BillingInterval.Yearly);

        // An upgrade is charged now, but the plan Wbskt set stays until it ends, so it would be paid for
        // and change nothing, as a checkout would. A downgrade takes effect at the period's end and is left.
        if (upgrade && await plans.FindByIdAsync(tenantId, ct) is { } tenant && tenant.IsOperatorPlanAt(clock.GetUtcNow().UtcDateTime))
        {
            return PlanSetByOperator;
        }
        try
        {
            if (same)
            {
                if (current.ScheduledPlan is null)
                {
                    return await GetAsync(tenantId, ct);
                }

                await gateway.CancelScheduledChangeAsync(current.SubscriptionId, ct);
            }
            else if (upgrade)
            {
                await UpgradeAsync(current, productId, ct);
            }
            else
            {
                await gateway.ChangePlanAsync(current.SubscriptionId, productId, PlanChangeTiming.AtPeriodEnd, ct);
            }

        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "{Provider} refused or could not change subscription {SubscriptionId} of tenant {TenantId}.", gateway.Name, current.SubscriptionId, tenantId);
            return ProviderFailure.ToError(ex);
        }

        // The provider's webhooks follow, but the caller sees the change now. A failed upgrade charge
        // leaves the subscription on its plan, and the read says so. The change is made either way, so a
        // read that fails here is left to the webhook rather than answered as a failure to be retried.
        try
        {
            await sync.SyncSubscriptionAsync(current.SubscriptionId, ct);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "Subscription {SubscriptionId} of tenant {TenantId} was changed but could not be read back; its webhook will bring it in.", current.SubscriptionId, tenantId);
        }

        logger.LogInformation(
            "Tenant {TenantId} asked to move subscription {SubscriptionId} from {Plan} {Interval} to {NewPlan} {NewInterval} ({Timing}).",
            tenantId, current.SubscriptionId, current.PlanCode, current.Interval, request.Plan, request.Interval,
            same ? "scheduled change dropped" : upgrade ? "now" : "at period end");
        return await GetAsync(tenantId, ct);
    }

    /// <summary>
    /// Moves the subscription up at once. A downgrade still scheduled would undo the upgrade at the
    /// period's end, so it is dropped first, and scheduled again if the upgrade does not go through, so
    /// the customer does not renew on the plan they asked to leave. An upgrade that timed out or met a
    /// server error may have gone through, so the subscription is read first and the downgrade put back
    /// only if it is still on its old product.
    /// </summary>
    private async Task UpgradeAsync(TenantSubscription current, string productId, CancellationToken ct)
    {
        if (current.ScheduledPlan is not { } scheduledPlan || current.ScheduledInterval is not { } scheduledInterval)
        {
            await gateway.ChangePlanAsync(current.SubscriptionId, productId, PlanChangeTiming.Now, ct);
            return;
        }

        await gateway.CancelScheduledChangeAsync(current.SubscriptionId, ct);
        try
        {
            await gateway.ChangePlanAsync(current.SubscriptionId, productId, PlanChangeTiming.Now, ct);
        }
        catch (HttpRequestException ex)
        {
            if (options.Value.FindPlanProduct(scheduledPlan, scheduledInterval) is { } scheduledProduct
                && (ProviderFailure.DidNothing(ex) || await StillOnAsync(current, productId)))
            {
                await RescheduleAsync(current, scheduledProduct);
            }

            throw;
        }
    }

    /// <summary>
    /// Whether the subscription has not moved to <paramref name="productId"/>. One that cannot be read is
    /// taken as moved: putting the downgrade back over an upgrade that went through would undo it.
    /// </summary>
    private async Task<bool> StillOnAsync(TenantSubscription current, string productId)
    {
        try
        {
            return await gateway.FindSubscriptionAsync(current.SubscriptionId, CancellationToken.None) is not { } read || read.ProductId != productId;
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "Upgrade of subscription {SubscriptionId} of tenant {TenantId} got no clear answer and the subscription could not be read back; its scheduled move to {Plan} {Interval} was not put back. Check it with the provider.",
                current.SubscriptionId, current.TenantId, current.ScheduledPlan, current.ScheduledInterval);
            return false;
        }
    }

    private async Task RescheduleAsync(TenantSubscription current, string scheduledProduct)
    {
        try
        {
            await gateway.ChangePlanAsync(current.SubscriptionId, scheduledProduct, PlanChangeTiming.AtPeriodEnd, CancellationToken.None);
            logger.LogWarning("Upgrade of subscription {SubscriptionId} of tenant {TenantId} failed; its scheduled move to {Plan} {Interval} was put back.",
                current.SubscriptionId, current.TenantId, current.ScheduledPlan, current.ScheduledInterval);
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "Upgrade of subscription {SubscriptionId} of tenant {TenantId} failed and its scheduled move to {Plan} {Interval} could not be put back; it renews on {Current}.",
                current.SubscriptionId, current.TenantId, current.ScheduledPlan, current.ScheduledInterval, current.PlanCode);
        }
    }

    public async Task<Result<BillingPortalResponse>> PortalAsync(int tenantId, CancellationToken ct)
    {
        if (!gateway.IsConfigured)
        {
            return NotConfigured;
        }

        if (await billing.FindCustomerAsync(tenantId, gateway.Name, ct) is not { } customer)
        {
            return Error.NotFound("BILLING_CUSTOMER_NOT_FOUND", "The tenant has not paid for anything yet, so it has no billing portal.");
        }

        // A customer another tenant pays as too would open that tenant's subscriptions, invoices and card;
        // and a portal of the tenant's own customer would not show its live subscription under a shared one.
        if (customer.Shared || customer.LiveShared)
        {
            logger.LogWarning("Tenant {TenantId} pays {Provider} as customer {CustomerId}, which another tenant pays as too; its portal is refused.", tenantId, gateway.Name, customer.CustomerId);
            return Error.Conflict("BILLING_CUSTOMER_SHARED", "The tenant pays as a customer another tenant pays as too, so its portal would show that tenant's billing. Contact support to separate them.");
        }

        try
        {
            return new BillingPortalResponse(await gateway.CreatePortalLinkAsync(customer.CustomerId, options.Value.ReturnUrl, ct));
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "{Provider} refused or could not open a portal for tenant {TenantId}.", gateway.Name, tenantId);
            return ProviderFailure.ToError(ex);
        }
    }

    public async Task<Result<Page<BillingInvoiceResponse>>> GetInvoicesAsync(int tenantId, PageRequest page, CancellationToken ct)
    {
        Result<InvoiceCursor> cursor = InvoiceCursor.Read(page.Cursor, clock.GetUtcNow());
        if (cursor.IsFailure)
        {
            return cursor.Error;
        }

        if (await billing.FindCustomerAsync(tenantId, gateway.Name, ct) is not { } customer)
        {
            return new Page<BillingInvoiceResponse> { Items = [] };
        }

        if (!gateway.IsConfigured)
        {
            return NotConfigured;
        }

        if (await plans.FindByIdAsync(tenantId, ct) is not { } tenant)
        {
            return TenantNotFound;
        }

        int take = Math.Min(page.LimitOr(InvoicePageSize), ProviderMaxPageSize);
        ProviderPaymentPage read;
        try
        {
            read = await gateway.ListCustomerPaymentsAsync(customer.CustomerId, cursor.Value.CreatedTo, cursor.Value.PageNumber, take, ct);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "{Provider} could not list the payments of tenant {TenantId}.", gateway.Name, tenantId);
            return ProviderFailure.ToError(ex);
        }

        var items = new List<BillingInvoiceResponse>();
        foreach (ProviderPaymentSummary p in read.Payments.Where(p => IsTenantsOwn(customer, tenant, p.TenantRef)))
        {
            bool pack = p.SubscriptionId is null;

            // A page holds few packs, and the pack is this tenant's only if the purchase recorded says so.
            decimal? credits = pack && await billing.FindCreditPurchaseAsync(gateway.Name, p.Id, ct) is { } purchase && purchase.TenantId == tenantId
                ? purchase.Credits
                : null;
            BillingInvoiceStatus status = ToInvoiceStatus(p.State);
            items.Add(new BillingInvoiceResponse(
                p.Id,
                p.CreatedAt,
                p.Amount,
                p.Currency,
                status,
                pack ? BillingInvoiceKind.CreditPack : BillingInvoiceKind.Subscription,
                HasInvoice(status),
                pack ? null : p.PeriodStart,
                pack ? null : p.PeriodEnd,
                credits));
        }

        return new Page<BillingInvoiceResponse>
        {
            Items = items,
            NextCursor = read.Full ? cursor.Value.Next() : null
        };
    }

    public async Task<Result<BillingInvoicePdf>> GetInvoicePdfAsync(int tenantId, string paymentId, CancellationToken ct)
    {
        if (!PaymentIdShape.IsMatch(paymentId) || await billing.FindCustomerAsync(tenantId, gateway.Name, ct) is not { } customer)
        {
            return InvoiceNotFound;
        }

        if (!gateway.IsConfigured)
        {
            return NotConfigured;
        }

        if (await plans.FindByIdAsync(tenantId, ct) is not { } tenant)
        {
            return TenantNotFound;
        }

        try
        {
            // The payment is read first, so a guessed id of another customer's payment serves nothing.
            if (await gateway.FindPaymentAsync(paymentId, ct) is not { Succeeded: true } payment
                || payment.CustomerId != customer.CustomerId
                || !IsTenantsOwn(customer, tenant, payment.TenantRef)
                || await gateway.FindInvoicePdfAsync(paymentId, ct) is not { } pdf)
            {
                return InvoiceNotFound;
            }

            return new BillingInvoicePdf($"wbskt-invoice-{payment.CreatedAt.UtcDateTime:yyyy-MM-dd}-{paymentId}.pdf", pdf);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "{Provider} could not serve the invoice of payment {PaymentId} for tenant {TenantId}.", gateway.Name, paymentId, tenantId);
            return ProviderFailure.ToError(ex);
        }
    }

    /// <summary>
    /// Whether a payment of the tenant's customer is the tenant's own. A customer another tenant pays as
    /// too (from a checkout before each tenant had its own) holds that tenant's payments as well, so
    /// there only those whose checkout named this tenant are.
    /// </summary>
    private static bool IsTenantsOwn(BillingCustomer customer, TenantPlan tenant, Guid? paymentTenantRef) =>
        !customer.Shared || paymentTenantRef == tenant.TenantRefId;

    private static BillingInvoiceStatus ToInvoiceStatus(ProviderPaymentState state) => state switch
    {
        ProviderPaymentState.Succeeded => BillingInvoiceStatus.Paid,
        ProviderPaymentState.Processing => BillingInvoiceStatus.Processing,
        ProviderPaymentState.Failed => BillingInvoiceStatus.Failed,
        ProviderPaymentState.Refunded => BillingInvoiceStatus.Refunded,
        ProviderPaymentState.PartiallyRefunded => BillingInvoiceStatus.PartiallyRefunded,
        ProviderPaymentState.Disputed => BillingInvoiceStatus.Disputed,
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, "A payment state with no invoice status.")
    };

    /// <summary>The provider issues an invoice for a payment once it has gone through, refunded or not.</summary>
    private static bool HasInvoice(BillingInvoiceStatus status) =>
        status is BillingInvoiceStatus.Paid or BillingInvoiceStatus.Refunded or BillingInvoiceStatus.PartiallyRefunded or BillingInvoiceStatus.Disputed;

    /// <summary>The product a checkout request asks for, if this deployment offers it and the tenant can buy it now.</summary>
    private async Task<Result<string>> ResolveProductAsync(int tenantId, BillingCheckoutRequest request, CancellationToken ct)
    {
        BillingOptions offers = options.Value;
        if ((request.Plan is null) == (request.CreditPack is null))
        {
            return Error.Validation("BILLING_CHECKOUT_INVALID", "Name either a 'plan' with its 'interval', or a 'creditPack'.");
        }

        if (request.CreditPack is { } pack)
        {
            return offers.FindOfferedCreditPack(pack) is { } offered
                ? offered.ProductId
                : Error.Validation("BILLING_OFFER_INVALID", $"Credit pack '{pack}' is not offered.");
        }

        if (request.Interval is not { } interval)
        {
            return Error.Validation("BILLING_CHECKOUT_INVALID", "A plan needs an 'interval': Monthly or Yearly.");
        }

        if (offers.FindOfferedPlanProduct(request.Plan!.Value, interval) is not { } productId)
        {
            return Error.Validation("BILLING_OFFER_INVALID", $"{request.Plan} billed {interval} is not offered.");
        }

        TenantSubscription? current = SubscriptionPlan.Deciding(await billing.GetSubscriptionsAsync(tenantId, ct));
        if (current is not null && SubscriptionPlan.IsBilling(current))
        {
            return Error.Conflict("BILLING_SUBSCRIPTION_ACTIVE", "The tenant already has a subscription. Change its plan with POST …/billing/plan, or cancel it in the billing portal.");
        }

        // Cancelled at the end of a period still paid for: a second subscription would bill for the same days.
        if (current is { Status: SubscriptionStatus.Active or SubscriptionStatus.PastDue or SubscriptionStatus.OnHold, CancelAtPeriodEnd: true })
        {
            return Error.Conflict(
                "BILLING_SUBSCRIPTION_ACTIVE",
                $"The tenant's subscription is paid for until {current.CurrentPeriodEnd:yyyy-MM-dd} and ends then. Revoke the cancellation in the billing portal and change its plan, or check out once it has ended.");
        }

        return productId;
    }
}
