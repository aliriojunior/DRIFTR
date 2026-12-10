namespace PokeQuad.Resources;

/// <summary>What kind of browser process a PID is (from the WebView2 runtime), or the DRIFTR host itself.</summary>
public enum MonitoredProcessKind
{
    Host,
    Browser,
    Renderer,
    Gpu,
    Utility,
    Other,
    SandboxHelper,
    PpapiPlugin,
    PpapiBroker
}

/// <summary>A process DRIFTR owns. <see cref="EnvironmentKey"/> is null for the host process.</summary>
public sealed record MonitoredProcess(int ProcessId, MonitoredProcessKind Kind, string? EnvironmentKey, Guid? EnvironmentId = null,
    long? ObservedBeforeFileTime = null);

/// <summary>
/// One process's counters. <see cref="CreationTime"/> (FILETIME ticks) identifies the process instance, so a
/// reused PID is never mistaken for the process seen in the previous sample.
/// </summary>
public sealed record ProcessCounters(
    long? PrivateCommitBytes,
    long? PrivateWorkingSetBytes,
    long CreationTime,
    TimeSpan CpuTime);

/// <summary>System-wide memory. Physical RAM and commit (RAM + page file) are different limits.</summary>
public sealed record SystemMemoryInfo(
    long TotalPhysicalBytes,
    long AvailablePhysicalBytes,
    long CommitChargeBytes,
    long CommitLimitBytes,
    int MemoryLoadPercent,
    bool LowMemorySignalled,
    bool PhysicalAvailable = true,
    bool CommitAvailable = true,
    bool LowMemorySignalAvailable = true);

public enum MemoryPressure
{
    Normal,
    Elevated,
    High
}

public interface IMonitoredProcessSource
{
    // Every process DRIFTR owns right now. May throw; the sampler contains it.
    IReadOnlyList<MonitoredProcess> Discover();
}

public interface IProcessCounterReader
{
    // Null when the process exited or its information is not accessible.
    ProcessCounters? TryRead(int processId);
}

public interface ISystemMemoryReader
{
    SystemMemoryInfo? TryRead();
}

/// <summary>A WebView2 runtime process and its parent PID from a read-only process snapshot.</summary>
public sealed record ProcessTreeEntry(int ProcessId, int ParentProcessId);

public interface IProcessTreeReader
{
    // WebView2 runtime processes only; null when the snapshot failed. May throw; the sampler contains it.
    IReadOnlyList<ProcessTreeEntry>? TryReadTree();
}

/// <summary>Per-environment totals. Overhead is the browser, GPU and utility processes shared by its sessions.</summary>
public sealed record EnvironmentResources(
    string EnvironmentKey,
    int Sessions,
    int Processes,
    long SharedOverheadCommitBytes,
    long RendererCommitBytes,
    // (overhead + renderers) / sessions. An estimate, never a measured per-profile value.
    long EstimatedCommitPerSessionBytes);

public enum SampleStatus
{
    Complete,
    // Some processes' memory could not be read (exited between discovery and reading, or access denied), or a browser
    // group could not be discovered. Memory counters only; CPU coverage is in Attribution.Application.CpuPercentOfMachine.
    Partial,
    // Discovery failed; totals are not meaningful.
    Failed
}

public sealed record ResourceSnapshot(
    DateTimeOffset At,
    SampleStatus Status,
    string? FailureType,
    int Processes,
    int InaccessibleProcesses,
    IReadOnlyDictionary<MonitoredProcessKind, int> ProcessesByKind,
    // Legacy rollups for the sidebar and diagnostic callers. Use Attribution for quality and availability.
    long PrivateCommitBytes,
    // The part of private memory in physical RAM now.
    long PrivateWorkingSetBytes,
    long HostPrivateCommitBytes,
    // Percent of the whole machine (all logical processors) since the previous sample; null on the first. A legacy
    // rollup: when only some processes have a CPU delta it is their partial sum. Attribution carries the quality.
    double? CpuPercentOfMachine,
    IReadOnlyList<EnvironmentResources> Environments,
    SystemMemoryInfo? System,
    // Null when Windows memory telemetry is unavailable: unknown pressure is never reported as Normal.
    MemoryPressure? Pressure,
    Sessions.SessionCounts? Sessions,
    TimeSpan SamplingCost)
{
    public AttributedResourceSnapshot? Attribution { get; init; }
}

