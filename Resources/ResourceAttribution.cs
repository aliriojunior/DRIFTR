using System.Collections.Immutable;
using PokeQuad.Sessions;

namespace PokeQuad.Resources;

public enum ResourceOwnership { Host, Account, Shared, Unattributed }
public enum ResourceQuality { Complete, Partial, Unavailable }
public enum WorkingSetCounter { Unavailable, PrivateWorkingSet }
public enum ProcessReadStatus { Unavailable, Replaced, Read }

public readonly record struct ResourceMetric<T>(T? Value, int Measured, int Observed, ResourceQuality Quality)
    where T : struct;

// A partial value is the sum of the measured subset. Empty, complete scopes have zero usage.
public sealed record ResourceUsage(
    int Processes, int BrowserProcesses,
    ResourceMetric<long> PrivateWorkingSet, ResourceMetric<long> PrivateCommit,
    ResourceMetric<double> CpuPercentOfMachine);

public sealed record ResourceSessionOwner(
    string ProfileId, string GameId, Guid SessionId, Guid? EnvironmentId,
    SessionState State, SessionPresence Presence, bool SharedStorage);

/// <summary>
/// One pooled browser environment at discovery time. <see cref="Discovered"/> is true when WebView2's process list for
/// the environment was read successfully, including an empty list (a faulted or stopping browser can legitimately have
/// no live processes). It is false only when the read failed; <see cref="FailureType"/> then names the exception type.
/// </summary>
public sealed record ResourceEnvironmentDiscovery(Guid EnvironmentId, int LeaseCount, bool Discovered, string? FailureType = null);

/// <summary>
/// What the snapshot's discovery covered. Application-level only: account and game quality are decided from each
/// account's own environment, so one failed or empty environment never lowers unrelated accounts.
/// </summary>
public sealed record ResourceCoverage(
    bool DiscoverySucceeded, int Environments, int EnvironmentsEnumerated, int EnvironmentsEmpty,
    int RunningSessions, int RunningSessionsWithoutEnvironment)
{
    public int EnvironmentsFailed => Environments - EnvironmentsEnumerated;
    public bool IsComplete => DiscoverySucceeded && EnvironmentsFailed == 0 && RunningSessionsWithoutEnvironment == 0;
}

public enum ProcessCensusStatus { NotConfigured, Completed, Failed }

/// <summary>
/// How the census attached to a snapshot relates to that snapshot (Phase 5D.2 cadence). In steady state the census runs
/// at most every <see cref="ResourceSampler.DefaultCensusInterval"/>, so most snapshots carry an earlier result.
/// </summary>
public enum CensusFreshness
{
    /// <summary>No process-tree reader, or no census has run yet.</summary>
    NotConfigured,
    /// <summary>The census ran for this snapshot.</summary>
    Measured,
    /// <summary>An earlier census whose browser topology is unchanged. Its figures are as of <see cref="ResourceProcessCensus.MeasuredAt"/>.</summary>
    Cached,
    /// <summary>
    /// An earlier census whose topology has since changed: a browser environment was created, retired, replaced or
    /// faulted, or discovery failed. Kept for reference only; a refresh is pending.
    /// </summary>
    Invalidated
}

/// <summary>
/// An independent, read-only cross-check of WebView2's process lists against the host's verified process tree.
/// <para><see cref="SdkProcesses"/>: browser processes WebView2 reported and whose instance was verified.
/// <see cref="SdkProcessesInTree"/>: of those, how many the process tree reached from the host.
/// <see cref="AdditionalRows"/>: verified WebView2 descendants WebView2 did not report (PID, creation time and parent
/// checked). They are measured but are not part of the application, account or game totals.
/// <see cref="ExcludedAfterDiscovery"/>: descendants created after discovery started (a sampling race, skipped).
/// <see cref="Unverified"/>: descendants whose instance could not be tied to a verified parent (exited, PID reuse,
/// inaccessible); never attributed.</para>
/// </summary>
public sealed record ResourceProcessCensus(
    ProcessCensusStatus Status, int SdkProcesses, int SdkProcessesInTree, int ExcludedAfterDiscovery, int Unverified,
    ResourceUsage Additional, ImmutableArray<ResourceProcessRow> AdditionalRows, TimeSpan Cost)
{
    public static ResourceProcessCensus NotConfigured { get; } = new(ProcessCensusStatus.NotConfigured, 0, 0, 0, 0,
        ResourceAttribution.Sum([], false), [], TimeSpan.Zero);

    /// <summary>When this census ran (the measurement time of the snapshot it ran for); null when it never ran.</summary>
    public DateTimeOffset? MeasuredAt { get; init; }
    /// <summary>1-based run number within the sampler's lifetime; 0 when it never ran.</summary>
    public long Run { get; init; }
    /// <summary>The CPU window of <see cref="AdditionalRows"/>: the time since the previous census. Null on the first run.</summary>
    public TimeSpan? CpuInterval { get; init; }
}
public sealed record ResourceTopology(
    ImmutableArray<ResourceEnvironmentDiscovery> Environments,
    ImmutableArray<ResourceSessionOwner> Sessions,
    ImmutableArray<BrowserProcessFailure> RecentFailures);

