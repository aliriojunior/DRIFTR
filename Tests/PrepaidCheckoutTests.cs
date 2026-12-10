using System.ComponentModel;
using System.Net;
using System.Text;
using System.Text.Json;
using PokeQuad.Models;
using PokeQuad.Services;

/// <summary>
/// PIX prepaid client tests. All HTTP is mocked; no request leaves the process
/// and no browser is launched (a recording launcher replaces the system one).
/// Contracts mirror RyVexLicensing app/api/billing.py + app/schemas/billing.py @ 791c9da.
/// </summary>
static class PrepaidCheckoutTests
{
    const string StripeUrl = "https://checkout.stripe.com/c/pay/cs_test_synthetic#fidkdWxOYHwnPyd1blpxYHZxWjA0";
    const string ResumeUrl = "https://checkout.stripe.com/c/pay/cs_test_resume#frag";

    public static async Task RunAsync(string root)
    {
        await TestApiContractsAsync();
        TestCatalogFiltering();
        TestStripeUrlValidation();
        await TestCreateWhenNoCheckoutAsync(Path.Combine(root, "create"));
        await TestResumePendingWithoutPostAsync(Path.Combine(root, "resume"));
        await TestPendingNotResumableAsync(Path.Combine(root, "not-resumable"));
        await TestDifferentOfferPendingAsync(Path.Combine(root, "other-offer"));
        await TestConflictWithTerminalOtherOfferCreatesAsync(Path.Combine(root, "other-expired"));
        await TestExpiredAndRefundedCreateNewAsync(Path.Combine(root, "expired"));
        await TestPaidIsNotAProhibitionOrEntitlementAsync(Path.Combine(root, "paid"));
        await TestUnknownStatusFailsClosedAsync(Path.Combine(root, "unknown-status"));
        await TestPostRaceResumesInsteadOfSecondPostAsync(Path.Combine(root, "race"));
        await TestPostTimeoutThenRetryResumesAsync(Path.Combine(root, "timeout"));
        await TestPilotRestrictionAndDisabledAsync(Path.Combine(root, "pilot"));
        await TestEligibilityRejectionsAsync(Path.Combine(root, "eligibility"));
        await TestUntrustedCheckoutResponsesAsync(Path.Combine(root, "untrusted"));
        await TestBrowserLaunchFailureAsync(Path.Combine(root, "browser"));
        await TestNetworkFailureAsync(Path.Combine(root, "network"));
        await TestUnauthorizedRefreshAndSignInRequiredAsync(Path.Combine(root, "auth"));
        await TestRepeatedClicksAreSingleFlightAsync(Path.Combine(root, "single-flight"));
        await TestVerificationNeverTrustsCheckoutStatusAsync(Path.Combine(root, "verify"));
        TestSystemLauncherRefusesUnsafeUrls();
        await TestMalformedResponsesAsync(Path.Combine(root, "malformed"));
        await TestSessionExpiryIsConsistentAsync(Path.Combine(root, "expiry"));
        await TestCancellationDuringCreationAsync(Path.Combine(root, "cancel"));
        await TestDisposalDuringActiveOperationAsync(Path.Combine(root, "dispose"));
        await TestTwoFlowInstancesRelyOnBackendIdempotencyAsync(Path.Combine(root, "two-instances"));
        await TestDeviceLimitMessagingAsync(Path.Combine(root, "device-limit"));
        TestInternationalizedAndLookalikeUrls();
    }

    // ------------------------------------------------------------------ contracts

    static async Task TestApiContractsAsync()
    {
        var handler = new ScenarioHandler(request => Task.FromResult((request.Method, request.Path) switch
        {
            ("GET", "/billing/prepaid-offers") => Json(CatalogJson(true)),
            ("GET", "/billing/prepaid-checkout") => Json(StateJson("PENDING", "PRO_30_DAYS", true, StripeUrl)),
            ("POST", "/billing/prepaid-checkout") => Json(CheckoutJson("PRO_365_DAYS", StripeUrl)),
            _ => Json("{}")
        }));
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        using var api = new LicensingApiClient(http, TestEndpoints.LocalApi);

        PrepaidCatalogResponse catalog = await api.GetPrepaidOffersAsync("tok");
        Assert(catalog.CheckoutAvailable && catalog.Offers!.Count == 2 &&
               catalog.Offers[0] is { Offer: "PRO_30_DAYS", Plan: "PRO_MONTHLY", Currency: "BRL", AmountMinor: 990, DurationDays: 30 },
            "GET /billing/prepaid-offers parses checkout_available and typed offers.");

        PrepaidCheckoutStateResponse state = await api.GetPrepaidCheckoutStateAsync("tok", "PRO_30_DAYS");
        RequestSnapshot get = handler.Requests[^1];
        Assert(get.Method == "GET" && get.Path == "/billing/prepaid-checkout" && get.Query == "?offer=PRO_30_DAYS" &&
               get.Authorization == "Bearer tok" && get.Body is null,
            "GET /billing/prepaid-checkout sends the offer as a query parameter with bearer auth and no body.");
        Assert(state is { Status: "PENDING", Resumable: true, CheckoutUrl: StripeUrl, DurationDays: 30 },
            "Checkout state parses status, resumable and checkout_url.");

        _ = await api.GetPrepaidCheckoutStateAsync("tok", null);
        Assert(handler.Requests[^1].Query == string.Empty, "Latest-checkout lookup omits the offer query parameter.");

        PrepaidCheckoutResponse created = await api.CreatePrepaidCheckoutAsync("tok", "PRO_365_DAYS");
        RequestSnapshot post = handler.Requests[^1];
        using (JsonDocument body = JsonDocument.Parse(post.Body!))
        {
            Assert(post.Method == "POST" && post.Path == "/billing/prepaid-checkout" &&
                   body.RootElement.EnumerateObject().Select(p => p.Name).SequenceEqual(["offer"]) &&
                   body.RootElement.GetProperty("offer").GetString() == "PRO_365_DAYS",
                "POST /billing/prepaid-checkout sends only {\"offer\"} (backend forbids extra fields; no client prices).");
        }
        Assert(created is { Provider: "stripe", Offer: "PRO_365_DAYS", Plan: "PRO_ANNUAL", AmountMinor: 9900, DurationDays: 365 },
            "Prepaid checkout response parses into the typed model.");

        int before = handler.Requests.Count;
        bool rejected = false;
        try { await api.CreatePrepaidCheckoutAsync("tok", "PRO_LIFETIME"); }
        catch (ArgumentOutOfRangeException) { rejected = true; }
        Assert(rejected && handler.Requests.Count == before, "Unknown offers are rejected locally without any HTTP request.");
    }

    static void TestCatalogFiltering()
    {
        Assert(PrepaidBillingPolicy.SelectDisplayableOffers(new PrepaidCatalogResponse(false, [Offer("PRO_30_DAYS", 990, 30)])).Count == 0,
            "An unavailable catalog shows no offers even if offers are present.");
        Assert(PrepaidBillingPolicy.SelectDisplayableOffers(new PrepaidCatalogResponse(true, null)).Count == 0,
            "A null offer list is treated as unavailable.");
        IReadOnlyList<PrepaidOfferResponse> shown = PrepaidBillingPolicy.SelectDisplayableOffers(new PrepaidCatalogResponse(true,
        [
            Offer("PRO_365_DAYS", 12345, 365),
            Offer("PRO_30_DAYS", 1290, 30),
            Offer("PRO_LIFETIME", 100, 9999),
            Offer("PRO_30_DAYS", 0, 30),
            new PrepaidOfferResponse("PRO_30_DAYS", "PRO_MONTHLY", "R$", 990, 30),
        ]));
        Assert(shown.Count == 2 && shown[0].Offer == "PRO_30_DAYS" && shown[0].AmountMinor == 1290 && shown[1].AmountMinor == 12345,
            "Malformed/unknown offers are dropped; backend prices are kept as-is and ordered by duration.");
        Assert(PrepaidBillingPolicy.FormatPrice(1290, "BRL") == "R$ 12.90" && PrepaidBillingPolicy.FormatPrice(9900, "brl") == "R$ 99" &&
               PrepaidBillingPolicy.FormatDuration(30) == "30 DAYS",
            "Display price and duration are derived only from backend values.");
    }

