using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using PokeQuad.Models;

namespace PokeQuad.Services;

/// <summary>Opens a validated checkout URL outside DRIFTR. Injected so tests never launch a browser.</summary>
public interface ICheckoutBrowserLauncher
{
    void Open(Uri checkoutUri);
}

public sealed class SystemCheckoutBrowserLauncher : ICheckoutBrowserLauncher
{
    public void Open(Uri checkoutUri)
    {
        // Defence in depth: never hand anything but a Stripe Checkout URL to the shell.
        Uri safe = PrepaidBillingPolicy.RequireStripeCheckoutUri(checkoutUri.AbsoluteUri);
        // With UseShellExecute, a null Process is normal when an already running
        // browser handles the URL; only an exception means the launch failed.
        using Process? _ = Process.Start(new ProcessStartInfo(safe.AbsoluteUri) { UseShellExecute = true });
    }
}

public enum PrepaidCheckoutOutcome
{
    CheckoutOpened,
    DifferentOfferPending,
    PendingNotResumable,
    AlreadyEntitled,
    NotAllowed,
    Unavailable,
    SignInRequired,
    BrowserLaunchFailed,
    Busy,
    Failed
}

public sealed record PrepaidCheckoutResult(
    PrepaidCheckoutOutcome Outcome,
    string? UserMessage = null,
    bool Resumed = false,
    string? PendingOffer = null);

public enum PrepaidVerificationOutcome
{
    EntitlementActive,
    PaymentPending,
    CheckoutExpired,
    PaymentFailed,
    Refunded,
    UnderReview,
    AccessNotActive,
    NoCheckout,
    SignInRequired,
    Busy,
    Failed
}

public sealed record PrepaidVerificationResult(
    PrepaidVerificationOutcome Outcome,
    LicensingSession? Session = null,
    string? UserMessage = null);

public sealed record PrepaidOfferCatalog(
    bool Available,
    IReadOnlyList<PrepaidOfferResponse> Offers,
    string? UserMessage = null,
    bool SignInRequired = false);

/// <summary>
/// UI-agnostic PIX prepaid purchase flow (FREE-only entry point). Guarantees:
/// - one operation at a time (repeated clicks return <see cref="PrepaidCheckoutOutcome.Busy"/>);
/// - an existing PENDING session is resumed before any new checkout is requested;
/// - a POST that races or follows a timed-out POST is resolved by resuming, never by a second POST;
/// - before any new checkout, current entitlement is re-validated; an active PRO entitlement stops the
///   purchase. A historical <c>PAID</c> status is never treated as current access or as a prohibition
///   (the backend keeps PAID after access ends and stacks prepaid periods); the backend decides eligibility;
/// - only validated Stripe Checkout URLs reach the browser;
/// - PRO is reported only when the backend license validation says so;
/// - failures (network, auth, malformed responses) are returned as results; only caller cancellation
///   (<see cref="OperationCanceledException"/>) propagates.
///
/// Lifecycle: the single-operation guard is per instance, so the UI must share ONE instance per
/// signed-in <see cref="LicenseCoordinator"/> (e.g. owned by the main window), not one per dialog.
/// Disposing while an operation is running is safe: the running operation completes normally and
/// later calls throw <see cref="ObjectDisposedException"/>.
/// </summary>
public sealed class PrepaidCheckoutFlow : IDisposable
{
    private const string CheckoutNotFound = "PIX_CHECKOUT_NOT_FOUND";
    private const string CheckoutOfferConflict = "PIX_CHECKOUT_OFFER_CONFLICT";
    private const string CheckoutPending = "PIX_CHECKOUT_PENDING";

    private static readonly HashSet<string> UnavailableCodes = new(StringComparer.Ordinal)
    {
        "PIX_PREPAID_DISABLED", "PIX_CHECKOUT_DISABLED", "PIX_CHECKOUT_PILOT_RESTRICTED",
        "PIX_PROVIDER_NOT_CONFIGURED", "PIX_PROVIDER_NOT_AVAILABLE", "BILLING_PROVIDER_NOT_CONFIGURED"
    };