public interface IResourceTopologySource : IMonitoredProcessSource
{
    (IReadOnlyList<MonitoredProcess> Processes, ResourceTopology Topology) DiscoverTopology();
}

public sealed record ResourceDiscovery(
    IReadOnlyList<MonitoredProcess>? Processes, string? Failure, Sessions.SessionCounts? Counts,
    IReadOnlyDictionary<string, int> ByEnvironment, ResourceTopology? Topology, DateTimeOffset StartedAt, TimeSpan Cost);

/// <summary>Discovery runs on the source's owning thread. Counter measurement is single-flight on a worker.</summary>
public sealed class ResourceSampler
{
    private readonly IMonitoredProcessSource _source;
    private readonly IProcessCounterReader _reader;
    private readonly ISystemMemoryReader? _system;
    private readonly Func<Sessions.SessionCounts?>? _sessions;
    private readonly Func<IReadOnlyDictionary<string, int>>? _sessionsByEnvironment;
    private readonly Func<DateTimeOffset> _clock;
    private readonly bool _useMonotonicClock;
    private readonly int _logicalProcessors;
    private readonly IProcessTreeReader? _tree;
    private Dictionary<int, (long CreationTime, TimeSpan Cpu)> _previous = [];
    private DateTimeOffset? _previousAt;
    private long _previousTimestamp;

    /// <summary>Steady-state census cadence (owner decision, Phase 5D.2). The primary snapshot interval is unchanged.</summary>
    public static readonly TimeSpan DefaultCensusInterval = TimeSpan.FromSeconds(30);
    private readonly TimeSpan _censusInterval;
    // Census state. Touched only by Measure, which the monitor runs single-flight; committed only after the last
    // cancellation check, so a cancelled sample never replaces the cached census.
    private ResourceProcessCensus? _census;
    private string? _censusTopology;
    private string? _lastTopology;
    private DateTimeOffset? _censusAt;
    private long _censusTimestamp;
    private Dictionary<int, (long CreationTime, TimeSpan Cpu)> _censusPrevious = [];

    /// <summary>Census runs committed so far (a cancelled sample's census does not count).</summary>
    public long CensusRuns { get; private set; }

    public ResourceSampler(IMonitoredProcessSource source, IProcessCounterReader reader, ISystemMemoryReader? system = null,
        Func<Sessions.SessionCounts?>? sessions = null, Func<IReadOnlyDictionary<string, int>>? sessionsByEnvironment = null,
        Func<DateTimeOffset>? clock = null, int? logicalProcessors = null, IProcessTreeReader? processTree = null,
        TimeSpan? censusInterval = null)
    {
        if (censusInterval < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(censusInterval));
        _censusInterval = censusInterval ?? DefaultCensusInterval;
        _tree = processTree;
        _source = source;
        _reader = reader;
        _system = system;
        _sessions = sessions;
        _sessionsByEnvironment = sessionsByEnvironment;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _useMonotonicClock = clock is null;
        _logicalProcessors = Math.Max(1, logicalProcessors ?? Environment.ProcessorCount);
    }

    public ResourceSnapshot Sample(CancellationToken cancellationToken = default) => Measure(Discover(), cancellationToken);

    public ResourceDiscovery Discover()
    {
        DateTimeOffset start = _clock();
        long stamp = System.Diagnostics.Stopwatch.GetTimestamp();
        IReadOnlyList<MonitoredProcess>? processes = null;
        ResourceTopology? topology = null;
        string? failure = null;
        try
        {
            if (_source is IResourceTopologySource attributed)
                (processes, topology) = attributed.DiscoverTopology();
            else
                processes = _source.Discover().ToArray();
        }
        catch (Exception exception) { failure = exception.GetType().Name; }

        IReadOnlyDictionary<string, int> environmentCounts = SafeRead(_sessionsByEnvironment) ?? EmptyCounts;
        return new(processes, failure, SafeRead(_sessions), environmentCounts, topology, start,
            System.Diagnostics.Stopwatch.GetElapsedTime(stamp));
    }

