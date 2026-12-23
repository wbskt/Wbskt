using Wbskt.Auth.Host.Models;
using Wbskt.Auth.Models;
using Wbskt.Infrastructure;
using Wbskt.Models;

namespace Wbskt.Auth.Host.Services.Billing;

/// <summary>A tenant's subscription and purchases: what it is on, what it can buy, and the provider's pages to pay or manage it.</summary>
public interface ITenantBillingService
{
    Task<Result<TenantBillingResponse>> GetAsync(int tenantId, CancellationToken ct);

    /// <summary>Starts the provider's checkout for a plan or a credit pack, for the signed-in <paramref name="userId"/> to pay.</summary>
    Task<Result<BillingCheckoutResponse>> CheckoutAsync(int tenantId, int userId, BillingCheckoutRequest request, CancellationToken ct);

    /// <summary>
    /// Moves the tenant's subscription to another plan or interval: an upgrade at once, with the
    /// difference charged now; a downgrade at the end of the period paid for. Answers the billing read.
    /// </summary>
    Task<Result<TenantBillingResponse>> ChangePlanAsync(int tenantId, ChangePlanRequest request, CancellationToken ct);

    /// <summary>The provider's customer portal, once the tenant has paid for something.</summary>
    Task<Result<BillingPortalResponse>> PortalAsync(int tenantId, CancellationToken ct);

    /// <summary>
    /// The payments the tenant made to the provider, newest first, a page at a time by the provider's own
    /// page numbers. Empty for a tenant that never paid.
    /// </summary>
    Task<Result<Page<BillingInvoiceResponse>>> GetInvoicesAsync(int tenantId, PageRequest page, CancellationToken ct);

    /// <summary>
    /// The PDF of the invoice for <paramref name="paymentId"/>, once it is checked to be one of the tenant's
    /// own payments. Another tenant's payment is <c>BILLING_INVOICE_NOT_FOUND</c>, as an unknown one is.
    /// </summary>
    Task<Result<BillingInvoicePdf>> GetInvoicePdfAsync(int tenantId, string paymentId, CancellationToken ct);

    /// <summary>
    /// Every credit pack bought, or those still to expire after <paramref name="expiresAfter"/>, a page at a
    /// time by id, for the main database's reconcile of its grants.
    /// </summary>
    Task<Result<Page<CreditPurchaseResponse>>> GetCreditPurchasesAsync(PageRequest page, DateTimeOffset? expiresAfter, CancellationToken ct);
}

/// <summary>Receives a payment provider's webhooks.</summary>
public interface IBillingWebhookService
{
    /// <summary>
    /// Verifies, stores and acts on one delivery. A delivery already acted on is answered without acting
    /// again. A failure while acting on it propagates, so the provider delivers it again.
    /// </summary>
    Task<Result> ReceiveAsync(string provider, IReadOnlyDictionary<string, string> headers, string body, CancellationToken ct);
}