    private static readonly HashSet<string> EntitledCodes = new(StringComparer.Ordinal)
    {
        "ACTIVE_ADMIN_GRANT_CHECKOUT_BLOCKED", "ACTIVE_SUBSCRIPTION_PIX_BLOCKED", "ACTIVE_PREPAID_ACCESS_CHECKOUT_BLOCKED"
    };

    private static readonly HashSet<string> NotAllowedCodes = new(StringComparer.Ordinal)
    {
        "PIX_CHECKOUT_NOT_ALLOWED", "PIX_PREPAID_HORIZON_EXCEEDED", "ACCOUNT_INACTIVE", "LICENSE_NOT_FOUND"
    };

    private const string UnavailableMessage = "PIX payment isn't available for this account right now.";
    private const string GenericFailureMessage = "DRIFTR couldn't start PIX checkout. Please try again.";
    private const string RefreshFailureMessage = "DRIFTR couldn't refresh your plan right now. Please try again.";

    private readonly LicenseCoordinator _coordinator;
    private readonly ICheckoutBrowserLauncher _browserLauncher;
    // Never disposed: no wait handle is ever requested, so SemaphoreSlim holds no
    // unmanaged resources, and leaving it alive lets in-flight operations release safely.
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile bool _disposed;

    public PrepaidCheckoutFlow(LicenseCoordinator coordinator, ICheckoutBrowserLauncher browserLauncher)
    {
        _coordinator = coordinator;
        _browserLauncher = browserLauncher;
    }

