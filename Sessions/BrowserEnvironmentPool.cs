namespace PokeQuad.Sessions;

public interface IBrowserEnvironmentFactory<TEnvironment> where TEnvironment : class
{
    /// <summary>Creates the browser environment for a user-data folder (one browser process group).</summary>
    Task<TEnvironment> CreateAsync(string userDataFolder);
}

/// <summary>
/// Owns browser environments. Leases are reference counted by <see cref="ProfileStorage.EnvironmentKey"/>:
/// sessions whose storage shares a user-data folder share one environment; legacy profiles never do.
/// When the last lease is released the pool forgets the environment, so the next start creates a fresh
/// one (WebView2 ends the browser process once no controller and no reference remains).
/// A failed creation is never cached.
/// </summary>
public sealed class BrowserEnvironmentPool<TEnvironment> where TEnvironment : class
{
    private readonly IBrowserEnvironmentFactory<TEnvironment> _factory;
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public BrowserEnvironmentPool(IBrowserEnvironmentFactory<TEnvironment> factory) => _factory = factory;

    public int EnvironmentCount
    {
        get { lock (_gate) return _entries.Count; }
    }

    public int LeaseCount(string environmentKey)
    {
        lock (_gate) return _entries.TryGetValue(environmentKey, out Entry? entry) ? entry.References : 0;
    }

    /// <summary>Environments that were created successfully and are still leased, for monitoring.</summary>
    public IReadOnlyList<PooledEnvironment<TEnvironment>> Snapshot()
    {
        lock (_gate)
        {
            return _entries.Values
                .Where(entry => entry.Creation.IsCompletedSuccessfully)
                .Select(entry => new PooledEnvironment<TEnvironment>(entry.Key, entry.Creation.Result, entry.References, entry.Id))
                .ToArray();
        }
    }

    public async Task<EnvironmentLease<TEnvironment>> AcquireAsync(ProfileStorage storage)
    {
        ArgumentNullException.ThrowIfNull(storage);
        Entry entry;
        lock (_gate)
        {
            // A creation that already failed is never joined, even while earlier waiters still hold it:
            // they release it themselves, and this start gets a fresh attempt.
            if (!_entries.TryGetValue(storage.EnvironmentKey, out entry!) || entry.Creation.IsFaulted || entry.Creation.IsCanceled)
            {
                entry = new Entry(storage.EnvironmentKey, _factory.CreateAsync(storage.UserDataFolder));
                _entries[entry.Key] = entry;
            }
            entry.References++;
        }

        try
        {
            TEnvironment environment = await entry.Creation;
            return new EnvironmentLease<TEnvironment>(this, entry, environment, storage);
        }
        catch
        {
            Release(entry);
            throw;
        }
    }

    internal void Release(Entry entry)
    {
        lock (_gate)
        {
            entry.References--;
            if (entry.References <= 0 && _entries.TryGetValue(entry.Key, out Entry? current) && ReferenceEquals(current, entry))
                _entries.Remove(entry.Key);
        }
    }

    internal sealed class Entry(string key, Task<TEnvironment> creation)
    {
        public Guid Id { get; } = Guid.NewGuid();
        public string Key { get; } = key;
        public Task<TEnvironment> Creation { get; } = creation;
        public int References { get; set; }
    }
}

public sealed record PooledEnvironment<TEnvironment>(string Key, TEnvironment Environment, int Leases, Guid Id) where TEnvironment : class;

/// <summary>A session's share of an environment. Dispose exactly once (extra calls are ignored).</summary>
public sealed class EnvironmentLease<TEnvironment> : IDisposable where TEnvironment : class
{
    private readonly BrowserEnvironmentPool<TEnvironment> _pool;
    private readonly BrowserEnvironmentPool<TEnvironment>.Entry _entry;
    private int _released;

    internal EnvironmentLease(BrowserEnvironmentPool<TEnvironment> pool, BrowserEnvironmentPool<TEnvironment>.Entry entry,
        TEnvironment environment, ProfileStorage storage)
    {
        _pool = pool;
        _entry = entry;
        Environment = environment;
        Storage = storage;
    }

    public Guid Id => _entry.Id;
    public TEnvironment Environment { get; }
    public ProfileStorage Storage { get; }
    public bool IsReleased => _released != 0;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0) _pool.Release(_entry);
    }
}
