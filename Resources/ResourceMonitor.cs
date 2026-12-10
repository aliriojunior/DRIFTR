using System.Collections.Immutable;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using PokeQuad.Sessions;

namespace PokeQuad.Resources;

/// <summary>Discovers only the current window's host and leased WebView2 groups on the owning dispatcher.</summary>
public sealed class WebView2ProcessSource(BrowserEnvironmentPool<CoreWebView2Environment> pool, bool includeHost = true,
    SessionServices? services = null) : IResourceTopologySource
{
    public IReadOnlyList<MonitoredProcess> Discover() => DiscoverTopology().Processes;

    public (IReadOnlyList<MonitoredProcess> Processes, ResourceTopology Topology) DiscoverTopology()
    {
        services?.Sessions.VerifyAccess();
        var result = new List<MonitoredProcess>();
        var discovered = ImmutableArray.CreateBuilder<ResourceEnvironmentDiscovery>();
        var owners = ImmutableArray.CreateBuilder<ResourceSessionOwner>();
        if (includeHost) result.Add(new(Environment.ProcessId, MonitoredProcessKind.Host, null));

        if (services is not null)
        {
            foreach (SessionHandle session in services.Sessions.ActiveSessions)
            {
                var lease = services.Workspace?.Orchestrator.LeaseOf(session.Profile.Id);
                owners.Add(new(session.Profile.Id, session.Profile.GameId, session.Id,
                    lease is { IsReleased: false } ? lease.Id : null, session.State, session.Presence,
                    session.Profile.Storage is SharedEnvironmentStorage));
            }
        }

        foreach (PooledEnvironment<CoreWebView2Environment> pooled in pool.Snapshot())
        {
            long before = DateTime.UtcNow.ToFileTimeUtc();
            var group = new List<MonitoredProcess>();
            string? failure = null;
            try
            {
                // Even property access on process-info entries is part of the dispatcher-owned SDK call.
                foreach (CoreWebView2ProcessInfo info in pooled.Environment.GetProcessInfos())
                {
                    if (info.ProcessId <= 0) continue;
                    group.Add(new(info.ProcessId, KindOf(info.Kind), services is null ? pooled.Key : null, pooled.Id, before));
                }
                result.AddRange(group);
            }
            catch (Exception exception) { failure = exception.GetType().Name; }
            // A successful read with no processes (for example after the browser process exited) is still a discovery.
            discovered.Add(new(pooled.Id, pooled.Leases, failure is null, failure));
        }

        return (result, new(discovered.ToImmutable(), owners.ToImmutable(), services?.ProcessFailures.Snapshot() ?? []));
    }

    public static MonitoredProcessKind KindOf(CoreWebView2ProcessKind kind) => kind switch
    {
        CoreWebView2ProcessKind.Browser => MonitoredProcessKind.Browser,
        CoreWebView2ProcessKind.Renderer => MonitoredProcessKind.Renderer,
        CoreWebView2ProcessKind.Gpu => MonitoredProcessKind.Gpu,
        CoreWebView2ProcessKind.Utility => MonitoredProcessKind.Utility,
        CoreWebView2ProcessKind.SandboxHelper => MonitoredProcessKind.SandboxHelper,
        CoreWebView2ProcessKind.PpapiPlugin => MonitoredProcessKind.PpapiPlugin,
        CoreWebView2ProcessKind.PpapiBroker => MonitoredProcessKind.PpapiBroker,
        _ => MonitoredProcessKind.Other
    };
}