    public ResourceSnapshot Measure(ResourceDiscovery discovery, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        long stamp = System.Diagnostics.Stopwatch.GetTimestamp();
        DateTimeOffset now = _clock();
        TimeSpan interval = _previousAt is not DateTimeOffset previousAt ? TimeSpan.Zero
            : _useMonotonicClock ? System.Diagnostics.Stopwatch.GetElapsedTime(_previousTimestamp, stamp) : now - previousAt;
        SystemMemoryInfo? system = _system is null ? null : SafeRead(_system.TryRead);
        var current = new Dictionary<int, (long CreationTime, TimeSpan Cpu)>();
        var readings = new List<(ResourceProcessRow Row, Guid[] Claims)>();
        var legacyRows = new List<(string Key, MonitoredProcessKind Kind, long Commit)>();

        var owners = discovery.Topology?.Sessions.Where(owner => owner.EnvironmentId.HasValue)
            .ToLookup(owner => owner.EnvironmentId!.Value);
        var environments = discovery.Topology?.Environments.ToDictionary(env => env.EnvironmentId);
        int inaccessible = 0;
        foreach (var pid in (discovery.Processes ?? []).Where(process => process.ProcessId > 0).GroupBy(process => process.ProcessId))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var host = pid.FirstOrDefault(process => process.Kind == MonitoredProcessKind.Host && process.EnvironmentId is null);
            var claims = pid.Where(process => process.EnvironmentId.HasValue)
                .Select(process => process.EnvironmentId!.Value).Distinct().ToArray();
            Guid? environmentId = host is null && claims.Length == 1 && pid.All(process => process.EnvironmentId == claims[0])
                ? claims[0] : null;
            var kind = host is not null ? MonitoredProcessKind.Host
                : pid.All(process => process.Kind == pid.First().Kind) ? pid.First().Kind : MonitoredProcessKind.Other;
            var ownership = ResourceOwnership.Unattributed;
            if (host is not null) ownership = ResourceOwnership.Host;
            else if (claims.Length > 1) ownership = ResourceOwnership.Shared;
            else if (environmentId is Guid id && environments?.GetValueOrDefault(id) is ResourceEnvironmentDiscovery env)
                ownership = ResourceAttribution.OwnershipOf(env, owners![id]);

            long? observedBefore = pid.Min(process => process.ObservedBeforeFileTime);
            ProcessCounters? counters = SafeRead(() => _reader.TryRead(pid.Key));
            var readStatus = ProcessReadStatus.Unavailable;
            if (counters is { CreationTime: > 0 })
                readStatus = counters.CreationTime > observedBefore ? ProcessReadStatus.Replaced : ProcessReadStatus.Read;
            if (readStatus != ProcessReadStatus.Read)
            {
                inaccessible++;
                counters = null;
            }

            long? ws = Nonnegative(counters?.PrivateWorkingSetBytes);
            long? commit = Nonnegative(counters?.PrivateCommitBytes);
            double? cpu = null;
            if (counters is not null && counters.CpuTime >= TimeSpan.Zero)
            {
                current[pid.Key] = (counters.CreationTime, counters.CpuTime);
                cpu = CpuOf(pid.Key, counters, interval);
            }
            readings.Add((new(pid.Key, counters?.CreationTime, kind, ownership, environmentId,
                ws.HasValue ? WorkingSetCounter.PrivateWorkingSet : WorkingSetCounter.Unavailable, readStatus, ws, commit, cpu), claims));
            // The earlier experimental probes also use this isolated legacy rollup with synthetic environment labels.
            if (commit is long bytes && host is null && claims.Length <= 1 && pid.First().EnvironmentKey is string key
                && pid.All(process => process.EnvironmentKey == key))
                legacyRows.Add((key, kind, bytes));
        }

