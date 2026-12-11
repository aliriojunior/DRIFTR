using PokeQuad.Config;
using PokeQuad.Controls;
using PokeQuad.Resources.Policy;
using PokeQuad.Resources.Policy.Experimental;
using PokeQuad.Sessions;

namespace PokeQuad;

/// <summary>
/// DRIFTR 2.1 memory optimization: arms the policy service's adapter lane with the WebView2 memory-target adapter for
/// every plan. The lane follows the saved preferences: Performance (the default) never lowers anything, and Balanced or
/// Conservative act only after the user confirmed them. The adapter reaches only browsers in DRIFTR's profile tree.
/// </summary>
public partial class MainWindow
{
    /// <summary>
    /// Arms the public lane. A failure leaves monitoring and the shadow lanes running and optimization unavailable
    /// (the Resource Manager says so); it never affects a session.
    /// </summary>
    private void StartMemoryOptimization(ResourcePolicyService policy)
    {
        try
        {
            var authorization = new ProfileTreeMemoryAuthorization(AppConfig.ProfilesDirectory, () => policy.LowAllowedByPreferences);
            var clock = new StopwatchPolicyClock();
            policy.ArmMemoryOptimization(engine => new MemoryTargetAdapter(
                authorization, new LiveMemoryDirectory(this), () => engine.ModeEpoch, () => clock.Now, engine.IsCurrentLowCommand));
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or System.IO.IOException
                                              or UnauthorizedAccessException or NotSupportedException)
        {
            // Optimization stays unavailable for this run; the policy service reports the lane as missing.
        }
    }

    /// <summary>Resolves a profile to its live session, lease, pop-out state and panel at the moment of the call.</summary>
    private sealed class LiveMemoryDirectory(MainWindow window) : IMemoryTargetDirectory
    {
        public IMemoryTargetBrowser? Find(string profileId)
        {
            SessionHandle? handle = window._sessionServices.Sessions.Find(profileId);
            if (handle is null || window.PanelOf(profileId) is not BrowserPanel panel || panel.IsDisposed) return null;
            return new Browser(window, profileId, handle, panel);
        }
    }

    private sealed class Browser(MainWindow window, string profileId, SessionHandle handle, BrowserPanel panel) : IMemoryTargetBrowser
    {
        public Guid SessionId => handle.Id;
        public Guid? EnvironmentId =>
            window._sessionServices.Workspace?.Orchestrator.LeaseOf(profileId) is { IsReleased: false } lease ? lease.Id : null;
        public SessionState State => handle.State;
        public SessionPresence Presence => handle.Presence;
        public bool PoppedOut => window._workspace.PositionOf(profileId) is int position && window._detachedWindows.ContainsKey(position);
        public bool OnOwningThread => panel.MemoryTargetOnOwningThread && window.Dispatcher.CheckAccess();
        public string? ProfilePath => panel.ProfilePath;
        public string? DocumentUrl => panel.LiveDocumentUrl();
        public BrowserIdentity? LiveBrowser() => panel.LiveBrowserIdentity();
        public bool IsSuspended => panel.IsBrowserSuspended;
        public MemoryTarget Read() => panel.ReadMemoryTarget();
        public void Write(MemoryTarget target) => panel.WriteMemoryTarget(target);
    }
}
