using System.Text.Json.Serialization;

namespace Wbskt.Auth.Models;

/// <summary>
/// One payment the tenant made to the payment provider, as its invoice. <c>Amount</c> is what was charged,
/// tax included, in <c>Currency</c>'s main unit. <c>HasPdf</c> is true when the provider issued an invoice
/// for it, which <c>GET …/billing/invoices/{paymentId}/pdf</c> downloads; a failed or pending payment has none.
/// </summary>
/// <param name="PaymentId">The provider's id for the payment, which names its invoice.</param>
/// <param name="Kind">What it paid for: a plan's subscription (a first payment, a renewal or an upgrade's difference) or a credit pack.</param>
public sealed record BillingInvoiceResponse(
    string PaymentId,
    DateTimeOffset CreatedAt,
    decimal Amount,
    string Currency,
    BillingInvoiceStatus Status,
    BillingInvoiceKind Kind,
    bool HasPdf);

/// <summary>Where a payment stands with the provider.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BillingInvoiceStatus>))]
public enum BillingInvoiceStatus
{
    Paid,
    Processing,
    Failed,
    Refunded,
    PartiallyRefunded,

    /// <summary>A chargeback is open and not decided yet.</summary>
    Disputed
}

/// <summary>What a payment was for.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BillingInvoiceKind>))]
public enum BillingInvoiceKind
{
    Subscription,
    CreditPack
}