public readonly record struct RunningResourceSessions(int Running, int Visible, int Background)
{
    internal static RunningResourceSessions Count(IEnumerable<ResourceSessionOwner> sessions)
    {
        int visible = 0, background = 0;
        foreach (ResourceSessionOwner session in sessions)
        {
            if (session.State != SessionState.Running) continue;
            if (session.Presence == SessionPresence.Visible) visible++;
            else background++;
        }
        return new(visible + background, visible, background);
    }
}

public sealed record ResourceProcessRow(
    int ProcessId, long? CreationFileTime, MonitoredProcessKind Kind, ResourceOwnership Ownership,
    Guid? EnvironmentId, WorkingSetCounter WorkingSetCounter, ProcessReadStatus ReadStatus,
    long? PrivateWorkingSetBytes, long? PrivateCommitBytes, double? CpuPercentOfMachine);

public sealed record ResourceAccountRow(
    ResourceSessionOwner Session, ResourceUsage Usage, ResourceQuality AttributionQuality);

public sealed record ResourceGameRow(
    string GameId, RunningResourceSessions Sessions, ResourceUsage Usage, ResourceQuality AttributionQuality);

public sealed record ResourceEnvironmentRow(
    ResourceEnvironmentDiscovery Environment, ImmutableArray<Guid> SessionIds,
    ResourceOwnership Ownership, ResourceUsage Usage, int OverlappingProcesses);

/// <summary>
/// Schema 2 (Phase 5D.1). Totals cover measured DRIFTR processes: the host plus the browser processes WebView2 reports,
/// each counted once. <see cref="Census"/> reports verified helper processes outside WebView2's lists separately.
/// </summary>
public sealed record AttributedResourceSnapshot(
    DateTimeOffset DiscoveryStartedAt, DateTimeOffset MeasuredAt, TimeSpan DiscoveryCost,
    TimeSpan? CpuInterval, int LogicalProcessors,
    ResourceUsage Application, ResourceUsage Host, ResourceUsage Browser, ResourceUsage Shared,
    ResourceUsage Unattributed, RunningResourceSessions Sessions, bool TopologyComplete,
    SystemMemoryInfo? System, MemoryPressure? Pressure,
    ImmutableArray<ResourceEnvironmentRow> Environments, ImmutableArray<ResourceAccountRow> Accounts,
    ImmutableArray<ResourceGameRow> Games, ImmutableArray<ResourceProcessRow> Processes,
    ImmutableArray<BrowserProcessFailure> RecentFailures)
{
    public const int SchemaVersion = 2;

    public ResourceCoverage Coverage { get; init; } = new(false, 0, 0, 0, 0, 0);
    public ResourceProcessCensus Census { get; init; } = ResourceProcessCensus.NotConfigured;
    /// <summary>Whether <see cref="Census"/> was measured for this snapshot or reused. Never infer this from <see cref="MeasuredAt"/>.</summary>
    public CensusFreshness CensusFreshness { get; init; } = CensusFreshness.NotConfigured;
    /// <summary>Age of <see cref="Census"/> at this snapshot's measurement time; null when no census ran.</summary>
    public TimeSpan? CensusAge => Census.MeasuredAt is DateTimeOffset at ? MeasuredAt - at : null;

    public bool IsFresh(DateTimeOffset now, TimeSpan maxAge) =>
        maxAge >= TimeSpan.Zero && now >= MeasuredAt && now - MeasuredAt <= maxAge;

    /// <summary>True for a user-visible failure of a live generation without confirmed recovery.</summary>
    public bool IsCurrent(BrowserProcessFailure failure) =>
        failure.RecoveredAt is null && failure.Impact != BrowserFailureImpact.Diagnostic && IsLiveGeneration(failure);

    internal bool IsLiveGeneration(BrowserProcessFailure failure) => Accounts.Any(account =>
        account.Session.SessionId == failure.SessionId && account.Session.EnvironmentId == failure.EnvironmentId);

    /// <summary>Unresolved user-visible failures. Recovered, retired and diagnostic incidents remain in the journal.</summary>
    public ImmutableArray<BrowserProcessFailure> CurrentFailures => RecentFailures.Where(IsCurrent).ToImmutableArray();
}