        cancellationToken.ThrowIfCancellationRequested();
        // Census cadence: initial run, then every _censusInterval; an early run once a changed topology has settled
        // (unchanged for one sample), so a startup batch triggers one census instead of one per environment.
        string? topology = discovery.Processes is null ? null : TopologyOf(discovery, readings);
        ResourceProcessCensus? census = null;
        CensusFreshness freshness = CensusFreshness.NotConfigured;
        Dictionary<int, (long CreationTime, TimeSpan Cpu)>? censusCurrent = null;
        if (_tree is not null)
        {
            TimeSpan sinceCensus = _censusAt is not DateTimeOffset censusAt ? TimeSpan.Zero
                : _useMonotonicClock ? System.Diagnostics.Stopwatch.GetElapsedTime(_censusTimestamp, stamp) : now - censusAt;
            bool changed = _census is not null && topology != _censusTopology;
            bool settled = topology is not null && topology == _lastTopology;
            if (topology is not null && (_census is null || sinceCensus >= _censusInterval || changed && settled))
            {
                censusCurrent = [];
                census = Census(discovery, readings, censusCurrent, sinceCensus, owners, environments, cancellationToken) with
                {
                    MeasuredAt = now, Run = CensusRuns + 1, CpuInterval = _censusAt is null ? null : sinceCensus
                };
                freshness = CensusFreshness.Measured;
            }
            else if (_census is not null)
            {
                // Reused as is: never re-attributed to the current topology or presented as newly measured.
                census = _census;
                freshness = changed || topology is null ? CensusFreshness.Invalidated : CensusFreshness.Cached;
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        AttributedResourceSnapshot attributed = ResourceAttribution.Build(discovery, now, system, readings,
            interval > TimeSpan.Zero ? interval : null, _logicalProcessors, census, freshness);
        cancellationToken.ThrowIfCancellationRequested();
        _previous = current;
        _previousAt = now;
        _previousTimestamp = stamp;
        if (topology is not null) _lastTopology = topology;
        if (freshness == CensusFreshness.Measured)
        {
            _census = census;
            _censusTopology = topology;
            _censusAt = now;
            _censusTimestamp = stamp;
            _censusPrevious = censusCurrent!;
            CensusRuns++;
        }
        var legacyEnvironments = legacyRows.GroupBy(row => row.Key, StringComparer.Ordinal).Select(group =>
        {
            long overhead = group.Where(row => row.Kind != MonitoredProcessKind.Renderer).Sum(row => row.Commit);
            long renderers = group.Where(row => row.Kind == MonitoredProcessKind.Renderer).Sum(row => row.Commit);
            int sessions = discovery.ByEnvironment.GetValueOrDefault(group.Key);
            return new EnvironmentResources(group.Key, sessions, group.Count(), overhead, renderers,
                sessions > 0 ? (overhead + renderers) / sessions : 0);
        }).OrderBy(environment => environment.EnvironmentKey, StringComparer.Ordinal).ToArray();

        ResourceUsage total = attributed.Application;
        SampleStatus status = discovery.Processes is null ? SampleStatus.Failed
            : total.PrivateWorkingSet.Quality != ResourceQuality.Complete || total.PrivateCommit.Quality != ResourceQuality.Complete
                ? SampleStatus.Partial : SampleStatus.Complete;
        return new ResourceSnapshot(now, status, discovery.Failure, total.Processes, inaccessible,
            attributed.Processes.GroupBy(row => row.Kind).ToDictionary(group => group.Key, group => group.Count()),
            total.PrivateCommit.Value ?? 0, total.PrivateWorkingSet.Value ?? 0, attributed.Host.PrivateCommit.Value ?? 0,
            total.CpuPercentOfMachine.Value is double cpuTotal ? Math.Round(cpuTotal, 2) : null,
            legacyEnvironments, system, AvailablePressureOf(system), discovery.Counts,
            System.Diagnostics.Stopwatch.GetElapsedTime(stamp)) { Attribution = attributed };
    }

    // Bounded: a WebView2 environment normally has one helper outside its process list.
    internal const int MaximumAdditionalProcesses = 256;

    /// <summary>
    /// Walks the host's verified WebView2 process tree on the worker thread. A descendant counts only when its parent is
    /// a verified instance (the host or a read WebView2 process), it was created no earlier than that parent (a reused
    /// parent PID is newer than its supposed child) and before discovery started (otherwise WebView2 could not have
    /// listed it). Nothing else is attributed.
    /// </summary>
    private ResourceProcessCensus Census(ResourceDiscovery discovery, List<(ResourceProcessRow Row, Guid[] Claims)> readings,
        Dictionary<int, (long CreationTime, TimeSpan Cpu)> censusCurrent, TimeSpan sinceCensus,
        ILookup<Guid, ResourceSessionOwner>? owners, Dictionary<Guid, ResourceEnvironmentDiscovery>? environments,
        CancellationToken cancellationToken)
    {
        if (_tree is null || discovery.Processes is null) return ResourceProcessCensus.NotConfigured;
        long stamp = System.Diagnostics.Stopwatch.GetTimestamp();
        var verified = new Dictionary<int, (long CreationTime, Guid? Environment)>();
        foreach (var (row, _) in readings)
            if (row.ReadStatus == ProcessReadStatus.Read && row.CreationFileTime is long created)
                verified[row.ProcessId] = (created, row.Kind == MonitoredProcessKind.Host ? null : row.EnvironmentId);
        int sdk = readings.Count(reading => reading.Row.Kind != MonitoredProcessKind.Host && reading.Row.ReadStatus == ProcessReadStatus.Read);
        int? hostPid = readings.Select(reading => reading.Row).FirstOrDefault(row => row.Kind == MonitoredProcessKind.Host)?.ProcessId;

        IReadOnlyList<ProcessTreeEntry>? tree = SafeRead(_tree.TryReadTree);
        if (tree is null || hostPid is null)
            return new(ProcessCensusStatus.Failed, sdk, 0, 0, 0, ResourceAttribution.Sum([], false), [],
                System.Diagnostics.Stopwatch.GetElapsedTime(stamp));

        var children = tree.Where(entry => entry.ProcessId != entry.ParentProcessId).ToLookup(entry => entry.ParentProcessId);
        var reported = readings.Select(reading => reading.Row.ProcessId).ToHashSet();
        var reachable = new HashSet<int> { hostPid.Value };
        for (var walk = new Queue<int>([hostPid.Value]); walk.Count > 0;)
            foreach (ProcessTreeEntry child in children[walk.Dequeue()])
                if (reachable.Add(child.ProcessId)) walk.Enqueue(child.ProcessId);
        int inTree = readings.Count(reading => reading.Row.Kind != MonitoredProcessKind.Host
            && reading.Row.ReadStatus == ProcessReadStatus.Read && reachable.Contains(reading.Row.ProcessId));

        long discoveryStart = discovery.StartedAt.UtcDateTime.ToFileTimeUtc();
        var additional = new List<ResourceProcessRow>();
        int late = 0, unverified = 0;
        var visited = new HashSet<int>(verified.Keys);
        var queue = new Queue<int>(verified.Keys);
        while (queue.Count > 0 && additional.Count < MaximumAdditionalProcesses)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int parent = queue.Dequeue();
            (long parentCreated, Guid? environmentId) = verified[parent];
            foreach (ProcessTreeEntry child in children[parent])
            {
                if (additional.Count >= MaximumAdditionalProcesses) break;
                if (reported.Contains(child.ProcessId) || !visited.Add(child.ProcessId)) continue;
                ProcessCounters? counters = SafeRead(() => _reader.TryRead(child.ProcessId));
                if (counters is not { CreationTime: > 0 } || counters.CreationTime < parentCreated) { unverified++; continue; }
                if (counters.CreationTime >= discoveryStart) { late++; continue; }
                ResourceOwnership ownership = environmentId is Guid id && environments?.GetValueOrDefault(id) is ResourceEnvironmentDiscovery env
                    ? ResourceAttribution.OwnershipOf(env, owners![id]) : ResourceOwnership.Unattributed;
                long? ws = Nonnegative(counters.PrivateWorkingSetBytes);
                double? cpu = null;
                if (counters.CpuTime >= TimeSpan.Zero)
                {
                    // Census CPU is the average since the previous census (its own window, not the 5 s sample's).
                    censusCurrent[child.ProcessId] = (counters.CreationTime, counters.CpuTime);
                    cpu = CpuDelta(_censusPrevious, _censusAt, child.ProcessId, counters, sinceCensus, _logicalProcessors);
                }
                additional.Add(new(child.ProcessId, counters.CreationTime, MonitoredProcessKind.Other, ownership, environmentId,
                    ws.HasValue ? WorkingSetCounter.PrivateWorkingSet : WorkingSetCounter.Unavailable, ProcessReadStatus.Read,
                    ws, Nonnegative(counters.PrivateCommitBytes), cpu));
                verified[child.ProcessId] = (counters.CreationTime, environmentId);
                queue.Enqueue(child.ProcessId);
            }
        }

        return new(ProcessCensusStatus.Completed, sdk, inTree, late, unverified,
            ResourceAttribution.Sum(additional, true), [.. additional], System.Diagnostics.Stopwatch.GetElapsedTime(stamp));
    }

