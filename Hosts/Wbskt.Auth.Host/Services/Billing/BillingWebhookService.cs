using Wbskt.Auth.Host.Models;
using Wbskt.Auth.Host.Providers;
using Wbskt.Auth.Host.Telemetry;
using Wbskt.Infrastructure;

namespace Wbskt.Auth.Host.Services.Billing;

internal sealed class BillingWebhookService(
    IPaymentGateway gateway,
    ITenantBillingProvider billing,
    TenantBillingSync sync,
    AuthMetrics metrics,
    ILogger<BillingWebhookService> logger) : IBillingWebhookService
{
    public async Task<Result> ReceiveAsync(string provider, IReadOnlyDictionary<string, string> headers, string body, CancellationToken ct)
    {
        if (!string.Equals(provider, gateway.Name, StringComparison.OrdinalIgnoreCase) || !gateway.IsConfigured)
        {
            return Result.Failure(Error.NotFound("BILLING_PROVIDER_NOT_FOUND", "No payment provider by that name is set up."));
        }

        if (gateway.ReadWebhook(headers, body) is not { } webhook)
        {
            // A signature that does not hold up is counted apart from a request with none: a secret rotated on
            // one side only refuses every real delivery, and the provider gives up after about a day, while
            // a request with no signature at all is a scanner on a public URL.
            if (headers.ContainsKey("webhook-signature"))
            {
                metrics.RecordBillingWebhook("unknown", "signature_invalid");
                logger.LogWarning("Refused a {Provider} webhook whose signature does not hold up.", gateway.Name);
            }
            else
            {
                metrics.RecordBillingWebhook("unknown", "signature_missing");
            }

            return Result.Failure(Error.Unauthorized("BILLING_WEBHOOK_SIGNATURE_INVALID", "The webhook signature does not hold up."));
        }

        BillingWebhookDelivery delivery = await billing.RecordWebhookAsync(gateway.Name, webhook.EventId, webhook.Type, body, ct);
        if (delivery.ProcessedAt is not null)
        {
            return Result.Success();
        }

        // Kept for the record and counted apart, so the set-aside alert stays about payments.
        if (webhook.Informational)
        {
            metrics.RecordBillingWebhook(webhook.Type, "ignored");
            await billing.CompleteWebhookAsync(delivery.Id, processed: true, null, ct);
            return Result.Success();
        }

        BillingSyncResult result;
        try
        {
            result = webhook switch
            {
                { PaymentId: { } paymentId } => await sync.SyncPaymentAsync(paymentId, ct),
                { SubscriptionId: { } subscriptionId } => await sync.SyncSubscriptionAsync(subscriptionId, ct),
                _ => BillingSyncResult.SetAside($"A {webhook.Type} event names no subscription or payment.")
            };
        }
        // A timeout inside the sync is a failure like any other; only the request itself going away is not.
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Kept unprocessed with the reason, and failed back to the provider so it delivers the event again.
            metrics.RecordBillingWebhook(webhook.Type, "failed");
            await billing.CompleteWebhookAsync(delivery.Id, processed: false, $"{ex.GetType().Name}: {ex.Message}", CancellationToken.None);
            throw;
        }

        if (result.Reason is not null)
        {
            logger.LogWarning("Set aside {Provider} webhook {EventId} ({Type}): {Reason}", gateway.Name, webhook.EventId, webhook.Type, result.Reason);
        }

        metrics.RecordBillingWebhook(webhook.Type, result.Reason is null ? "done" : "set_aside");

        await billing.CompleteWebhookAsync(delivery.Id, processed: true, result.Reason, ct);
        return Result.Success();
    }
}
