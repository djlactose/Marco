using System.Diagnostics;

namespace Marco.Core.Inventory;

/// <summary>Where the time went for one host, for the run log.</summary>
/// <param name="ConnectMs">Trying credentials until one was accepted, or until giving up.</param>
/// <param name="CollectorMs">Each collector that ran, in the order it ran.</param>
/// <param name="RegistryRoute">See <see cref="IRemoteRegistry.Route"/>; null when the registry was not read.</param>
public sealed record InventoryTimings(
    long ConnectMs, long TotalMs, IReadOnlyDictionary<string, long> CollectorMs, string? RegistryRoute);

/// <summary>Builds an <see cref="InventoryTimings"/> while one host is being inventoried. Not thread-safe: collectors
/// run one after another.</summary>
public sealed class InventoryClock
{
    private readonly Stopwatch _watch = Stopwatch.StartNew();
    private readonly Dictionary<string, long> _collectors = new();
    private long? _connectMs;

    public void Connected() => _connectMs = _watch.ElapsedMilliseconds;

    /// <summary>Times a collector until the returned handle is disposed.</summary>
    public IDisposable Collector(string name) => new Lap(this, name, _watch.ElapsedMilliseconds);

    public InventoryTimings Stop(string? registryRoute = null)
    {
        long total = _watch.ElapsedMilliseconds;
        return new InventoryTimings(_connectMs ?? total, total, _collectors, registryRoute);
    }

    private sealed class Lap(InventoryClock clock, string name, long startedMs) : IDisposable
    {
        public void Dispose() => clock._collectors[name] = clock._watch.ElapsedMilliseconds - startedMs;
    }
}