    static void TestStripeUrlValidation()
    {
        Uri ok = PrepaidBillingPolicy.RequireStripeCheckoutUri(StripeUrl);
        Assert(ok.AbsoluteUri == StripeUrl, "A Stripe Checkout URL is accepted with its fragment preserved.");
        string[] bad =
        [
            "", "not-a-url", "http://checkout.stripe.com/c/pay/x", "https://checkout.stripe.com.evil.example/c/pay/x",
            "https://evil.example/https://checkout.stripe.com/c/pay/x", "https://user:pw@checkout.stripe.com/c/pay/x",
            "https://checkout.stripe.com:8443/c/pay/x", "https://checkout.stripe.com/", "javascript:alert(1)",
            "file:///C:/Windows/System32/calc.exe", "https://billing.invalid/driftr/checkout?x=1"
        ];
        foreach (string url in bad)
        {
            bool rejected = false;
            try { PrepaidBillingPolicy.RequireStripeCheckoutUri(url); }
            catch (LicensingException) { rejected = true; }
            Assert(rejected, $"Unsafe checkout URL rejected: {url}");
        }
        bool nullRejected = false;
        try { PrepaidBillingPolicy.RequireStripeCheckoutUri(null); }
        catch (LicensingException) { nullRejected = true; }
        Assert(nullRejected, "A missing checkout URL is rejected.");
    }

    // ---------------------------------------------------------------- flow: start

    static async Task TestCreateWhenNoCheckoutAsync(string path)
    {
        await using var env = await FlowEnv.CreateAsync(path, r => (r.Method, r.Path) switch
        {
            ("GET", "/billing/prepaid-checkout") => Error(HttpStatusCode.NotFound, "PIX_CHECKOUT_NOT_FOUND"),
            ("POST", "/billing/prepaid-checkout") => Json(CheckoutJson("PRO_30_DAYS", StripeUrl)),
            _ => null
        });
        PrepaidCheckoutResult result = await env.Flow.StartCheckoutAsync("PRO_30_DAYS");
        Assert(result is { Outcome: PrepaidCheckoutOutcome.CheckoutOpened, Resumed: false } &&
               env.Launcher.Opened.Single().AbsoluteUri == StripeUrl && env.Posts == 1 &&
               env.Handler.Requests.Single(r => r.Method == "POST" && r.Path == "/billing/prepaid-checkout")
                   .Body!.Contains("\"PRO_30_DAYS\""),
            "No existing checkout: exactly one POST, then the validated Stripe URL opens.");
        Assert(env.Handler.Count("/license/validate") == env.ValidationsAtStart + 1 &&
               IndexOf(env, "POST", "/license/validate") < IndexOf(env, "POST", "/billing/prepaid-checkout"),
            "Entitlement is re-validated exactly once, before the checkout POST.");
    }

    static async Task TestResumePendingWithoutPostAsync(string path)
    {
        await using var env = await FlowEnv.CreateAsync(path, r => (r.Method, r.Path) switch
        {
            ("GET", "/billing/prepaid-checkout") => Json(StateJson("PENDING", "PRO_30_DAYS", true, ResumeUrl)),
            _ => null
        });
        PrepaidCheckoutResult result = await env.Flow.StartCheckoutAsync("PRO_30_DAYS");
        Assert(result is { Outcome: PrepaidCheckoutOutcome.CheckoutOpened, Resumed: true } && env.Posts == 0 &&
               env.Launcher.Opened.Single().AbsoluteUri == ResumeUrl,
            "A resumable PENDING checkout is reopened without creating a new session.");
    }

    static async Task TestPendingNotResumableAsync(string path)
    {
        await using var env = await FlowEnv.CreateAsync(path, r => (r.Method, r.Path) switch
        {
            ("GET", "/billing/prepaid-checkout") => Json(StateJson("PENDING", "PRO_30_DAYS", false, null)),
            _ => null
        });
        PrepaidCheckoutResult result = await env.Flow.StartCheckoutAsync("PRO_30_DAYS");
        Assert(result.Outcome == PrepaidCheckoutOutcome.PendingNotResumable && env.Posts == 0 && env.Launcher.Opened.Count == 0,
            "A non-resumable PENDING checkout neither opens a browser nor creates a duplicate.");

        await using var env2 = await FlowEnv.CreateAsync(path + "-badurl", r => (r.Method, r.Path) switch
        {
            ("GET", "/billing/prepaid-checkout") => Json(StateJson("PENDING", "PRO_30_DAYS", true, "https://evil.example/pay")),
            _ => null
        });
        PrepaidCheckoutResult bad = await env2.Flow.StartCheckoutAsync("PRO_30_DAYS");
        Assert(bad.Outcome == PrepaidCheckoutOutcome.PendingNotResumable && env2.Posts == 0 && env2.Launcher.Opened.Count == 0,
            "A PENDING resume URL outside Stripe Checkout is never opened.");
    }

    static async Task TestDifferentOfferPendingAsync(string path)
    {
        await using var env = await FlowEnv.CreateAsync(path, r => (r.Method, r.Path) switch
        {
            ("GET", "/billing/prepaid-checkout") when r.Query.Length > 0 => Error(HttpStatusCode.Conflict, "PIX_CHECKOUT_OFFER_CONFLICT"),
            ("GET", "/billing/prepaid-checkout") => Json(StateJson("PENDING", "PRO_365_DAYS", true, ResumeUrl)),
            _ => null
        });
        PrepaidCheckoutResult result = await env.Flow.StartCheckoutAsync("PRO_30_DAYS");
        Assert(result is { Outcome: PrepaidCheckoutOutcome.DifferentOfferPending, PendingOffer: "PRO_365_DAYS" } &&
               env.Posts == 0 && env.Launcher.Opened.Count == 0,
            "A pending checkout for another offer is reported, not silently replaced or opened.");
    }

    static async Task TestConflictWithTerminalOtherOfferCreatesAsync(string path)
    {
        await using var env = await FlowEnv.CreateAsync(path, r => (r.Method, r.Path) switch
        {
            ("GET", "/billing/prepaid-checkout") when r.Query.Length > 0 => Error(HttpStatusCode.Conflict, "PIX_CHECKOUT_OFFER_CONFLICT"),
            ("GET", "/billing/prepaid-checkout") => Json(StateJson("EXPIRED", "PRO_365_DAYS", false, null)),
            ("POST", "/billing/prepaid-checkout") => Json(CheckoutJson("PRO_30_DAYS", StripeUrl)),
            _ => null
        });
        PrepaidCheckoutResult result = await env.Flow.StartCheckoutAsync("PRO_30_DAYS");
        Assert(result.Outcome == PrepaidCheckoutOutcome.CheckoutOpened && env.Posts == 1,
            "An expired checkout for another offer does not block a new purchase (backend still decides).");
    }

    static async Task TestExpiredAndRefundedCreateNewAsync(string path)
    {
        foreach (string status in new[] { "EXPIRED", "FAILED", "REFUNDED", "ACCESS_EXPIRED", "OPEN" })
        {
            await using var env = await FlowEnv.CreateAsync(path + status, r => (r.Method, r.Path) switch
            {
                ("GET", "/billing/prepaid-checkout") => Json(StateJson(status, "PRO_30_DAYS", false, null)),
                ("POST", "/billing/prepaid-checkout") => Json(CheckoutJson("PRO_30_DAYS", StripeUrl)),
                _ => null
            });
            PrepaidCheckoutResult result = await env.Flow.StartCheckoutAsync("PRO_30_DAYS");
            Assert(result is { Outcome: PrepaidCheckoutOutcome.CheckoutOpened, Resumed: false } && env.Posts == 1,
                $"Latest checkout {status}: one new checkout is requested.");
        }
    }