    private double? CpuOf(int pid, ProcessCounters counters, TimeSpan interval) =>
        CpuDelta(_previous, _previousAt, pid, counters, interval, _logicalProcessors);

    // A delta needs the same instance (PID and creation time) in the previous reading, or an instance created after it.
    private static double? CpuDelta(Dictionary<int, (long CreationTime, TimeSpan Cpu)> previousReadings, DateTimeOffset? previousAt,
        int pid, ProcessCounters counters, TimeSpan interval, int logicalProcessors)
    {
        if (interval <= TimeSpan.Zero || previousAt is not DateTimeOffset at) return null;
        TimeSpan delta;
        if (previousReadings.TryGetValue(pid, out var previous) && previous.CreationTime == counters.CreationTime)
            delta = counters.CpuTime - previous.Cpu;
        else if (counters.CreationTime > at.UtcDateTime.ToFileTimeUtc())
            delta = counters.CpuTime;
        else
            return null;

        double utilization = delta.TotalSeconds / (interval.TotalSeconds * logicalProcessors) * 100;
        return utilization is >= 0 and <= 100 ? utilization : null;
    }

    /// <summary>
    /// The browser topology a census depends on: every environment (and whether its list was read) and every verified
    /// host or browser-process instance (PID and creation time). Creation, retirement, replacement or a fault changes it.
    /// Renderer churn does not: helpers outside WebView2's lists hang off browser processes.
    /// </summary>
    internal static string TopologyOf(ResourceDiscovery discovery, IEnumerable<(ResourceProcessRow Row, Guid[] Claims)> readings)
    {
        var parts = new List<string>();
        foreach (ResourceEnvironmentDiscovery environment in discovery.Topology?.Environments ?? [])
            parts.Add($"e{environment.EnvironmentId:N}{(environment.Discovered ? "" : "!")}");
        foreach (var (row, _) in readings)
            if (row.Kind is MonitoredProcessKind.Host or MonitoredProcessKind.Browser && row.ReadStatus == ProcessReadStatus.Read)
                parts.Add($"p{row.ProcessId}:{row.CreationFileTime}");
        parts.Sort(StringComparer.Ordinal);
        return string.Join('|', parts);
    }

