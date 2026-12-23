namespace Wbskt.Auth.Host.Models;

/// <summary>An invoice's PDF as the provider issued it, with the file name it downloads as.</summary>
public sealed record BillingInvoicePdf(string FileName, byte[] Content);