/// <summary>Read and subscribe on the owning dispatcher. Retained snapshots are safe to inspect elsewhere.</summary>
public interface IResourceSnapshotFeed
{
    ResourceSnapshot? Latest { get; }
    /// <summary>The newest snapshots, oldest first (bounded).</summary>
    IReadOnlyList<ResourceSnapshot> History { get; }
    /// <summary>Contained monitoring faults (a throwing subscriber or a failed measurement), bounded and coalesced.</summary>
    IReadOnlyList<ResourceMonitorFault> Faults { get; }
    /// <summary>
    /// Raised on the owning dispatcher. Each subscriber is isolated: an exception is recorded in <see cref="Faults"/>
    /// and the remaining subscribers still receive the snapshot.
    /// </summary>
    event EventHandler<ResourceSnapshot>? Sampled;
    /// <summary>
    /// Raised on the owning dispatcher at the start of every monitor interval, before sampling, and isolated like
    /// <see cref="Sampled"/>. Consumers use it to label figures out of date when samples stop arriving, without a timer.
    /// </summary>
    event EventHandler? Ticked;
}

public enum ResourceMonitorFaultSource { Measurement, SampledSubscriber, TickedSubscriber }

/// <summary>
/// One contained fault, coalesced by source, handler and exception type. Only type and method names are kept: no
/// exception message, stack trace or snapshot content.
/// </summary>
public sealed record ResourceMonitorFault(
    ResourceMonitorFaultSource Source, string Handler, string ExceptionType,
    DateTimeOffset FirstAt, DateTimeOffset LastAt, int Occurrences);

/// <summary>Single-flight dispatcher discovery and cancellable worker counter reads with finite history.</summary>
public sealed class ResourceMonitor : IResourceSnapshotFeed, IDisposable
{
    public static readonly TimeSpan MinimumInterval = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan MaximumInterval = TimeSpan.FromMinutes(5);

    private readonly ResourceSampler _sampler;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _timer;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Queue<ResourceSnapshot> _history = new();
    private readonly int _historyLimit;
    private bool _busy;
    private bool _disposed;

    public ResourceMonitor(ResourceSampler sampler, Dispatcher dispatcher, TimeSpan interval, int historyLimit = 120)
    {
        if (interval < MinimumInterval || interval > MaximumInterval) throw new ArgumentOutOfRangeException(nameof(interval));
        _sampler = sampler;
        _dispatcher = dispatcher;
        _historyLimit = Math.Max(1, historyLimit);
        _timer = new DispatcherTimer(interval, DispatcherPriority.Background, OnTick, dispatcher);
        _timer.Stop();
    }

    // The only async void entry point. Everything it awaits contains its own exceptions; this is the last boundary so a
    // monitoring defect can never terminate the application.
    private async void OnTick(object? sender, EventArgs e)
    {
        try
        {
            Notify(Ticked, EventArgs.Empty, ResourceMonitorFaultSource.TickedSubscriber);
            await SampleAsync();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            RecordFault(ResourceMonitorFaultSource.Measurement, "ResourceMonitor.OnTick", exception);
        }
    }

    public TimeSpan Interval => _timer.Interval;
    public bool IsRunning => _timer.IsEnabled;
    public IReadOnlyList<ResourceSnapshot> History => _history.ToArray();

    public const int FaultCapacity = 16;
    private readonly object _faultLock = new();
    private readonly List<ResourceMonitorFault> _faults = [];
    public IReadOnlyList<ResourceMonitorFault> Faults { get { lock (_faultLock) return _faults.ToArray(); } }
    /// <summary>Faults not recorded because <see cref="FaultCapacity"/> distinct entries already exist.</summary>
    public int DroppedFaults { get; private set; }
    public ResourceSnapshot? Latest { get; private set; }
    public event EventHandler<ResourceSnapshot>? Sampled;
    public event EventHandler? Ticked;
    /// <summary>Current handler counts (probe and test evidence that consumers do not accumulate subscriptions).</summary>
    internal (int Sampled, int Ticked) SubscriberCounts =>
        (Sampled?.GetInvocationList().Length ?? 0, Ticked?.GetInvocationList().Length ?? 0);

    public void Start()
    {
        _dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(_disposed, this);
        _timer.Start();
    }

    public void Stop()
    {
        _dispatcher.VerifyAccess();
        _timer.Stop();
    }

    public bool IsSampling => _busy;
    public int SkippedTicks { get; private set; }