    public async Task<PrepaidOfferCatalog> LoadOffersAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        try
        {
            PrepaidCatalogResponse catalog = await _coordinator.GetPrepaidOffersAsync(cancellationToken);
            IReadOnlyList<PrepaidOfferResponse> offers = PrepaidBillingPolicy.SelectDisplayableOffers(catalog);
            return offers.Count == 0
                ? new PrepaidOfferCatalog(false, [], UnavailableMessage)
                : new PrepaidOfferCatalog(true, offers);
        }
        catch (LicensingException exception) when (IsSignInRequired(exception))
        {
            return new PrepaidOfferCatalog(false, [], exception.UserMessage, SignInRequired: true);
        }
        catch (LicensingException exception)
        {
            return new PrepaidOfferCatalog(false, [], exception.Kind == LicensingErrorKind.Network
                ? exception.UserMessage
                : UnavailableMessage);
        }
        catch (Exception exception) when (IsMalformedResponse(exception))
        {
            return new PrepaidOfferCatalog(false, [], UnavailableMessage);
        }
    }

    public async Task<PrepaidCheckoutResult> StartCheckoutAsync(string offer, CancellationToken cancellationToken = default)
    {
        PrepaidBillingPolicy.RequireKnownOffer(offer);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!await _gate.WaitAsync(0, cancellationToken))
        {
            return new PrepaidCheckoutResult(PrepaidCheckoutOutcome.Busy);
        }

        try
        {
            // 1. Resume-first: ask the backend for the authoritative latest checkout.
            StateLookup lookup = await LookupStateAsync(offer, cancellationToken);
            if (lookup.Kind == LookupKind.Found)
            {
                Decision decision = Decide(lookup.State!, offer, out Uri? resumeUri);
                switch (decision)
                {
                    case Decision.Resume:
                        return Open(resumeUri!, resumed: true);
                    case Decision.PendingOtherOffer:
                        return DifferentOfferPending(lookup.State!.Offer);
                    case Decision.PendingNotResumable:
                        return PendingNotResumable();
                    case Decision.Unknown:
                        return new PrepaidCheckoutResult(PrepaidCheckoutOutcome.Failed, GenericFailureMessage);
                    case Decision.Create:
                        break;
                }
            }

            // 2. Before requesting a NEW session, re-validate current entitlement. Checkout
            //    statuses (including a historical PAID) say nothing about access right now, and
            //    the backend allows stacking prepaid periods, so an active PRO entitlement must
            //    stop this FREE-only entry point. A FREE result does not prove anything expired;
            //    it only means the backend gets to decide eligibility on POST.
            LicensingSession current = await _coordinator.RefreshEntitlementAsync(cancellationToken);
            if (EntitlementPolicy.NormalizeMaxSessions(current.License.MaxSessions) >= 4)
            {
                return new PrepaidCheckoutResult(
                    PrepaidCheckoutOutcome.AlreadyEntitled,
                    "Your account already has PRO access. Refresh your plan to continue.");
            }

            // 3. No reusable session and no active PRO: request one (the backend enforces eligibility).
            PrepaidCheckoutResponse created;
            try
            {
                created = await _coordinator.CreatePrepaidCheckoutAsync(offer, cancellationToken);
            }
            catch (LicensingException exception) when (exception.Code == CheckoutPending)
            {
                // Another attempt (or an earlier request that timed out client-side)
                // already owns the session: resume it, never request a second one.
                StateLookup again = await LookupStateAsync(offer, cancellationToken);
                if (again.Kind == LookupKind.Found)
                {
                    Decision retry = Decide(again.State!, offer, out Uri? retryUri);
                    if (retry == Decision.Resume) return Open(retryUri!, resumed: true);
                    if (retry == Decision.PendingOtherOffer) return DifferentOfferPending(again.State!.Offer);
                }

                return PendingNotResumable();
            }

            if (!string.Equals(created.Provider, "stripe", StringComparison.Ordinal) ||
                !string.Equals(created.Offer, offer, StringComparison.Ordinal))
            {
                return new PrepaidCheckoutResult(PrepaidCheckoutOutcome.Failed, GenericFailureMessage);
            }

            Uri checkoutUri;
            try
            {
                checkoutUri = PrepaidBillingPolicy.RequireStripeCheckoutUri(created.CheckoutUrl);
            }
            catch (LicensingException exception)
            {
                return new PrepaidCheckoutResult(PrepaidCheckoutOutcome.Failed, exception.UserMessage);
            }

            return Open(checkoutUri, resumed: false);
        }
        catch (LicensingException exception)
        {
            return MapCheckoutFailure(exception);
        }
        catch (Exception exception) when (IsMalformedResponse(exception))
        {
            // A malformed body can follow a POST the server accepted; a retry resumes it.
            return new PrepaidCheckoutResult(PrepaidCheckoutOutcome.Failed, GenericFailureMessage);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Asks the backend whether PRO is active. A browser redirect or a PAID
    /// checkout status alone is never treated as confirmation.
    /// </summary>
    public async Task<PrepaidVerificationResult> VerifyEntitlementAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!await _gate.WaitAsync(0, cancellationToken))
        {
            return new PrepaidVerificationResult(PrepaidVerificationOutcome.Busy);
        }

        try
        {
            LicensingSession session = await _coordinator.RefreshEntitlementAsync(cancellationToken);
            if (EntitlementPolicy.NormalizeMaxSessions(session.License.MaxSessions) >= 4)
            {
                return new PrepaidVerificationResult(PrepaidVerificationOutcome.EntitlementActive, session);
            }

            PrepaidCheckoutStateResponse state;
            try
            {
                state = await _coordinator.GetPrepaidCheckoutStateAsync(null, cancellationToken);
            }
            catch (LicensingException exception) when (exception.Code == CheckoutNotFound)
            {
                return new PrepaidVerificationResult(PrepaidVerificationOutcome.NoCheckout, session,
                    "No PIX checkout was found for this account.");
            }
            catch (Exception exception) when (
                (exception is LicensingException licensing && !IsSignInRequired(licensing)) ||
                IsMalformedResponse(exception))
            {
                // The entitlement itself is known (FREE); only the checkout detail is unavailable.
                return new PrepaidVerificationResult(PrepaidVerificationOutcome.PaymentPending, session,
                    "Payment hasn't been confirmed yet. Please check again in a moment.");
            }

            return state.Status switch
            {
                // The license says FREE, so this purchase is not providing access now. PAID is
                // kept after access ends and a stacked period may also start later, so the
                // message must not claim either "pending" or "expired".
                PrepaidBillingPolicy.StatusPaid => new PrepaidVerificationResult(
                    PrepaidVerificationOutcome.AccessNotActive, session,
                    "Your last PIX payment isn't providing PRO access right now. You can buy a new prepaid period."),
                PrepaidBillingPolicy.StatusAccessExpired => new PrepaidVerificationResult(
                    PrepaidVerificationOutcome.AccessNotActive, session,
                    "Your prepaid PRO access has ended. You can buy a new prepaid period."),
                PrepaidBillingPolicy.StatusExpired => new PrepaidVerificationResult(
                    PrepaidVerificationOutcome.CheckoutExpired, session,
                    "This PIX checkout expired before payment. You can start a new one."),
                PrepaidBillingPolicy.StatusFailed => new PrepaidVerificationResult(
                    PrepaidVerificationOutcome.PaymentFailed, session,
                    "The PIX payment was not completed. You can start a new checkout."),
                PrepaidBillingPolicy.StatusRefunded or PrepaidBillingPolicy.StatusPartiallyRefunded =>
                    new PrepaidVerificationResult(PrepaidVerificationOutcome.Refunded, session,
                        "This PIX purchase was refunded."),
                PrepaidBillingPolicy.StatusDisputed => new PrepaidVerificationResult(
                    PrepaidVerificationOutcome.UnderReview, session,
                    "This PIX purchase is under review."),
                _ => new PrepaidVerificationResult(PrepaidVerificationOutcome.PaymentPending, session,
                    "Payment hasn't been confirmed yet. Please check again in a moment.")
            };
        }
        catch (LicensingException exception) when (IsSignInRequired(exception))
        {
            return new PrepaidVerificationResult(PrepaidVerificationOutcome.SignInRequired, null, exception.UserMessage);
        }
        catch (LicensingException exception)
        {
            return new PrepaidVerificationResult(PrepaidVerificationOutcome.Failed, null,
                HasActionableMessage(exception) ? exception.UserMessage : RefreshFailureMessage);
        }
        catch (Exception exception) when (IsMalformedResponse(exception))
        {
            return new PrepaidVerificationResult(PrepaidVerificationOutcome.Failed, null, RefreshFailureMessage);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static bool IsSignInRequired(LicensingException exception) =>
        exception.Kind is LicensingErrorKind.SessionExpired or LicensingErrorKind.Authentication;

    // Messages from these kinds are DRIFTR's own user-facing text (not backend internals).
    private static bool HasActionableMessage(LicensingException exception) =>
        exception.Kind is LicensingErrorKind.Network or LicensingErrorKind.DeviceLimit;

    // Malformed or unexpected response bodies surface from System.Text.Json; they are
    // reported as failures. OperationCanceledException is deliberately not included.
    private static bool IsMalformedResponse(Exception exception) =>
        exception is JsonException or NotSupportedException;

    private enum LookupKind { NotFound, Found }

    private sealed record StateLookup(LookupKind Kind, PrepaidCheckoutStateResponse? State = null);

    private enum Decision { Create, Resume, PendingOtherOffer, PendingNotResumable, Unknown }

    private async Task<StateLookup> LookupStateAsync(string offer, CancellationToken cancellationToken)
    {
        try
        {
            return new StateLookup(LookupKind.Found,
                await _coordinator.GetPrepaidCheckoutStateAsync(offer, cancellationToken));
        }
        catch (LicensingException exception) when (exception.Code == CheckoutNotFound)
        {
            return new StateLookup(LookupKind.NotFound);
        }
        catch (LicensingException exception) when (exception.Code == CheckoutOfferConflict)
        {
            // The latest purchase is for another offer; its status decides whether it blocks.
            try
            {
                return new StateLookup(LookupKind.Found,
                    await _coordinator.GetPrepaidCheckoutStateAsync(null, cancellationToken));
            }
            catch (LicensingException inner) when (inner.Code == CheckoutNotFound)
            {
                return new StateLookup(LookupKind.NotFound);
            }
        }
    }

    private static Decision Decide(PrepaidCheckoutStateResponse state, string requestedOffer, out Uri? resumeUri)
    {
        resumeUri = null;
        if (!PrepaidBillingPolicy.IsKnownStatus(state.Status) || !PrepaidBillingPolicy.IsKnownOffer(state.Offer))
        {
            return Decision.Unknown; // fail closed on contract drift
        }

        bool sameOffer = string.Equals(state.Offer, requestedOffer, StringComparison.Ordinal);
        switch (state.Status)
        {
            case PrepaidBillingPolicy.StatusPending:
                if (!sameOffer) return Decision.PendingOtherOffer;
                if (!state.Resumable) return Decision.PendingNotResumable;
                try
                {
                    resumeUri = PrepaidBillingPolicy.RequireStripeCheckoutUri(state.CheckoutUrl);
                    return Decision.Resume;
                }
                catch (LicensingException)
                {
                    return Decision.PendingNotResumable;
                }
            case PrepaidBillingPolicy.StatusOpen:
                // OPEN = reserved without a Stripe session yet; the backend reuses it on POST.
                return sameOffer ? Decision.Create : Decision.PendingOtherOffer;
            default:
                // PAID, EXPIRED, FAILED, ACCESS_EXPIRED, REFUNDED, PARTIALLY_REFUNDED, DISPUTED:
                // no open session to resume. PAID is NOT a prohibition: the backend keeps PAID
                // after access ends. Create is still gated by a fresh entitlement check and by
                // the backend's own eligibility rules on POST.
                return Decision.Create;
        }
    }

    private PrepaidCheckoutResult Open(Uri checkoutUri, bool resumed)
    {
        try
        {
            _browserLauncher.Open(checkoutUri);
            return new PrepaidCheckoutResult(PrepaidCheckoutOutcome.CheckoutOpened, Resumed: resumed);
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or LicensingException)
        {
            return new PrepaidCheckoutResult(
                PrepaidCheckoutOutcome.BrowserLaunchFailed,
                "DRIFTR couldn't open your browser. Check your default browser settings and try again.",
                Resumed: resumed);
        }
    }

    private static PrepaidCheckoutResult DifferentOfferPending(string pendingOffer) => new(
        PrepaidCheckoutOutcome.DifferentOfferPending,
        "Another PIX checkout is already in progress for this account.",
        PendingOffer: pendingOffer);

    private static PrepaidCheckoutResult PendingNotResumable() => new(
        PrepaidCheckoutOutcome.PendingNotResumable,
        "A PIX checkout is already in progress but can't be reopened right now. Please try again in a few minutes.");

    private static PrepaidCheckoutResult MapCheckoutFailure(LicensingException exception)
    {
        if (exception.Kind is LicensingErrorKind.SessionExpired or LicensingErrorKind.Authentication)
            return new PrepaidCheckoutResult(PrepaidCheckoutOutcome.SignInRequired, exception.UserMessage);
        if (exception.Code is { } code)
        {
            if (UnavailableCodes.Contains(code))
                return new PrepaidCheckoutResult(PrepaidCheckoutOutcome.Unavailable, UnavailableMessage);
            if (EntitledCodes.Contains(code))
                return new PrepaidCheckoutResult(PrepaidCheckoutOutcome.AlreadyEntitled,
                    "Your account already has PRO access. Refresh your plan to continue.");
            if (NotAllowedCodes.Contains(code))
                return new PrepaidCheckoutResult(PrepaidCheckoutOutcome.NotAllowed,
                    "PIX payment isn't available for this account.");
        }

        return new PrepaidCheckoutResult(
            PrepaidCheckoutOutcome.Failed,
            HasActionableMessage(exception) ? exception.UserMessage : GenericFailureMessage);
    }

    /// <summary>
    /// Marks the flow as disposed. Does not dispose the guard semaphore, so an operation
    /// still running completes and releases normally; new calls throw ObjectDisposedException.
    /// </summary>
    public void Dispose() => _disposed = true;
}
