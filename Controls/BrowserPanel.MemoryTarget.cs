using System.Diagnostics;
using Microsoft.Web.WebView2.Core;
using PokeQuad.Resources.Policy;
using PokeQuad.Resources.Policy.Experimental;

namespace PokeQuad.Controls;

/// <summary>
/// The panel's WebView2 memory-target surface for <see cref="MemoryTargetAdapter"/>. This is the only product source that
/// writes <c>CoreWebView2.MemoryUsageTargetLevel</c>, and it writes only Normal or Low. It never suspends, resumes,
/// reloads, navigates, trims, clears or closes anything. Every member is dispatcher-affine and reads the live browser at
/// the moment it is called.
/// </summary>
public partial class BrowserPanel
{
    internal bool MemoryTargetOnOwningThread => Dispatcher.CheckAccess();

    /// <summary>The live browser process (PID plus creation time), or null when there is no live browser.</summary>
    internal BrowserIdentity? LiveBrowserIdentity()
    {
        if (!_isInitialized || _browserProcessUnavailable || _isDisposed) return null;
        try
        {
            if (Browser.CoreWebView2 is not { } core) return null;
            int pid = checked((int)core.BrowserProcessId);
            using Process process = Process.GetProcessById(pid);
            if (process.HasExited) return null;
            return new BrowserIdentity(pid, process.StartTime.ToUniversalTime().ToFileTimeUtc());
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.Runtime.InteropServices.COMException
                                              or ArgumentException or System.ComponentModel.Win32Exception or OverflowException)
        {
            return null;
        }
    }

    /// <summary>The live document address, for the adapter's synthetic-origin check only (never stored or logged).</summary>
    internal string? LiveDocumentUrl()
    {
        if (!_isInitialized || _browserProcessUnavailable || _isDisposed) return null;
        try { return Browser.CoreWebView2?.Source; }
        catch (Exception exception) when (exception is InvalidOperationException or System.Runtime.InteropServices.COMException) { return null; }
    }

    internal bool IsBrowserSuspended
    {
        get
        {
            CoreWebView2 core = LiveCore();
            return core.IsSuspended;
        }
    }

    internal MemoryTarget ReadMemoryTarget()
    {
        CoreWebView2 core = LiveCore();
        try
        {
            return core.MemoryUsageTargetLevel switch
            {
                CoreWebView2MemoryUsageTargetLevel.Normal => MemoryTarget.Normal,
                CoreWebView2MemoryUsageTargetLevel.Low => MemoryTarget.Low,
                CoreWebView2MemoryUsageTargetLevel level => throw new InvalidOperationException($"Unexpected memory target {(int)level}.")
            };
        }
        catch (NotImplementedException exception) { throw new MemoryTargetUnsupportedException(exception); }
    }

    internal void WriteMemoryTarget(MemoryTarget target)
    {
        CoreWebView2MemoryUsageTargetLevel level = target switch
        {
            MemoryTarget.Normal => CoreWebView2MemoryUsageTargetLevel.Normal,
            MemoryTarget.Low => CoreWebView2MemoryUsageTargetLevel.Low,
            _ => throw new ArgumentOutOfRangeException(nameof(target))
        };
        CoreWebView2 core = LiveCore();
        try { core.MemoryUsageTargetLevel = level; }
        catch (NotImplementedException exception) { throw new MemoryTargetUnsupportedException(exception); }
    }

    private CoreWebView2 LiveCore()
    {
        if (!_isInitialized || _browserProcessUnavailable || _isDisposed || Browser.CoreWebView2 is not { } core)
            throw new InvalidOperationException("The panel has no live browser.");
        return core;
    }
}