    // H1 regression: the backend keeps PAID after prepaid access ends (no PAID -> ACCESS_EXPIRED
    // transition at 791c9da), and a refund can leave a later PAID period starting in the future.
    // PAID is therefore neither a prohibition nor proof of access; the license decides.
    static async Task TestPaidIsNotAProhibitionOrEntitlementAsync(string path)
    {
        // 1. PAID + FREE, same offer -> fresh entitlement check, then the backend decides via POST.
        await using (var env = await FlowEnv.CreateAsync(path + "same", r => (r.Method, r.Path) switch
        {
            ("GET", "/billing/prepaid-checkout") => Json(StateJson("PAID", "PRO_30_DAYS", false, null)),
            ("POST", "/billing/prepaid-checkout") => Json(CheckoutJson("PRO_30_DAYS", StripeUrl)),
            _ => null
        }))
        {
            PrepaidCheckoutResult result = await env.Flow.StartCheckoutAsync("PRO_30_DAYS");
            Assert(result is { Outcome: PrepaidCheckoutOutcome.CheckoutOpened, Resumed: false } && env.Posts == 1 &&
                   env.Handler.Count("/license/validate") == env.ValidationsAtStart + 1,
                "PAID + FREE (same offer): entitlement re-validated, then one checkout is requested.");
        }

        // 2. PAID + FREE, different offer (GET ?offer= conflicts, latest is PAID for the other offer).
        await using (var env = await FlowEnv.CreateAsync(path + "other", r => (r.Method, r.Path) switch
        {
            ("GET", "/billing/prepaid-checkout") when r.Query.Length > 0 => Error(HttpStatusCode.Conflict, "PIX_CHECKOUT_OFFER_CONFLICT"),
            ("GET", "/billing/prepaid-checkout") => Json(StateJson("PAID", "PRO_365_DAYS", false, null)),
            ("POST", "/billing/prepaid-checkout") => Json(CheckoutJson("PRO_30_DAYS", StripeUrl)),
            _ => null
        }))
        {
            PrepaidCheckoutResult result = await env.Flow.StartCheckoutAsync("PRO_30_DAYS");
            Assert(result.Outcome == PrepaidCheckoutOutcome.CheckoutOpened && env.Posts == 1,
                "PAID + FREE (different offer): not blocked; the backend decides on POST.");
        }

        // 2b. Backend rejection after PAID + FREE is respected (client does not override eligibility).
        await using (var env = await FlowEnv.CreateAsync(path + "horizon", r => (r.Method, r.Path) switch
        {
            ("GET", "/billing/prepaid-checkout") => Json(StateJson("PAID", "PRO_365_DAYS", false, null)),
            ("POST", "/billing/prepaid-checkout") => Error(HttpStatusCode.Conflict, "PIX_PREPAID_HORIZON_EXCEEDED"),
            _ => null
        }))
        {
            PrepaidCheckoutResult result = await env.Flow.StartCheckoutAsync("PRO_365_DAYS");
            Assert(result.Outcome == PrepaidCheckoutOutcome.NotAllowed && env.Launcher.Opened.Count == 0,
                "PAID + FREE: a backend eligibility rejection is surfaced, never bypassed.");
        }

        // 3. PAID + active PRO -> no new checkout from the FREE-only entry point.
        await using (var env = await FlowEnv.CreateAsync(path + "pro", r => (r.Method, r.Path) switch
        {
            ("GET", "/billing/prepaid-checkout") => Json(StateJson("PAID", "PRO_30_DAYS", false, null)),
            ("POST", "/license/validate") => Json(ValidateJson(4)),
            ("POST", "/billing/prepaid-checkout") => Json(CheckoutJson("PRO_30_DAYS", StripeUrl)),
            _ => null
        }))
        {
            PrepaidCheckoutResult result = await env.Flow.StartCheckoutAsync("PRO_30_DAYS");
            Assert(result.Outcome == PrepaidCheckoutOutcome.AlreadyEntitled && env.Posts == 0 && env.Launcher.Opened.Count == 0,
                "PAID + active PRO: no checkout is requested and no browser opens.");
        }

        // 3b. Stacking guard: latest checkout EXPIRED but PRO active from another purchase/source.
        await using (var env = await FlowEnv.CreateAsync(path + "stack", r => (r.Method, r.Path) switch
        {
            ("GET", "/billing/prepaid-checkout") => Json(StateJson("EXPIRED", "PRO_30_DAYS", false, null)),
            ("POST", "/license/validate") => Json(ValidateJson(4)),
            _ => null
        }))
        {
            PrepaidCheckoutResult result = await env.Flow.StartCheckoutAsync("PRO_30_DAYS");
            Assert(result.Outcome == PrepaidCheckoutOutcome.AlreadyEntitled && env.Posts == 0,
                "Any create path re-checks entitlement: active PRO from another source blocks a stacked purchase here.");
        }

        // 3c. Entitlement cannot be confirmed (network) -> never POST.
        await using (var env = await FlowEnv.CreateAsync(path + "offline", r => (r.Method, r.Path) switch
        {
            ("GET", "/billing/prepaid-checkout") => Json(StateJson("PAID", "PRO_30_DAYS", false, null)),
            ("POST", "/license/validate") => throw new HttpRequestException("offline"),
            _ => null
        }))
        {
            PrepaidCheckoutResult result = await env.Flow.StartCheckoutAsync("PRO_30_DAYS");
            Assert(result.Outcome == PrepaidCheckoutOutcome.Failed && env.Posts == 0 &&
                   result.UserMessage!.Contains("connect", StringComparison.Ordinal),
                "If current entitlement cannot be validated, no checkout is requested.");
        }

        // 4. Verification messaging for PAID + FREE and ACCESS_EXPIRED + FREE.
        await using (var env = await FlowEnv.CreateAsync(path + "verify", r => (r.Method, r.Path) switch
        {
            ("GET", "/billing/prepaid-checkout") => Json(StateJson("PAID", "PRO_30_DAYS", false, null)),
            _ => null
        }))
        {
            PrepaidVerificationResult result = await env.Flow.VerifyEntitlementAsync();
            Assert(result.Outcome == PrepaidVerificationOutcome.AccessNotActive &&
                   result.Session!.License.MaxSessions == 1 &&
                   !result.UserMessage!.Contains("hasn't been confirmed", StringComparison.Ordinal) &&
                   !result.UserMessage.Contains("expired", StringComparison.OrdinalIgnoreCase) &&
                   !result.UserMessage.Contains("active", StringComparison.OrdinalIgnoreCase),
                "PAID + FREE verification says access is not active now, without claiming pending, expired or PRO.");
        }

        await using (var env = await FlowEnv.CreateAsync(path + "verify-ended", r => (r.Method, r.Path) switch
        {
            ("GET", "/billing/prepaid-checkout") => Json(StateJson("ACCESS_EXPIRED", "PRO_30_DAYS", false, null)),
            _ => null
        }))
        {
            PrepaidVerificationResult result = await env.Flow.VerifyEntitlementAsync();
            Assert(result.Outcome == PrepaidVerificationOutcome.AccessNotActive &&
                   result.UserMessage!.Contains("ended", StringComparison.Ordinal),
                "ACCESS_EXPIRED + FREE verification reports that prepaid access ended.");
        }
    }

    static async Task TestUnknownStatusFailsClosedAsync(string path)
    {
        await using var env = await FlowEnv.CreateAsync(path, r => (r.Method, r.Path) switch
        {
            ("GET", "/billing/prepaid-checkout") => Json(StateJson("SOMETHING_NEW", "PRO_30_DAYS", true, ResumeUrl)),
            _ => null
        });
        PrepaidCheckoutResult result = await env.Flow.StartCheckoutAsync("PRO_30_DAYS");
        Assert(result.Outcome == PrepaidCheckoutOutcome.Failed && env.Posts == 0 && env.Launcher.Opened.Count == 0,
            "An unrecognized backend status fails closed (no POST, no browser).");
    }