internal static class ResourceAttribution
{
    internal static AttributedResourceSnapshot Build(ResourceDiscovery discovery, DateTimeOffset at,
        SystemMemoryInfo? system, IReadOnlyList<(ResourceProcessRow Row, Guid[] Claims)> readings,
        TimeSpan? cpuInterval, int logicalProcessors, ResourceProcessCensus? census = null,
        CensusFreshness censusFreshness = CensusFreshness.NotConfigured)
    {
        ResourceTopology? topology = discovery.Topology;
        bool discovered = discovery.Processes is not null;
        // Application-level coverage only. Accounts and games below use their own environments.
        bool complete = discovered && (topology is null ||
            (topology.Environments.All(env => env.Discovered)
                && topology.Sessions.All(session => session.State != SessionState.Running ||
                    topology.Environments.Any(env => env.EnvironmentId == session.EnvironmentId))));
        var processes = readings.Select(reading => reading.Row).ToImmutableArray();
        var environments = ImmutableArray.CreateBuilder<ResourceEnvironmentRow>();
        var accounts = ImmutableArray.CreateBuilder<ResourceAccountRow>();
        if (topology is not null)
        {
            var byEnvironment = readings.Where(reading => reading.Row.EnvironmentId.HasValue)
                .ToLookup(reading => reading.Row.EnvironmentId!.Value, reading => reading.Row);
            var owners = topology.Sessions.Where(session => session.EnvironmentId.HasValue)
                .ToLookup(session => session.EnvironmentId!.Value);
            var overlap = new Dictionary<Guid, int>();
            foreach (var reading in readings)
                if (reading.Claims.Length > 1)
                    foreach (Guid claim in reading.Claims) overlap[claim] = overlap.GetValueOrDefault(claim) + 1;

            foreach (ResourceEnvironmentDiscovery environment in topology.Environments)
            {
                Guid id = environment.EnvironmentId;
                int overlapping = overlap.GetValueOrDefault(id);
                ResourceOwnership ownership = OwnershipOf(environment, owners[id]);
                environments.Add(new(environment, owners[id].Select(owner => owner.SessionId).ToImmutableArray(),
                    ownership, Sum(byEnvironment[id], environment.Discovered && overlapping == 0), overlapping));
            }

            var environmentsById = environments.ToDictionary(row => row.Environment.EnvironmentId);
            foreach (ResourceSessionOwner owner in topology.Sessions)
            {
                ResourceEnvironmentRow? env = owner.EnvironmentId is Guid id ? environmentsById.GetValueOrDefault(id) : null;
                bool exclusive = env?.Ownership == ResourceOwnership.Account;
                // Local coverage: this account's own verified environment, read successfully and without overlap.
                // A running session with no discovered processes does not prove zero browser usage; a faulted,
                // starting or stopping session can legitimately have none.
                bool covered = discovered && exclusive && env!.Environment.Discovered && env.OverlappingProcesses == 0
                    && (owner.State != SessionState.Running || env.Usage.Processes > 0);
                var usage = exclusive ? Sum(byEnvironment[env!.Environment.EnvironmentId], covered) : Sum([], false);
                ResourceQuality quality = covered ? ResourceQuality.Complete
                    : usage.Processes > 0 ? ResourceQuality.Partial : ResourceQuality.Unavailable;
                accounts.Add(new(owner, usage, quality));
            }
        }

        var processesByEnvironment = processes.Where(process => process.Ownership == ResourceOwnership.Account)
            .ToLookup(process => process.EnvironmentId);
        var games = accounts.GroupBy(account => account.Session.GameId, StringComparer.Ordinal).Select(group =>
        {
            bool known = group.All(account => account.AttributionQuality == ResourceQuality.Complete);
            ResourceUsage usage = Sum(group.SelectMany(account => processesByEnvironment[account.Session.EnvironmentId]), known);
            return new ResourceGameRow(group.Key, RunningResourceSessions.Count(group.Select(account => account.Session)), usage,
                known ? ResourceQuality.Complete : usage.Processes > 0 ? ResourceQuality.Partial : ResourceQuality.Unavailable);
        }).ToImmutableArray();

        var coverage = new ResourceCoverage(discovered, topology?.Environments.Length ?? 0,
            topology?.Environments.Count(env => env.Discovered) ?? 0,
            environments.Count(row => row.Environment.Discovered && row.Usage.Processes == 0),
            topology?.Sessions.Count(session => session.State == SessionState.Running) ?? 0,
            topology?.Sessions.Count(session => session.State == SessionState.Running &&
                !topology.Environments.Any(env => env.EnvironmentId == session.EnvironmentId)) ?? 0);

        return new(discovery.StartedAt, at, discovery.Cost, cpuInterval, logicalProcessors, Sum(processes, complete),
            Sum(processes.Where(process => process.Ownership == ResourceOwnership.Host), discovery.Processes is not null),
            Sum(processes.Where(process => process.Ownership != ResourceOwnership.Host), complete),
            Sum(processes.Where(process => process.Ownership == ResourceOwnership.Shared), complete),
            Sum(processes.Where(process => process.Ownership == ResourceOwnership.Unattributed), complete),
            RunningResourceSessions.Count(topology is null ? [] : topology.Sessions), topology is not null && complete,
            system, ResourceSampler.AvailablePressureOf(system),
            environments.ToImmutable(), accounts.ToImmutable(), games, processes, topology?.RecentFailures ?? [])
        {
            Coverage = coverage,
            Census = census ?? ResourceProcessCensus.NotConfigured,
            CensusFreshness = census is null ? CensusFreshness.NotConfigured : censusFreshness
        };
    }

