using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace PokeQuad.Sessions;

/// <summary>Composition root for the desktop session layer, created once per main window.</summary>
public sealed class SessionServices
{
    public SessionServices(GameDefinition game, ProfileRegistry profiles, SessionManager sessions,
        BrowserEnvironmentPool<CoreWebView2Environment> environments, int slotCount = LayoutSlots.DefaultSlotCount)
    {
        Game = game;
        Profiles = profiles;
        Sessions = sessions;
        Environments = environments;
        // Production always uses the four SOLO-QUAD positions. Only the development-only experimental capacity
        // build asks for more (up to LayoutSlots.MaxSlotCount); LayoutSlots rejects anything outside 1-16.
        Slots = new LayoutSlots(slotCount);
    }

    public GameDefinition Game { get; }
    public ProfileRegistry Profiles { get; }
    public SessionManager Sessions { get; }
    public BrowserEnvironmentPool<CoreWebView2Environment> Environments { get; }
    public LayoutSlots Slots { get; }
    public Resources.BrowserProcessFailureJournal ProcessFailures { get; } = new();

    /// <summary>
    /// The only way the application starts or stops a browser session (set once by the main window, which supplies
    /// the browser panels as hosts). Every start goes through the session manager's entitlement and limit checks.
    /// </summary>
    public SessionWorkspace<CoreWebView2Environment>? Workspace { get; private set; }

    public SessionWorkspace<CoreWebView2Environment> BindHosts(ISessionBrowserHostFactory<CoreWebView2Environment> hosts,
        TimeSpan exitTimeout)
    {
        if (Workspace is not null) throw new InvalidOperationException("Session hosts are already bound.");
        var orchestrator = new SessionOrchestrator<CoreWebView2Environment>(Sessions, Environments, Slots, hosts,
            new WebView2BrowserExitObserver(), exitTimeout);
        Workspace = new SessionWorkspace<CoreWebView2Environment>(orchestrator);
        return Workspace;
    }

    /// <summary>DRIFTR 1.x layout: Account1-4, one environment per account, the configured game.</summary>
    public static SessionServices CreateLegacy(Dispatcher dispatcher, int maxSessions) =>
        CreateLegacy(dispatcher, SessionCapacity.FromEntitlement(maxSessions));

    public static SessionServices CreateLegacy(Dispatcher dispatcher, SessionCapacity capacity)
    {
        ProfileRegistry profiles = ProfileRegistry.CreateLegacy();
        return new SessionServices(GameDefinition.FromAppConfig(), profiles,
            new SessionManager(profiles, capacity, new DispatcherUiThreadAccess(dispatcher)),
            new BrowserEnvironmentPool<CoreWebView2Environment>(new WebView2EnvironmentFactory()),
            capacity.MaxSessions == LayoutSlots.MaxSlotCount ? LayoutSlots.MaxSlotCount : LayoutSlots.DefaultSlotCount);
    }
}