    static async Task TestPostRaceResumesInsteadOfSecondPostAsync(string path)
    {
        int stateCalls = 0;
        await using var env = await FlowEnv.CreateAsync(path, r => (r.Method, r.Path) switch
        {
            ("GET", "/billing/prepaid-checkout") => Interlocked.Increment(ref stateCalls) == 1
                ? Error(HttpStatusCode.NotFound, "PIX_CHECKOUT_NOT_FOUND")
                : Json(StateJson("PENDING", "PRO_30_DAYS", true, ResumeUrl)),
            ("POST", "/billing/prepaid-checkout") => Error(HttpStatusCode.Conflict, "PIX_CHECKOUT_PENDING"),
            _ => null
        });
        PrepaidCheckoutResult result = await env.Flow.StartCheckoutAsync("PRO_30_DAYS");
        Assert(result is { Outcome: PrepaidCheckoutOutcome.CheckoutOpened, Resumed: true } && env.Posts == 1 &&
               env.Launcher.Opened.Single().AbsoluteUri == ResumeUrl,
            "PIX_CHECKOUT_PENDING on POST resumes the existing session; no second POST.");
    }

    static async Task TestPostTimeoutThenRetryResumesAsync(string path)
    {
        bool sessionCreatedServerSide = false;
        await using var env = await FlowEnv.CreateAsync(path, r =>
        {
            if ((r.Method, r.Path) is ("POST", "/billing/prepaid-checkout"))
            {
                sessionCreatedServerSide = true; // server committed, but the client never sees the response
                throw new TaskCanceledException("simulated client timeout");
            }
            return (r.Method, r.Path) switch
            {
                ("GET", "/billing/prepaid-checkout") => sessionCreatedServerSide
                    ? Json(StateJson("PENDING", "PRO_30_DAYS", true, ResumeUrl))
                    : Error(HttpStatusCode.NotFound, "PIX_CHECKOUT_NOT_FOUND"),
                _ => null
            };
        });
        PrepaidCheckoutResult first = await env.Flow.StartCheckoutAsync("PRO_30_DAYS");
        Assert(first.Outcome == PrepaidCheckoutOutcome.Failed && env.Launcher.Opened.Count == 0 &&
               first.UserMessage!.Contains("did not respond", StringComparison.Ordinal),
            "A POST timeout reports a network failure and opens nothing.");
        PrepaidCheckoutResult second = await env.Flow.StartCheckoutAsync("PRO_30_DAYS");
        Assert(second is { Outcome: PrepaidCheckoutOutcome.CheckoutOpened, Resumed: true } && env.Posts == 1,
            "Retrying after a timeout resumes the server-side session instead of posting again.");
    }

    static async Task TestPilotRestrictionAndDisabledAsync(string path)
    {
        foreach ((HttpStatusCode status, string code) in new[]
                 {
                     (HttpStatusCode.NotFound, "PIX_CHECKOUT_PILOT_RESTRICTED"),
                     (HttpStatusCode.NotFound, "PIX_PREPAID_DISABLED"),
                     (HttpStatusCode.ServiceUnavailable, "PIX_PROVIDER_NOT_CONFIGURED"),
                 })
        {
            await using var env = await FlowEnv.CreateAsync(path + code, r => (r.Method, r.Path) switch
            {
                ("GET", "/billing/prepaid-checkout") => Error(status, code),
                _ => null
            });
            PrepaidCheckoutResult result = await env.Flow.StartCheckoutAsync("PRO_30_DAYS");
            Assert(result.Outcome == PrepaidCheckoutOutcome.Unavailable && env.Posts == 0 && env.Launcher.Opened.Count == 0 &&
                   !result.UserMessage!.Contains("pilot", StringComparison.OrdinalIgnoreCase),
                $"{code}: PIX reported unavailable without exposing pilot configuration.");
        }

        await using var envPost = await FlowEnv.CreateAsync(path + "post", r => (r.Method, r.Path) switch
        {
            ("GET", "/billing/prepaid-checkout") => Error(HttpStatusCode.NotFound, "PIX_CHECKOUT_NOT_FOUND"),
            ("POST", "/billing/prepaid-checkout") => Json(
                "{\"detail\":{\"code\":\"BILLING_PROVIDER_NOT_CONFIGURED\",\"message\":\"STRIPE_PIX_30D_PRICE_ID is missing\"}}",
                HttpStatusCode.ServiceUnavailable),
            _ => null
        });
        PrepaidCheckoutResult post = await envPost.Flow.StartCheckoutAsync("PRO_30_DAYS");
        Assert(post.Outcome == PrepaidCheckoutOutcome.Unavailable && !post.UserMessage!.Contains("STRIPE", StringComparison.Ordinal),
            "Internal provider configuration messages are never surfaced to the user.");

        await using var envCatalog = await FlowEnv.CreateAsync(path + "catalog", r => (r.Method, r.Path) switch
        {
            ("GET", "/billing/prepaid-offers") => Json("{\"checkout_available\":false,\"offers\":[]}"),
            _ => null
        });
        PrepaidOfferCatalog catalog = await envCatalog.Flow.LoadOffersAsync();
        Assert(!catalog.Available && catalog.Offers.Count == 0, "A non-pilot account receives an empty, unavailable catalog.");

        await using var envCatalogOk = await FlowEnv.CreateAsync(path + "catalog-ok", r => (r.Method, r.Path) switch
        {
            ("GET", "/billing/prepaid-offers") => Json(CatalogJson(true)),
            _ => null
        });
        PrepaidOfferCatalog okCatalog = await envCatalogOk.Flow.LoadOffersAsync();
        Assert(okCatalog.Available && okCatalog.Offers.Count == 2, "An eligible account receives the backend catalog.");
    }

    static async Task TestEligibilityRejectionsAsync(string path)
    {
        foreach ((HttpStatusCode status, string code, PrepaidCheckoutOutcome expected) in new[]
                 {
                     (HttpStatusCode.Conflict, "ACTIVE_SUBSCRIPTION_PIX_BLOCKED", PrepaidCheckoutOutcome.AlreadyEntitled),
                     (HttpStatusCode.Conflict, "ACTIVE_ADMIN_GRANT_CHECKOUT_BLOCKED", PrepaidCheckoutOutcome.AlreadyEntitled),
                     (HttpStatusCode.Conflict, "PIX_CHECKOUT_NOT_ALLOWED", PrepaidCheckoutOutcome.NotAllowed),
                     (HttpStatusCode.Conflict, "PIX_PREPAID_HORIZON_EXCEEDED", PrepaidCheckoutOutcome.NotAllowed),
                     (HttpStatusCode.Forbidden, "ACCOUNT_INACTIVE", PrepaidCheckoutOutcome.NotAllowed),
                     (HttpStatusCode.ServiceUnavailable, "BILLING_PROVIDER_UNAVAILABLE", PrepaidCheckoutOutcome.Failed),
                 })
        {
            await using var env = await FlowEnv.CreateAsync(path + code, r => (r.Method, r.Path) switch
            {
                ("GET", "/billing/prepaid-checkout") => Error(HttpStatusCode.NotFound, "PIX_CHECKOUT_NOT_FOUND"),
                ("POST", "/billing/prepaid-checkout") => Error(status, code),
                _ => null
            });
            PrepaidCheckoutResult result = await env.Flow.StartCheckoutAsync("PRO_30_DAYS");
            Assert(result.Outcome == expected && env.Posts == 1 && env.Launcher.Opened.Count == 0,
                $"{code} maps to {expected} and opens nothing.");
        }
    }

    static async Task TestUntrustedCheckoutResponsesAsync(string path)
    {
        string[] responses =
        [
            CheckoutJson("PRO_30_DAYS", "https://evil.example/c/pay/x"),
            CheckoutJson("PRO_30_DAYS", "http://checkout.stripe.com/c/pay/x"),
            CheckoutJson("PRO_365_DAYS", StripeUrl),
            CheckoutJson("PRO_30_DAYS", StripeUrl, provider: "mercadopago"),
        ];
        int i = 0;
        foreach (string response in responses)
        {
            await using var env = await FlowEnv.CreateAsync(path + i++, r => (r.Method, r.Path) switch
            {
                ("GET", "/billing/prepaid-checkout") => Error(HttpStatusCode.NotFound, "PIX_CHECKOUT_NOT_FOUND"),
                ("POST", "/billing/prepaid-checkout") => Json(response),
                _ => null
            });
            PrepaidCheckoutResult result = await env.Flow.StartCheckoutAsync("PRO_30_DAYS");
            Assert(result.Outcome == PrepaidCheckoutOutcome.Failed && env.Launcher.Opened.Count == 0,
                $"Untrusted checkout response #{i} (bad URL/offer/provider) is never opened.");
        }
    }

