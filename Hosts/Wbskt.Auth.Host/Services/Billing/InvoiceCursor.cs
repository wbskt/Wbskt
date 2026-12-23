using System.Globalization;
using Wbskt.Infrastructure;

namespace Wbskt.Auth.Host.Services.Billing;

/// <summary>
/// Where the invoice list goes on: the provider's page number, and the moment the first page was read.
/// Every later page asks for payments made at or before that moment, so a payment made while someone
/// pages does not push a row onto the next page and show it twice. Written as
/// <c>{pageNumber}.{unix milliseconds}</c>; callers treat it as opaque.
/// </summary>
internal readonly record struct InvoiceCursor(int PageNumber, DateTimeOffset CreatedTo)
{
    /// <summary>The page after this one, as the <c>nextCursor</c> to hand out.</summary>
    public string Next() =>
        string.Create(CultureInfo.InvariantCulture, $"{PageNumber + 1}.{CreatedTo.ToUnixTimeMilliseconds()}");

    /// <summary>The first page, read up to <paramref name="now"/>, for no cursor; else the one written.</summary>
    public static Result<InvoiceCursor> Read(string? cursor, DateTimeOffset now)
    {
        if (cursor is null)
        {
            return Result<InvoiceCursor>.Success(new InvoiceCursor(0, now));
        }

        string[] parts = cursor.Split('.');
        return parts.Length == 2
            && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int page)
            && page < int.MaxValue
            && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out long ms)
            && ms <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()
                ? Result<InvoiceCursor>.Success(new InvoiceCursor(page, DateTimeOffset.FromUnixTimeMilliseconds(ms)))
                : Result<InvoiceCursor>.Failure(PageRequest.CursorInvalid);
    }
}
