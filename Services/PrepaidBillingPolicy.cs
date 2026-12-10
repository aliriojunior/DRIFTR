using System.Globalization;
using PokeQuad.Models;

namespace PokeQuad.Services;

/// <summary>
/// Client-side guard rails for PIX prepaid checkout. The backend remains
/// authoritative for eligibility, pricing, checkout state and entitlement; this
/// class only rejects malformed or unsafe data before it reaches the UI or the
/// system browser.
/// </summary>
public static class PrepaidBillingPolicy
{
    public const string Pro30Days = "PRO_30_DAYS";
    public const string Pro365Days = "PRO_365_DAYS";

    // Public checkout states returned by GET /billing/prepaid-checkout (791c9da).
    public const string StatusOpen = "OPEN";
    public const string StatusPending = "PENDING";
    public const string StatusPaid = "PAID";
    public const string StatusFailed = "FAILED";
    public const string StatusExpired = "EXPIRED";
    public const string StatusAccessExpired = "ACCESS_EXPIRED";
    public const string StatusPartiallyRefunded = "PARTIALLY_REFUNDED";
    public const string StatusRefunded = "REFUNDED";
    public const string StatusDisputed = "DISPUTED";

    // The backend only accepts Stripe-hosted PIX sessions under this origin.
    public const string StripeCheckoutHost = "checkout.stripe.com";

    private static readonly HashSet<string> KnownStatuses = new(StringComparer.Ordinal)
    {
        StatusOpen, StatusPending, StatusPaid, StatusFailed, StatusExpired,
        StatusAccessExpired, StatusPartiallyRefunded, StatusRefunded, StatusDisputed
    };

    public static bool IsKnownOffer(string? offer) =>
        string.Equals(offer, Pro30Days, StringComparison.Ordinal) ||
        string.Equals(offer, Pro365Days, StringComparison.Ordinal);

    public static void RequireKnownOffer(string? offer)
    {
        if (!IsKnownOffer(offer))
        {
            throw new ArgumentOutOfRangeException(nameof(offer), "Unsupported DRIFTR prepaid offer.");
        }
    }

    public static bool IsKnownStatus(string? status) => status is not null && KnownStatuses.Contains(status);

    /// <summary>
    /// Keeps only well-formed offers from the backend catalog. Nothing is added
    /// or re-priced locally; an unavailable catalog yields an empty list.
    /// </summary>
    public static IReadOnlyList<PrepaidOfferResponse> SelectDisplayableOffers(PrepaidCatalogResponse? catalog)
    {
        if (catalog is null || !catalog.CheckoutAvailable || catalog.Offers is null)
        {
            return [];
        }

        return catalog.Offers
            .Where(IsWellFormedOffer)
            .GroupBy(offer => offer.Offer, StringComparer.Ordinal)
            .Select(group => group.First())
            .OrderBy(offer => offer.DurationDays)
            .ToArray();
    }

    public static bool IsWellFormedOffer(PrepaidOfferResponse? offer) =>
        offer is not null &&
        IsKnownOffer(offer.Offer) &&
        offer.AmountMinor > 0 &&
        offer.DurationDays > 0 &&
        offer.Currency is { Length: 3 } &&
        offer.Currency.All(char.IsAsciiLetter);

    /// <summary>
    /// Validates a backend-provided checkout URL before it is handed to the
    /// system browser: absolute HTTPS on the exact Stripe Checkout host, default
    /// port, no embedded credentials. The fragment Stripe uses is preserved.
    /// The host must already be the canonical ASCII name: Unicode forms that IDNA
    /// would map onto it (e.g. fullwidth letters) are rejected, so only the canonical
    /// URL is ever handed to the shell.
    /// </summary>
    public static Uri RequireStripeCheckoutUri(string? checkoutUrl)
    {
        if (!Uri.TryCreate(checkoutUrl, UriKind.Absolute, out Uri? uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal) ||
            !string.Equals(uri.Host, StripeCheckoutHost, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(uri.IdnHost, StripeCheckoutHost, StringComparison.OrdinalIgnoreCase) ||
            !uri.IsDefaultPort ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            uri.AbsolutePath.Length <= 1)
        {
            throw new LicensingException(
                LicensingErrorKind.Validation,
                "The secure PIX checkout link was unavailable. Please try again.");
        }

        return uri;
    }

    /// <summary>Formats a backend amount for display only (never used for pricing).</summary>
    public static string FormatPrice(long amountMinor, string currency)
    {
        decimal amount = amountMinor / 100m;
        string number = amountMinor % 100 == 0
            ? amount.ToString("0", CultureInfo.InvariantCulture)
            : amount.ToString("0.00", CultureInfo.InvariantCulture);
        return string.Equals(currency, "BRL", StringComparison.OrdinalIgnoreCase)
            ? $"R$ {number}"
            : $"{currency.ToUpperInvariant()} {number}";
    }

    public static string FormatDuration(int durationDays) =>
        durationDays == 1 ? "1 DAY" : $"{durationDays.ToString(CultureInfo.InvariantCulture)} DAYS";
}