    static async Task TestBrowserLaunchFailureAsync(string path)
    {
        await using var env = await FlowEnv.CreateAsync(path, r => (r.Method, r.Path) switch
        {
            ("GET", "/billing/prepaid-checkout") => Json(StateJson("PENDING", "PRO_30_DAYS", true, ResumeUrl)),
            _ => null
        }, new RecordingLauncher { Failure = new Win32Exception("no default browser") });
        PrepaidCheckoutResult result = await env.Flow.StartCheckoutAsync("PRO_30_DAYS");
        Assert(result.Outcome == PrepaidCheckoutOutcome.BrowserLaunchFailed && env.Posts == 0,
            "A browser launch failure is reported without crashing or creating a checkout.");
    }

    static async Task TestNetworkFailureAsync(string path)
    {
        await using var env = await FlowEnv.CreateAsync(path, r => (r.Method, r.Path) switch
        {
            ("GET", "/billing/prepaid-checkout") => throw new HttpRequestException("offline"),
            ("GET", "/billing/prepaid-offers") => throw new HttpRequestException("offline"),
            _ => null
        });
        PrepaidCheckoutResult result = await env.Flow.StartCheckoutAsync("PRO_30_DAYS");
        Assert(result.Outcome == PrepaidCheckoutOutcome.Failed && env.Posts == 0 &&
               result.UserMessage!.Contains("connect", StringComparison.Ordinal),
            "A network failure during lookup never falls through to creating a checkout.");
        PrepaidOfferCatalog catalog = await env.Flow.LoadOffersAsync();
        Assert(!catalog.Available && catalog.UserMessage!.Contains("connect", StringComparison.Ordinal),
            "A network failure while loading offers is reported as unavailable, not a crash.");
    }

    static async Task TestUnauthorizedRefreshAndSignInRequiredAsync(string path)
    {
        int stateCalls = 0;
        await using var env = await FlowEnv.CreateAsync(path, r => (r.Method, r.Path) switch
        {
            ("POST", "/auth/refresh") => Json(TokenJson("access-2", "refresh-2")),
            ("GET", "/billing/prepaid-checkout") => Interlocked.Increment(ref stateCalls) == 1
                ? Error(HttpStatusCode.Unauthorized, "INVALID_TOKEN")
                : Json(StateJson("PENDING", "PRO_30_DAYS", true, ResumeUrl)),
            _ => null
        });
        PrepaidCheckoutResult result = await env.Flow.StartCheckoutAsync("PRO_30_DAYS");
        RequestSnapshot retried = env.Handler.Requests.Last(r => r.Path == "/billing/prepaid-checkout");
        Assert(result.Outcome == PrepaidCheckoutOutcome.CheckoutOpened && env.Handler.Count("/auth/refresh") == 1 &&
               retried.Authorization == "Bearer access-2",
            "An expired access token is refreshed once through the existing single-flight refresh and retried.");

        await using var envDenied = await FlowEnv.CreateAsync(path + "-denied", r => (r.Method, r.Path) switch
        {
            ("POST", "/auth/refresh") => Error(HttpStatusCode.Unauthorized, "REFRESH_TOKEN_REVOKED"),
            ("GET", "/billing/prepaid-checkout") => Error(HttpStatusCode.Unauthorized, "INVALID_TOKEN"),
            _ => null
        });
        PrepaidCheckoutResult denied = await envDenied.Flow.StartCheckoutAsync("PRO_30_DAYS");
        Assert(denied.Outcome == PrepaidCheckoutOutcome.SignInRequired && envDenied.Posts == 0,
            "A revoked refresh token yields SignInRequired and never creates a checkout.");

        await using var envForbidden = await FlowEnv.CreateAsync(path + "-forbidden", r => (r.Method, r.Path) switch
        {
            ("POST", "/auth/refresh") => Error(HttpStatusCode.Unauthorized, "REFRESH_TOKEN_REVOKED"),
            ("POST", "/license/validate") => Error(HttpStatusCode.Unauthorized, "INVALID_TOKEN"),
            _ => null
        });
        PrepaidVerificationResult verify = await envForbidden.Flow.VerifyEntitlementAsync();
        Assert(verify.Outcome == PrepaidVerificationOutcome.SignInRequired && verify.Session is null,
            "Verification with an unusable session asks the user to sign in again.");
    }

