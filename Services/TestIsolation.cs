using System.Collections.Concurrent;
using System.IO;
using Microsoft.Web.WebView2.Core;

namespace PokeQuad.Services;

/// <summary>Raised when an automated test or probe is not isolated. Tests fail closed on it.</summary>
public sealed class TestIsolationException(string message) : InvalidOperationException(message);

/// <summary>
/// Pure isolation rules for automated tests and runtime probes. A probe may load only loopback HTTP
/// (http://127.0.0.1:&lt;explicit port&gt;) or local test pages under one allowed folder, and may store data only
/// inside its own run folder, never in the customer's DRIFTR or RyVex folders. These rules do not depend on
/// diagnostics mode.
/// </summary>
public static class TestIsolationPolicy
{
    public const string LoopbackHost = "127.0.0.1";

    /// <summary>The real per-user data folders. A probe must never read or write them.</summary>
    public static IReadOnlyList<string> RealDataRoots()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return [Path.Combine(local, "DRIFTR"), Path.Combine(local, "RyVex")];
    }

    /// <summary>
    /// The home page of a probe: http://127.0.0.1:&lt;expectedPort&gt;/… or a local file under
    /// <paramref name="allowedFileRoot"/>. Anything else (the real game, another host, a UNC path, user info,
    /// a missing port, path traversal) throws.
    /// </summary>
    public static Uri ValidateHomeUrl(string? url, int? expectedPort, string? allowedFileRoot)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
            throw new TestIsolationException("The probe home URL is missing or is not an absolute URL.");
        if (uri.Scheme == Uri.UriSchemeHttp)
        {
            if (!IsLoopbackHttp(uri))
                throw new TestIsolationException("The probe home URL must be http://127.0.0.1 with an explicit port.");
            if (expectedPort is null || uri.Port != expectedPort.Value)
                throw new TestIsolationException("The probe home URL does not use the probe's own loopback server.");
            return uri;
        }
        if (uri.Scheme == Uri.UriSchemeFile)
        {
            if (allowedFileRoot is null || !IsLocalFileUnder(url, uri, allowedFileRoot))
                throw new TestIsolationException("The probe home page must be a local test page under Diagnostics\\TestPages.");
            return uri;
        }
        throw new TestIsolationException("The probe home URL must use loopback HTTP or a local test page.");
    }

    /// <summary>
    /// Whether a probe browser may load <paramref name="url"/>: about:blank, loopback HTTP on any explicit port,
    /// or a local test page under <paramref name="allowedFileRoot"/>. Everything else is blocked.
    /// </summary>
    public static bool IsAllowedRequest(string? url, string? allowedFileRoot)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (string.Equals(url, "about:blank", StringComparison.OrdinalIgnoreCase)) return true;
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)) return false;
        if (uri.Scheme == Uri.UriSchemeHttp) return IsLoopbackHttp(uri);
        if (uri.Scheme == Uri.UriSchemeFile) return allowedFileRoot is not null && IsLocalFileUnder(url, uri, allowedFileRoot);
        return false;
    }

    /// <summary>http://127.0.0.1:&lt;explicit port&gt; with no user info. Lookalike hosts are rejected.</summary>
    public static bool IsLoopbackHttp(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttp &&
        uri.HostNameType == UriHostNameType.IPv4 &&
        string.Equals(uri.Host, LoopbackHost, StringComparison.Ordinal) &&
        string.IsNullOrEmpty(uri.UserInfo) &&
        HasExplicitPort(uri);

    /// <summary>
    /// A directory a probe writes to: strictly inside <paramref name="parent"/> and unrelated to any real data
    /// folder (not equal to, inside, or containing one). Returns the full path, or throws.
    /// </summary>
    public static string ValidateIsolatedDirectory(string? candidate, string parent, IEnumerable<string>? forbiddenRoots = null)
    {
        if (string.IsNullOrWhiteSpace(candidate))
            throw new TestIsolationException("A probe directory is missing.");
        if (candidate.StartsWith(@"\\", StringComparison.Ordinal) || candidate.StartsWith("//", StringComparison.Ordinal))
            throw new TestIsolationException("A probe directory must not be a network path.");
        string full = Normalize(candidate);
        string root = Normalize(parent);
        if (!IsStrictlyInside(full, root))
            throw new TestIsolationException("A probe directory must be inside its own run folder.");
        foreach (string forbidden in forbiddenRoots ?? RealDataRoots())
        {
            string real = Normalize(forbidden);
            if (string.Equals(full, real, StringComparison.OrdinalIgnoreCase) || IsStrictlyInside(full, real) || IsStrictlyInside(real, full))
                throw new TestIsolationException("A probe directory must not touch the real DRIFTR or RyVex data folders.");
        }
        return full;
    }

    // Probe servers bind an ephemeral port; the scheme default (none written, or :80) is never a probe server.
    private static bool HasExplicitPort(Uri uri) => !uri.IsDefaultPort;

    private static bool IsLocalFileUnder(string original, Uri uri, string allowedRoot)
    {
        if (!uri.IsFile || uri.IsUnc || !string.IsNullOrEmpty(uri.Host)) return false;
        if (original.Contains("..", StringComparison.Ordinal) || original.Contains("%2e", StringComparison.OrdinalIgnoreCase)) return false;
        string path;
        try { path = Normalize(uri.LocalPath); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        return IsStrictlyInside(path, Normalize(allowedRoot));
    }

    private static string Normalize(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool IsStrictlyInside(string path, string root) =>
        path.Length > root.Length + 1 &&
        path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Process-wide network guard for automated probes. Inactive in the product: nothing activates it, and an
/// inactive guard attaches nothing. A probe activates it once, before any browser starts, with an allow-list
/// (normally <see cref="TestIsolationPolicy.IsAllowedRequest"/>). Every browser then cancels disallowed
/// navigations, redirects and frame navigations, answers disallowed resource requests with 403 before they leave
/// the process, and refuses all popups and downloads. A process marked as a runtime probe
/// (DRIFTR_RUNTIME_PROBE=1) refuses to start a browser while the guard is inactive, so a probe cannot run
/// unguarded by mistake, whether or not diagnostics mode is on.
/// </summary>
public static class TestIsolationGuard
{
    private static Func<string, bool>? _allow;
    private static readonly ConcurrentQueue<string> BlockedEvents = new();

    public static bool IsActive => Volatile.Read(ref _allow) is not null;

    public static IReadOnlyList<string> Blocked => BlockedEvents.ToArray();

    public static bool IsRuntimeProbeProcess =>
        string.Equals(Environment.GetEnvironmentVariable("DRIFTR_RUNTIME_PROBE")?.Trim(), "1", StringComparison.Ordinal);

    /// <summary>Activates the guard for the rest of the process. It cannot be replaced or turned off.</summary>
    public static void Activate(Func<string, bool> allow)
    {
        ArgumentNullException.ThrowIfNull(allow);
        if (Interlocked.CompareExchange(ref _allow, allow, null) is not null)
            throw new TestIsolationException("The test isolation guard is already active.");
    }

    /// <summary>Throws before a browser starts in a runtime-probe process without an active guard.</summary>
    public static void RequireForProbeProcess()
    {
        if (IsRuntimeProbeProcess && !IsActive)
            throw new TestIsolationException("A runtime probe must activate the test isolation guard before starting a browser.");
    }

    /// <summary>Whether the active guard allows <paramref name="url"/>. An inactive guard allows everything.</summary>
    public static bool Allows(string? url)
    {
        Func<string, bool>? allow = Volatile.Read(ref _allow);
        return allow is null || url is not null && allow(url);
    }

    /// <summary>Attaches the guard to a browser right after its controller is created and before it navigates.</summary>
    public static void Attach(CoreWebView2 core)
    {
        if (!IsActive) return;
        core.NavigationStarting += (_, e) =>
        {
            if (Allows(e.Uri)) return;
            e.Cancel = true;
            Record(e.IsRedirected ? "redirect" : "navigation", e.Uri);
        };
        core.FrameNavigationStarting += (_, e) =>
        {
            if (Allows(e.Uri)) return;
            e.Cancel = true;
            Record("frame", e.Uri);
        };
        core.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            Record("popup", e.Uri);
        };
        core.DownloadStarting += (_, e) =>
        {
            e.Cancel = true;
            e.Handled = true;
            Record("download", e.DownloadOperation?.Uri);
        };
        core.LaunchingExternalUriScheme += (_, e) => e.Cancel = true;
        core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
        core.WebResourceRequested += (_, e) =>
        {
            string uri = e.Request.Uri;
            if (Allows(uri)) return;
            e.Response = core.Environment.CreateWebResourceResponse(null, 403, "Blocked by DRIFTR test isolation", "");
            Record("request", uri);
        };
    }

    /// <summary>Records only the kind, scheme and host of a blocked request: never its path or query.</summary>
    private static void Record(string kind, string? url)
    {
        string target = Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
            ? uri.IsFile ? "file:(outside test pages)" : $"{uri.Scheme}://{uri.Host}"
            : "(unparseable)";
        BlockedEvents.Enqueue($"{kind} {target}");
    }
}
