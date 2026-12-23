using System.Text.Json.Serialization;

namespace Wbskt.Management.Models;

/// <summary>
/// One of the account's top-ups: workflow credits on top of the plan's monthly allowance, spendable until
/// <c>ExpiresAt</c>. What a month spends past the allowance is drawn from the live top-ups, soonest to
/// expire first, so the <c>Remaining</c> of the <c>Active</c> ones adds up to the usage's <c>TopUp</c>.
/// </summary>
/// <param name="Kind">Whether the account bought it or Wbskt gave it.</param>
/// <param name="Credits">The credits it held when it was given.</param>
/// <param name="Remaining">
/// What is left of it to spend: <c>Credits</c> less what has been drawn. Zero once it is used up, expired or
/// refunded; kept while it is on hold, since releasing the hold gives it back.
/// </param>
/// <param name="Spent">
/// What runs have spent of it. With <c>Remaining</c> it shows what an expired or refunded top-up lost:
/// <c>Credits</c> less <c>Spent</c>.
/// </param>
/// <param name="GrantedAt">When it was bought or given.</param>
/// <param name="ExpiresAt">When what is left of it runs out.</param>
/// <param name="Status">Whether it can be spent now, and why not.</param>
public sealed record CreditTopUpResponse(
    CreditTopUpKind Kind,
    decimal Credits,
    decimal Remaining,
    decimal Spent,
    DateTimeOffset GrantedAt,
    DateTimeOffset ExpiresAt,
    CreditTopUpStatus Status);

/// <summary>Where a top-up came from.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CreditTopUpKind>))]
public enum CreditTopUpKind
{
    /// <summary>A credit pack the account paid for.</summary>
    Bought,

    /// <summary>Credits Wbskt gave the account.</summary>
    Given
}

/// <summary>
/// Whether a top-up's credits can be spent now. Where more than one fits, <c>Refunded</c> comes before
/// <c>UsedUp</c>, <c>UsedUp</c> before <c>Expired</c>, and <c>Expired</c> before <c>OnHold</c>.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<CreditTopUpStatus>))]
public enum CreditTopUpStatus
{
    /// <summary>It has credits left and they count towards new runs.</summary>
    Active,

    /// <summary>Every credit of it has been spent.</summary>
    UsedUp,

    /// <summary>It ran out with credits unspent.</summary>
    Expired,

    /// <summary>A chargeback on its payment is open: its credits do not count until the chargeback is settled.</summary>
    OnHold,

    /// <summary>Its payment was refunded: what was unspent is gone.</summary>
    Refunded
}