    public async Task<ResourceSnapshot?> SampleAsync()
    {
        _dispatcher.VerifyAccess();
        if (_busy || _disposed) { SkippedTicks++; return null; }
        _busy = true;
        CancellationToken cancellation = _shutdown.Token;
        try
        {
            ResourceDiscovery work = _sampler.Discover();
            ResourceSnapshot snapshot = await Task.Run(() => _sampler.Measure(work, cancellation));
            if (cancellation.IsCancellationRequested || _dispatcher.HasShutdownStarted) return null;
            return _dispatcher.CheckAccess() ? Publish(snapshot)
                : await _dispatcher.InvokeAsync(() => Publish(snapshot), DispatcherPriority.Background, cancellation);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested || _dispatcher.HasShutdownStarted)
        {
            return null;
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            // A measurement defect skips this sample; the next tick tries again. Recorded, never rethrown into the timer.
            RecordFault(ResourceMonitorFaultSource.Measurement, "ResourceSampler", exception);
            return null;
        }
        finally
        {
            if (_dispatcher.CheckAccess()) _busy = false;
            else if (!_dispatcher.HasShutdownStarted && !cancellation.IsCancellationRequested)
            {
                try { await _dispatcher.InvokeAsync(() => _busy = false); }
                catch (OperationCanceledException) when (_dispatcher.HasShutdownStarted) { }
            }
        }
    }

    private ResourceSnapshot? Publish(ResourceSnapshot snapshot)
    {
        if (_disposed) return null;
        Latest = snapshot;
        _history.Enqueue(snapshot);
        while (_history.Count > _historyLimit) _history.Dequeue();
        Notify(Sampled, snapshot, ResourceMonitorFaultSource.SampledSubscriber);
        return snapshot;
    }

    // Each subscriber runs in isolation on the dispatcher. Disposal during notification stops the remaining calls.
    private void Notify<T>(EventHandler<T>? handlers, T args, ResourceMonitorFaultSource source)
    {
        if (handlers is null) return;
        foreach (EventHandler<T> handler in handlers.GetInvocationList().Cast<EventHandler<T>>())
        {
            if (_disposed) return;
            try { handler(this, args); }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                RecordFault(source, $"{handler.Method.DeclaringType?.Name}.{handler.Method.Name}", exception);
            }
        }
    }

    private void Notify(EventHandler? handlers, EventArgs args, ResourceMonitorFaultSource source)
    {
        if (handlers is null) return;
        foreach (EventHandler handler in handlers.GetInvocationList().Cast<EventHandler>())
        {
            if (_disposed) return;
            try { handler(this, args); }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                RecordFault(source, $"{handler.Method.DeclaringType?.Name}.{handler.Method.Name}", exception);
            }
        }
    }

    private void RecordFault(ResourceMonitorFaultSource source, string handler, Exception exception)
    {
        string type = exception.GetType().Name;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        bool first;
        lock (_faultLock)
        {
            int index = _faults.FindIndex(fault => fault.Source == source && fault.Handler == handler && fault.ExceptionType == type);
            first = index < 0;
            if (!first)
                _faults[index] = _faults[index] with { LastAt = now, Occurrences = _faults[index].Occurrences + 1 };
            else if (_faults.Count < FaultCapacity)
                _faults.Add(new(source, handler, type, now, now, 1));
            else
            {
                DroppedFaults++;
                return;
            }
        }
        // Once per distinct fault: names only, so repeated failures never grow a log.
        if (first) System.Diagnostics.Trace.TraceWarning($"DRIFTR resource monitor contained {type} from {source} {handler}.");
    }

    public void Dispose()
    {
        _dispatcher.VerifyAccess();
        if (_disposed) return;
        _disposed = true;
        _busy = false;
        _timer.Stop();
        _shutdown.Cancel();
        _shutdown.Dispose();
        _history.Clear();
        Latest = null;
        Sampled = null;
        Ticked = null;
    }
}