    private static long? Nonnegative(long? value) => value >= 0 ? value : null;

    /// <summary>Legacy: maps unknown pressure to Normal. Never use it for decisions; use <see cref="AvailablePressureOf"/>.</summary>
    [Obsolete("Unknown memory pressure maps to Normal here. Use AvailablePressureOf, which returns null when telemetry is unavailable.")]
    public static MemoryPressure PressureOf(SystemMemoryInfo? system) =>
        AvailablePressureOf(system) ?? MemoryPressure.Normal;

    public static MemoryPressure? AvailablePressureOf(SystemMemoryInfo? system)
    {
        if (system is null) return null;
        double commit = system.CommitAvailable && system.CommitLimitBytes > 0
            ? (double)system.CommitChargeBytes / system.CommitLimitBytes : 0;
        int ram = system.PhysicalAvailable ? system.MemoryLoadPercent : 0;
        if (system.LowMemorySignalled || ram >= 90 || commit >= 0.90) return MemoryPressure.High;
        if (ram >= 80 || commit >= 0.80) return MemoryPressure.Elevated;
        return system.PhysicalAvailable && system.CommitAvailable ? MemoryPressure.Normal : null;
    }

    private static T? SafeRead<T>(Func<T?>? read) where T : class
    {
        try { return read?.Invoke(); }
        catch (Exception) { return null; }
    }

    private static readonly IReadOnlyDictionary<string, int> EmptyCounts = new Dictionary<string, int>();
}