    static async Task TestRepeatedClicksAreSingleFlightAsync(string path)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var env = await FlowEnv.CreateAsyncWithAsync(path, async r =>
        {
            if ((r.Method, r.Path) is ("GET", "/billing/prepaid-checkout"))
            {
                entered.TrySetResult();
                await release.Task;
                return Error(HttpStatusCode.NotFound, "PIX_CHECKOUT_NOT_FOUND");
            }
            return (r.Method, r.Path) is ("POST", "/billing/prepaid-checkout") ? Json(CheckoutJson("PRO_30_DAYS", StripeUrl)) : null;
        });
        Task<PrepaidCheckoutResult> first = env.Flow.StartCheckoutAsync("PRO_30_DAYS");
        await entered.Task;
        PrepaidCheckoutResult second = await env.Flow.StartCheckoutAsync("PRO_30_DAYS");
        PrepaidVerificationResult verifyDuring = await env.Flow.VerifyEntitlementAsync();
        release.SetResult();
        PrepaidCheckoutResult firstResult = await first;
        Assert(second.Outcome == PrepaidCheckoutOutcome.Busy && verifyDuring.Outcome == PrepaidVerificationOutcome.Busy &&
               firstResult.Outcome == PrepaidCheckoutOutcome.CheckoutOpened && env.Posts == 1 && env.Launcher.Opened.Count == 1,
            "Repeated clicks during an operation are ignored: one POST, one browser launch.");
    }

    // ------------------------------------------------------------- verification

    static async Task TestVerificationNeverTrustsCheckoutStatusAsync(string path)
    {
        foreach ((string status, PrepaidVerificationOutcome expected) in new[]
                 {
                     ("PENDING", PrepaidVerificationOutcome.PaymentPending),
                     ("PAID", PrepaidVerificationOutcome.AccessNotActive),
                     ("ACCESS_EXPIRED", PrepaidVerificationOutcome.AccessNotActive),
                     ("OPEN", PrepaidVerificationOutcome.PaymentPending),
                     ("EXPIRED", PrepaidVerificationOutcome.CheckoutExpired),
                     ("FAILED", PrepaidVerificationOutcome.PaymentFailed),
                     ("REFUNDED", PrepaidVerificationOutcome.Refunded),
                     ("DISPUTED", PrepaidVerificationOutcome.UnderReview),
                 })
        {
            await using var env = await FlowEnv.CreateAsync(path + status, r => (r.Method, r.Path) switch
            {
                ("GET", "/billing/prepaid-checkout") => Json(StateJson(status, "PRO_30_DAYS", status == "PENDING",
                    status == "PENDING" ? ResumeUrl : null)),
                _ => null
            });
            PrepaidVerificationResult result = await env.Flow.VerifyEntitlementAsync();
            Assert(result.Outcome == expected && result.Session!.License.MaxSessions == 1 && env.Launcher.Opened.Count == 0,
                $"FREE license + checkout {status} => {expected}; never reported as PRO.");
        }

        int maxSessions = 1;
        await using var envPro = await FlowEnv.CreateAsync(path + "pro", r => (r.Method, r.Path) switch
        {
            ("POST", "/license/validate") => Json(ValidateJson(maxSessions)),
            ("GET", "/billing/prepaid-checkout") => Json(StateJson("PENDING", "PRO_30_DAYS", true, ResumeUrl)),
            _ => null
        });
        Assert((await envPro.Flow.VerifyEntitlementAsync()).Outcome == PrepaidVerificationOutcome.PaymentPending,
            "Before fulfillment the backend still reports FREE.");
        maxSessions = 4;
        PrepaidVerificationResult confirmed = await envPro.Flow.VerifyEntitlementAsync();
        Assert(confirmed.Outcome == PrepaidVerificationOutcome.EntitlementActive &&
               EntitlementPolicy.NormalizeMaxSessions(confirmed.Session!.License.MaxSessions) == 4,
            "PRO is reported only after the backend license validation grants four sessions.");

        await using var envNone = await FlowEnv.CreateAsync(path + "none", r => (r.Method, r.Path) switch
        {
            ("GET", "/billing/prepaid-checkout") => Error(HttpStatusCode.NotFound, "PIX_CHECKOUT_NOT_FOUND"),
            _ => null
        });
        Assert((await envNone.Flow.VerifyEntitlementAsync()).Outcome == PrepaidVerificationOutcome.NoCheckout,
            "FREE license without any PIX checkout => NoCheckout.");

        await using var envStateDown = await FlowEnv.CreateAsync(path + "state-down", r => (r.Method, r.Path) switch
        {
            ("GET", "/billing/prepaid-checkout") => throw new HttpRequestException("offline"),
            _ => null
        });
        Assert((await envStateDown.Flow.VerifyEntitlementAsync()).Outcome == PrepaidVerificationOutcome.PaymentPending,
            "If checkout state is unreachable, the FREE entitlement stands (pending, not success).");

        await using var envDown = await FlowEnv.CreateAsync(path + "down", r => (r.Method, r.Path) switch
        {
            ("POST", "/license/validate") => throw new HttpRequestException("offline"),
            _ => null
        });
        PrepaidVerificationResult down = await envDown.Flow.VerifyEntitlementAsync();
        Assert(down.Outcome == PrepaidVerificationOutcome.Failed && down.Session is null,
            "If the license cannot be refreshed, verification fails without assuming any plan.");
    }

    static void TestSystemLauncherRefusesUnsafeUrls()
    {
        // Only unsafe URLs are exercised: validation throws before Process.Start,
        // so nothing is launched. A valid URL is intentionally never passed here.
        var launcher = new SystemCheckoutBrowserLauncher();
        foreach (string url in new[] { "https://evil.example/c/pay/x", "file:///C:/Windows/System32/calc.exe" })
        {
            bool refused = false;
            try { launcher.Open(new Uri(url)); }
            catch (LicensingException) { refused = true; }
            Assert(refused, $"System launcher refuses non-Stripe URL before starting any process: {url}");
        }
    }

    // ------------------------------------------------------- adversarial (review)

    static async Task TestMalformedResponsesAsync(string path)
    {
        // 5. GET offers: a JSON array where an object is expected.
        await using (var env = await FlowEnv.CreateAsync(path + "offers", r => (r.Method, r.Path) switch
        {
            ("GET", "/billing/prepaid-offers") => Json("[]"),
            _ => null
        }))
        {
            PrepaidOfferCatalog catalog = await env.Flow.LoadOffersAsync();
            Assert(!catalog.Available && !catalog.SignInRequired && catalog.Offers.Count == 0,
                "Malformed offers JSON yields an unavailable catalog instead of an exception.");
        }

        // 6. GET checkout state: HTML body with 200.
        await using (var env = await FlowEnv.CreateAsync(path + "state", r => (r.Method, r.Path) switch
        {
            ("GET", "/billing/prepaid-checkout") => Html("<html>maintenance</html>"),
            _ => null
        }))
        {
            PrepaidCheckoutResult result = await env.Flow.StartCheckoutAsync("PRO_30_DAYS");
            Assert(result.Outcome == PrepaidCheckoutOutcome.Failed && env.Posts == 0 && env.Launcher.Opened.Count == 0,
                "Malformed checkout-state JSON fails safely and never falls through to a POST.");
        }

        // 7. POST checkout: truncated JSON after the server may have created the session.
        bool created = false;
        await using (var env = await FlowEnv.CreateAsync(path + "post", r =>
        {
            if ((r.Method, r.Path) is ("POST", "/billing/prepaid-checkout"))
            {
                created = true;
                return Json("{\"provider\":\"stripe\",\"checkout_url\":");
            }
            return (r.Method, r.Path) switch
            {
                ("GET", "/billing/prepaid-checkout") => created
                    ? Json(StateJson("PENDING", "PRO_30_DAYS", true, ResumeUrl))
                    : Error(HttpStatusCode.NotFound, "PIX_CHECKOUT_NOT_FOUND"),
                _ => null
            };
        }))
        {
            PrepaidCheckoutResult first = await env.Flow.StartCheckoutAsync("PRO_30_DAYS");
            PrepaidCheckoutResult second = await env.Flow.StartCheckoutAsync("PRO_30_DAYS");
            Assert(first.Outcome == PrepaidCheckoutOutcome.Failed && second is { Outcome: PrepaidCheckoutOutcome.CheckoutOpened, Resumed: true } &&
                   env.Posts == 1 && env.Launcher.Opened.Single().AbsoluteUri == ResumeUrl,
                "Malformed POST JSON fails safely; a retry resumes the server-side session without a second POST.");
        }

        // 8. License validation: malformed JSON in Start (pre-POST check) and in Verify.
        await using (var env = await FlowEnv.CreateAsync(path + "validate", r => (r.Method, r.Path) switch
        {
            ("GET", "/billing/prepaid-checkout") => Error(HttpStatusCode.NotFound, "PIX_CHECKOUT_NOT_FOUND"),
            ("POST", "/license/validate") => Json("{\"plan\":"),
            _ => null
        }))
        {
            PrepaidCheckoutResult start = await env.Flow.StartCheckoutAsync("PRO_30_DAYS");
            PrepaidVerificationResult verify = await env.Flow.VerifyEntitlementAsync();
            Assert(start.Outcome == PrepaidCheckoutOutcome.Failed && env.Posts == 0 &&
                   verify.Outcome == PrepaidVerificationOutcome.Failed && verify.Session is null,
                "Malformed license-validation JSON never POSTs and never assumes a plan.");
        }

        // Verify: entitlement is FREE but the checkout-state body is malformed.
        await using (var env = await FlowEnv.CreateAsync(path + "verify-state", r => (r.Method, r.Path) switch
        {
            ("GET", "/billing/prepaid-checkout") => Json("{\"status\":"),
            _ => null
        }))
        {
            PrepaidVerificationResult verify = await env.Flow.VerifyEntitlementAsync();
            Assert(verify.Outcome == PrepaidVerificationOutcome.PaymentPending && verify.Session!.License.MaxSessions == 1,
                "Malformed checkout state during verification keeps the authoritative FREE result (not success).");
        }

        // NotSupportedException surfacing from the HTTP/serialization stack.
        await using (var env = await FlowEnv.CreateAsync(path + "notsupported", r => (r.Method, r.Path) switch
        {
            ("GET", "/billing/prepaid-offers") => throw new NotSupportedException("synthetic"),
            ("GET", "/billing/prepaid-checkout") => throw new NotSupportedException("synthetic"),
            _ => null
        }))
        {
            PrepaidOfferCatalog catalog = await env.Flow.LoadOffersAsync();
            PrepaidCheckoutResult start = await env.Flow.StartCheckoutAsync("PRO_30_DAYS");
            PrepaidVerificationResult verify = await env.Flow.VerifyEntitlementAsync();
            Assert(!catalog.Available && start.Outcome == PrepaidCheckoutOutcome.Failed && env.Posts == 0 &&
                   verify.Outcome == PrepaidVerificationOutcome.PaymentPending,
                "NotSupportedException is contained in offers, start and verification.");
        }
    }

    static async Task TestSessionExpiryIsConsistentAsync(string path)
    {
        // 9. Revoked refresh token: all three entry points report SignInRequired, none throws.
        await using var env = await FlowEnv.CreateAsync(path, r => (r.Method, r.Path) switch
        {
            ("POST", "/auth/refresh") => Error(HttpStatusCode.Unauthorized, "REFRESH_TOKEN_REVOKED"),
            ("GET", "/billing/prepaid-offers") => Error(HttpStatusCode.Unauthorized, "INVALID_TOKEN"),
            _ => null
        });
        PrepaidOfferCatalog catalog = await env.Flow.LoadOffersAsync();
        Assert(catalog is { Available: false, SignInRequired: true } && catalog.Offers.Count == 0,
            "Expired/revoked authentication while loading offers returns SignInRequired instead of throwing.");
        PrepaidCheckoutResult start = await env.Flow.StartCheckoutAsync("PRO_30_DAYS");
        PrepaidVerificationResult verify = await env.Flow.VerifyEntitlementAsync();
        Assert(start.Outcome == PrepaidCheckoutOutcome.SignInRequired &&
               verify.Outcome == PrepaidVerificationOutcome.SignInRequired && env.Posts == 0,
            "After the session is cleared, Start and Verify also report SignInRequired consistently.");
    }

    static async Task TestCancellationDuringCreationAsync(string path)
    {
        // 10. Caller cancels while the POST is in flight; the server still creates the session.
        bool created = false;
        var postEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var env = await FlowEnv.CreateAsyncWithAsync(path, async r =>
        {
            if ((r.Method, r.Path) is ("POST", "/billing/prepaid-checkout"))
            {
                created = true;
                postEntered.TrySetResult();
                await releasePost.Task;
                return Json(CheckoutJson("PRO_30_DAYS", StripeUrl));
            }
            return (r.Method, r.Path) is ("GET", "/billing/prepaid-checkout")
                ? created ? Json(StateJson("PENDING", "PRO_30_DAYS", true, ResumeUrl)) : Error(HttpStatusCode.NotFound, "PIX_CHECKOUT_NOT_FOUND")
                : null;
        });
        using var cts = new CancellationTokenSource();
        Task<PrepaidCheckoutResult> running = env.Flow.StartCheckoutAsync("PRO_30_DAYS", cts.Token);
        await postEntered.Task;
        cts.Cancel();
        releasePost.SetResult();
        bool propagated = false;
        try { _ = await running; }
        catch (OperationCanceledException) { propagated = true; }
        Assert(propagated && env.Launcher.Opened.Count == 0,
            "Caller cancellation during checkout creation propagates as OperationCanceledException and opens nothing.");
        PrepaidCheckoutResult retry = await env.Flow.StartCheckoutAsync("PRO_30_DAYS");
        Assert(retry is { Outcome: PrepaidCheckoutOutcome.CheckoutOpened, Resumed: true } && env.Posts == 1,
            "After cancellation the guard is released and a retry resumes the session without a second POST.");
    }

    static async Task TestDisposalDuringActiveOperationAsync(string path)
    {
        // 11. Dispose while StartCheckout is waiting on the backend.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var env = await FlowEnv.CreateAsyncWithAsync(path, async r =>
        {
            if ((r.Method, r.Path) is ("GET", "/billing/prepaid-checkout"))
            {
                entered.TrySetResult();
                await release.Task;
                return Json(StateJson("PENDING", "PRO_30_DAYS", true, ResumeUrl));
            }
            return null;
        });
        Task<PrepaidCheckoutResult> running = env.Flow.StartCheckoutAsync("PRO_30_DAYS");
        await entered.Task;
        env.Flow.Dispose();
        release.SetResult();
        PrepaidCheckoutResult result = await running;
        Assert(result.Outcome == PrepaidCheckoutOutcome.CheckoutOpened,
            "Disposing during an active operation lets it complete without an unhandled exception.");
        int disposedCalls = 0;
        foreach (Func<Task> call in new Func<Task>[]
                 {
                     () => env.Flow.StartCheckoutAsync("PRO_30_DAYS"),
                     () => env.Flow.VerifyEntitlementAsync(),
                     () => env.Flow.LoadOffersAsync()
                 })
        {
            try { await call(); }
            catch (ObjectDisposedException) { disposedCalls++; }
        }
        env.Flow.Dispose();
        Assert(disposedCalls == 3 && env.Posts == 0,
            "After disposal, new operations throw ObjectDisposedException and Dispose is idempotent.");
    }

    static async Task TestTwoFlowInstancesRelyOnBackendIdempotencyAsync(string path)
    {
        // 12. Two independent flow instances (e.g. two dialogs) on one coordinator. The client
        // guard is per instance, so both may POST; the emulated backend (791c9da semantics:
        // per-license advisory lock + one OPEN/PENDING purchase) answers the second with
        // PIX_CHECKOUT_PENDING, and the second instance resumes the SAME session.
        int posts = 0;
        int sessionsCreated = 0;
        var bothPosted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool sessionExists = false;
        await using var env = await FlowEnv.CreateAsyncWithAsync(path, async r =>
        {
            if ((r.Method, r.Path) is ("POST", "/billing/prepaid-checkout"))
            {
                bool first = Interlocked.Increment(ref posts) == 1;
                if (Volatile.Read(ref posts) == 2) bothPosted.TrySetResult();
                await bothPosted.Task;
                if (first)
                {
                    Interlocked.Increment(ref sessionsCreated);
                    Volatile.Write(ref sessionExists, true);
                    return Json(CheckoutJson("PRO_30_DAYS", StripeUrl));
                }
                await Task.Delay(20); // backend serializes behind the first request's lock
                return Error(HttpStatusCode.Conflict, "PIX_CHECKOUT_PENDING");
            }
            return (r.Method, r.Path) is ("GET", "/billing/prepaid-checkout")
                ? Volatile.Read(ref sessionExists)
                    ? Json(StateJson("PENDING", "PRO_30_DAYS", true, StripeUrl))
                    : Error(HttpStatusCode.NotFound, "PIX_CHECKOUT_NOT_FOUND")
                : null;
        });
        using var second = env.CreateSiblingFlow();
        Task<PrepaidCheckoutResult> a = env.Flow.StartCheckoutAsync("PRO_30_DAYS");
        Task<PrepaidCheckoutResult> b = second.StartCheckoutAsync("PRO_30_DAYS");
        PrepaidCheckoutResult[] results = await Task.WhenAll(a, b);
        Assert(results.All(x => x.Outcome == PrepaidCheckoutOutcome.CheckoutOpened) && posts == 2 && sessionsCreated == 1 &&
               results.Count(x => x.Resumed) == 1 && env.Launcher.Opened.All(u => u.AbsoluteUri == StripeUrl),
            "Two flow instances: backend idempotency yields one Stripe session; both open the same URL (documented: Stage 2 must share one instance).");
    }

    static async Task TestDeviceLimitMessagingAsync(string path)
    {
        // 13. Device limit reached while re-validating entitlement.
        await using var env = await FlowEnv.CreateAsync(path, r => (r.Method, r.Path) switch
        {
            ("POST", "/devices/activate") => Error(HttpStatusCode.Conflict, "DEVICE_LIMIT_REACHED"),
            ("GET", "/billing/prepaid-checkout") => Error(HttpStatusCode.NotFound, "PIX_CHECKOUT_NOT_FOUND"),
            _ => null
        });
        PrepaidVerificationResult verify = await env.Flow.VerifyEntitlementAsync();
        PrepaidCheckoutResult start = await env.Flow.StartCheckoutAsync("PRO_30_DAYS");
        Assert(verify.Outcome == PrepaidVerificationOutcome.Failed && verify.UserMessage!.Contains("another device", StringComparison.Ordinal) &&
               start.Outcome == PrepaidCheckoutOutcome.Failed && start.UserMessage!.Contains("another device", StringComparison.Ordinal) &&
               env.Posts == 0,
            "Device-limit errors keep their actionable message in Verify and Start, and block the POST.");
    }

    static void TestInternationalizedAndLookalikeUrls()
    {
        // 14. Unicode/IDN hosts must never be accepted, even when IDNA maps them onto the real host.
        string[] unsafeUrls =
        [
            "https://" + '\uFF43' + "heckout.stripe.com/c/pay/x",  // fullwidth 'c' (IDNA-maps to checkout.stripe.com)
            "https://checkout.stripe.c" + '\u043E' + "m/c/pay/x",   // Cyrillic 'o'
            "https://checkout." + '\u0455' + "tripe.com/c/pay/x",   // Cyrillic 'dze' for 's'
            "https://checkout.str" + '\u0456' + "pe.com/c/pay/x",   // Cyrillic 'i'
            "https://xn--checkout-stripe-0ob.com/c/pay/x",          // punycode lookalike
            "https://checkout.stripe.com./c/pay/x",                 // trailing dot
            "https://checkout.stripe.com\\@evil.example/x",         // backslash userinfo trick
            "https://checkout" + '\u200B' + ".stripe.com/c/pay/x",  // zero-width space
        ];
        foreach (string url in unsafeUrls)
        {
            bool rejected = false;
            try { PrepaidBillingPolicy.RequireStripeCheckoutUri(url); }
            catch (LicensingException) { rejected = true; }
            Assert(rejected, $"Internationalized/lookalike checkout URL rejected: {Escape(url)}");
        }

        Uri canonical = PrepaidBillingPolicy.RequireStripeCheckoutUri("https://CHECKOUT.STRIPE.COM/c/pay/x");
        Assert(canonical.AbsoluteUri == "https://checkout.stripe.com/c/pay/x",
            "ASCII case differences are canonicalized to the exact Stripe host before launch.");

        bool guarded = false;
        try { TestEndpoints.RequireLoopback(new HttpRequestMessage(HttpMethod.Get, "https://driftr-licensing-api.onrender.com/license/me")); }
        catch (InvalidOperationException) { guarded = true; }
        Assert(guarded, "Test HTTP handlers refuse any non-loopback (e.g. production) request URI.");
    }

    static string Escape(string value) =>
        string.Concat(value.Select(c => c < 128 ? c.ToString() : $"\\u{(int)c:X4}"));

    // ------------------------------------------------------------------ helpers

    sealed class RecordingLauncher : ICheckoutBrowserLauncher
    {
        public List<Uri> Opened { get; } = [];
        public Exception? Failure { get; init; }

        public void Open(Uri checkoutUri)
        {
            if (Failure is not null) throw Failure;
            Opened.Add(checkoutUri);
        }
    }

    sealed class FlowEnv : IAsyncDisposable
    {
        public required ScenarioHandler Handler { get; init; }
        public required RecordingLauncher Launcher { get; init; }
        public required PrepaidCheckoutFlow Flow { get; init; }
        public required HttpClient Http { get; init; }
        public required LicensingApiClient Api { get; init; }
        public required LicenseCoordinator Coordinator { get; init; }
        public int ValidationsAtStart { get; set; }

        // A second, independent flow over the same signed-in coordinator (models two dialogs).
        public PrepaidCheckoutFlow CreateSiblingFlow() => new(Coordinator, Launcher);
        public int Posts => Handler.Requests.Count(r => r.Method == "POST" && r.Path == "/billing/prepaid-checkout");

        // Routes apply only after the signed-in session is established with
        // standard responses ("armed"), so setup never consumes scenario routes.
        public static Task<FlowEnv> CreateAsync(
            string path,
            Func<RequestSnapshot, HttpResponseMessage?> route,
            RecordingLauncher? launcher = null) =>
            CreateCoreAsync(path, request => Task.FromResult(route(request)), launcher);

        public static Task<FlowEnv> CreateAsyncWithAsync(
            string path,
            Func<RequestSnapshot, Task<HttpResponseMessage?>> route) =>
            CreateCoreAsync(path, route, null);

        static async Task<FlowEnv> CreateCoreAsync(
            string path,
            Func<RequestSnapshot, Task<HttpResponseMessage?>> route,
            RecordingLauncher? launcher)
        {
            var store = new AuthSessionService(path);
            store.Save(new StoredAuthSession("user@example.com", "access", "refresh",
                DateTimeOffset.UtcNow.AddMinutes(10), DateTimeOffset.UtcNow.AddDays(30)));
            bool armed = false;
            var handler = new ScenarioHandler(async request =>
                (Volatile.Read(ref armed) ? await route(request) : null) ?? Standard(request));
            var http = new HttpClient(handler);
            var api = new LicensingApiClient(http, TestEndpoints.LocalApi);
            var coordinator = new LicenseCoordinator(api, new DeviceIdentityService(path), store);
            var recording = launcher ?? new RecordingLauncher();
            var env = new FlowEnv
            {
                Handler = handler, Launcher = recording, Http = http, Api = api, Coordinator = coordinator,
                Flow = new PrepaidCheckoutFlow(coordinator, recording)
            };
            _ = await coordinator.TryResumeAsync();
            Volatile.Write(ref armed, true);
            env.ValidationsAtStart = handler.Count("/license/validate");
            return env;
        }

        static HttpResponseMessage Standard(RequestSnapshot request) => request.Path switch
        {
            "/license/me" => Json("{\"plan\":\"FREE\",\"status\":\"ACTIVE\",\"max_sessions\":1,\"max_devices\":1,\"expires_at\":null}"),
            "/license/validate" => Json(ValidateJson(1)),
            "/devices/activate" => Json("{\"device_id\":\"device\",\"device_name\":\"PC\",\"is_active\":true}"),
            _ => Json("{}")
        };

        public ValueTask DisposeAsync()
        {
            Flow.Dispose();
            Api.Dispose();
            Http.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    static int IndexOf(FlowEnv env, string method, string path)
    {
        IReadOnlyList<RequestSnapshot> requests = env.Handler.Requests;
        for (int i = requests.Count - 1; i >= 0; i--)
        {
            if (requests[i].Method == method && requests[i].Path == path) return i;
        }
        return -1;
    }

    static HttpResponseMessage Html(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "text/html")
    };

    static PrepaidOfferResponse Offer(string offer, long amount, int days) =>
        new(offer, offer == "PRO_30_DAYS" ? "PRO_MONTHLY" : "PRO_ANNUAL", "BRL", amount, days);

    static string CatalogJson(bool available) => available
        ? "{\"checkout_available\":true,\"offers\":[" +
          "{\"offer\":\"PRO_30_DAYS\",\"plan\":\"PRO_MONTHLY\",\"currency\":\"BRL\",\"amount_minor\":990,\"duration_days\":30}," +
          "{\"offer\":\"PRO_365_DAYS\",\"plan\":\"PRO_ANNUAL\",\"currency\":\"BRL\",\"amount_minor\":9900,\"duration_days\":365}]}"
        : "{\"checkout_available\":false,\"offers\":[]}";

    static string StateJson(string status, string offer, bool resumable, string? url) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["status"] = status, ["offer"] = offer, ["plan"] = offer == "PRO_30_DAYS" ? "PRO_MONTHLY" : "PRO_ANNUAL",
            ["currency"] = "BRL", ["amount_minor"] = offer == "PRO_30_DAYS" ? 990 : 9900,
            ["duration_days"] = offer == "PRO_30_DAYS" ? 30 : 365, ["resumable"] = resumable, ["checkout_url"] = url
        });

    static string CheckoutJson(string offer, string url, string provider = "stripe") =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["provider"] = provider, ["checkout_session_id"] = "cs_test_synthetic", ["checkout_url"] = url,
            ["offer"] = offer, ["plan"] = offer == "PRO_30_DAYS" ? "PRO_MONTHLY" : "PRO_ANNUAL", ["currency"] = "BRL",
            ["amount_minor"] = offer == "PRO_30_DAYS" ? 990 : 9900, ["duration_days"] = offer == "PRO_30_DAYS" ? 30 : 365
        });

    static string ValidateJson(int maxSessions) =>
        $"{{\"plan\":\"{(maxSessions == 4 ? "PRO_MONTHLY" : "FREE")}\",\"status\":\"ACTIVE\",\"max_sessions\":{maxSessions},\"max_devices\":1,\"expires_at\":null,\"valid\":true,\"device_authorized\":true}}";

    static string TokenJson(string access, string refresh) =>
        $"{{\"access_token\":\"{access}\",\"refresh_token\":\"{refresh}\",\"token_type\":\"bearer\",\"expires_in\":900,\"access_expires_in\":900,\"refresh_expires_at\":\"{DateTimeOffset.UtcNow.AddDays(30):O}\"}}";

    static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) => new(status)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    static HttpResponseMessage Error(HttpStatusCode status, string code) =>
        Json($"{{\"detail\":{{\"code\":\"{code}\",\"message\":\"Request rejected\"}}}}", status);

    static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine($"PASS: {message}");
    }
}