    internal static ResourceOwnership OwnershipOf(ResourceEnvironmentDiscovery environment, IEnumerable<ResourceSessionOwner> owners)
    {
        ResourceSessionOwner[] verified = owners.Take(2).ToArray();
        if (environment.LeaseCount > 1 || verified.Length > 1 || verified.Any(owner => owner.SharedStorage))
            return ResourceOwnership.Shared;
        return environment.LeaseCount == 1 && verified.Length == 1
            ? ResourceOwnership.Account : ResourceOwnership.Unattributed;
    }

    internal static ResourceUsage Sum(IEnumerable<ResourceProcessRow> rows, bool scopeComplete)
    {
        int observed = 0, browser = 0, wsRead = 0, commitRead = 0, cpuRead = 0;
        long ws = 0, commit = 0;
        double cpu = 0;
        foreach (ResourceProcessRow row in rows)
        {
            observed++;
            if (row.Kind != MonitoredProcessKind.Host) browser++;
            if (row.PrivateWorkingSetBytes is long workingSet) { ws += workingSet; wsRead++; }
            if (row.PrivateCommitBytes is long privateCommit) { commit += privateCommit; commitRead++; }
            if (row.CpuPercentOfMachine is double utilization) { cpu += utilization; cpuRead++; }
        }

        return new(observed, browser, Metric(ws, wsRead), Metric(commit, commitRead), Metric(cpu, cpuRead));

        ResourceMetric<T> Metric<T>(T value, int measured) where T : struct
        {
            bool complete = scopeComplete && measured == observed;
            var quality = complete ? ResourceQuality.Complete : measured > 0 ? ResourceQuality.Partial : ResourceQuality.Unavailable;
            return new(complete || measured > 0 ? value : null, measured, observed, quality);
        }
    }
}
