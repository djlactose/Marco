using Marco.Core.Model;
using Marco.Core.Wmi;

namespace Marco.Core.Inventory;

/// <summary>Which host kind a credential is meant for. <see cref="Any"/> is tried on both Windows and Linux; the
/// others are tried only on the matching host type, so a Windows domain credential is never fired at an SSH server
/// (and vice versa), avoiding pointless auth attempts and account lockouts. <see cref="Snmp"/> (a community
/// string for printers and network gear) is never implied by Any: a password must not be sent as a community.</summary>
public enum CredentialKind { Any, Windows, Linux, Snmp }

/// <summary>One credential candidate to try for a host, carrying its display label for attribution, the host
/// kind it targets, (for SSH) the port, and (for SNMP) the protocol version to use — null means probe v2c and v1.
/// For SNMP the community string travels in <see cref="WmiCredential.Password"/>.</summary>
public sealed record CredentialCandidate(
    string Label, WmiCredential Credential, CredentialKind Kind = CredentialKind.Any, int SshPort = 22,
    Marco.Core.Snmp.SnmpVersion? SnmpVersion = null)
{
    /// <summary>True if this credential should be tried against a host of the given kind. SNMP hosts only accept
    /// SNMP credentials (Any means Windows-or-Linux).</summary>
    public bool AppliesTo(CredentialKind hostKind) =>
        hostKind == CredentialKind.Snmp ? Kind == CredentialKind.Snmp
        : Kind == CredentialKind.Any || Kind == hostKind;
}

/// <summary>Result of an inventory pass against a host.</summary>
public sealed record InventoryOutcome(
    bool Authenticated, string? CredentialLabel, MachineStatus Status, string? Detail, InventoryTimings? Timings = null);

/// <summary>The inventory-pass contract shared by the Windows (WMI) and Linux (SSH) runners, so a caller can hold
/// either behind one type (the headless CLI routing loop). The signature both runners already expose.</summary>
public interface IInventoryRunner
{
    Task<InventoryOutcome> InventoryAsync(
        Machine machine,
        IReadOnlyList<CredentialCandidate> candidates,
        IReadOnlyDictionary<string, CredentialCandidate>? perHostOverrides,
        ISet<string>? enabledCollectors,
        CancellationToken ct);
}

/// <summary>
/// Runs the selected collectors against one host. Owns credential try-and-remember: for each host it tries the
/// remembered set first, then each candidate in order until one authenticates, then remembers the winner —
/// never mutating or retrying a password. Each collector is failure-isolated so a missing WMI class on an old OS
/// records a per-collector status instead of aborting the host.
/// </summary>
public sealed class InventoryRunner : IInventoryRunner
{
    private readonly IWmiSessionFactory _sessions;
    private readonly IRemoteRegistryFactory _registries;
    private readonly IReadOnlyList<IInventoryCollector> _collectors;
    private readonly Dictionary<string, string> _remembered = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _rememberLock = new();

    public InventoryRunner(
        IWmiSessionFactory sessions,
        IRemoteRegistryFactory registries,
        IEnumerable<IInventoryCollector> collectors)
    {
        _sessions = sessions;
        _registries = registries;
        _collectors = collectors.ToList();
    }

    public async Task<InventoryOutcome> InventoryAsync(
        Machine machine,
        IReadOnlyList<CredentialCandidate> candidates,
        IReadOnlyDictionary<string, CredentialCandidate>? perHostOverrides,
        ISet<string>? enabledCollectors,
        CancellationToken ct)
    {
        machine.Status = MachineStatus.Scanning;
        machine.StatusDetail = null;
        try
        {
            return await InventoryCoreAsync(machine, candidates, perHostOverrides, enabledCollectors, ct).ConfigureAwait(false);
        }
        finally
        {
            machine.CurrentActivity = null; // every exit path — auth failure, unreachable, cancel mid-collector, success
        }
    }

    private async Task<InventoryOutcome> InventoryCoreAsync(
        Machine machine,
        IReadOnlyList<CredentialCandidate> candidates,
        IReadOnlyDictionary<string, CredentialCandidate>? perHostOverrides,
        ISet<string>? enabledCollectors,
        CancellationToken ct)
    {
        machine.ConnectFailure = ConnectFailure.None;
        machine.ConnectFailureLocalAccount = false;
        var clock = new InventoryClock();

        var ordered = OrderCandidates(machine.Address, candidates, perHostOverrides);
        if (ordered.Count == 0)
        {
            machine.Status = MachineStatus.AuthFailed;
            machine.StatusDetail = "No credentials configured.";
            machine.ConnectFailure = ConnectFailure.NoCredentials;
            return new InventoryOutcome(false, null, machine.Status, machine.StatusDetail, clock.Stop());
        }

        IWmiSession? session = null;
        CredentialCandidate? winner = null;
        string? lastAuthDetail = null;
        WmiFailureKind lastAuthKind = WmiFailureKind.AuthFailed;
        CredentialCandidate? lastAuthCandidate = null;

        for (int i = 0; i < ordered.Count; i++)
        {
            var candidate = ordered[i];
            ct.ThrowIfCancellationRequested();
            machine.CurrentActivity = ordered.Count == 1
                ? $"Connecting ({candidate.Label})…"
                : $"Connecting ({candidate.Label}, {i + 1}/{ordered.Count})…";
            try
            {
                session = await _sessions.ConnectAsync(machine.Address, candidate.Credential, ct).ConfigureAwait(false);
                winner = candidate;
                break;
            }
            catch (WmiException wex) when (wex.Kind is WmiFailureKind.AuthFailed or WmiFailureKind.AccessDenied)
            {
                lastAuthDetail = wex.Hint ?? wex.Message; // try the next set; never mutate this one
                lastAuthKind = wex.Kind;
                lastAuthCandidate = candidate;
            }
            catch (WmiException wex) when (wex.Kind is WmiFailureKind.Unreachable or WmiFailureKind.Timeout)
            {
                machine.Status = MachineStatus.Unreachable;
                machine.StatusDetail = wex.Message;
                machine.ConnectFailure = wex.Kind == WmiFailureKind.Timeout
                    ? ConnectFailure.Timeout : ConnectFailure.Unreachable;
                return new InventoryOutcome(false, null, machine.Status, machine.StatusDetail, clock.Stop());
            }
        }

        if (session is null || winner is null)
        {
            machine.Status = MachineStatus.AuthFailed;
            machine.StatusDetail = lastAuthDetail ?? "All credential sets were rejected.";
            machine.ConnectFailure = lastAuthKind == WmiFailureKind.AccessDenied
                ? ConnectFailure.AccessDenied : ConnectFailure.AuthFailed;
            machine.ConnectFailureLocalAccount = lastAuthCandidate is not null
                && IsLocalAccount(lastAuthCandidate.Credential, machine);
            return new InventoryOutcome(false, null, machine.Status, machine.StatusDetail, clock.Stop());
        }

        clock.Connected();
        Remember(machine.Address, winner.Label);

        using (session)
        using (var registry = _registries.Create(machine.Address, winner.Credential, session))
        {
            var context = new InventoryContext(session, registry);
            int ok = 0, failed = 0;

            foreach (var collector in _collectors)
            {
                if (enabledCollectors is not null && !enabledCollectors.Contains(collector.Name)) continue;
                ct.ThrowIfCancellationRequested();

                machine.CurrentActivity = $"Collecting {collector.Name}…";
                machine.SetCollector(collector.Name, CollectorStatus.NotRun);
                using var lap = clock.Collector(collector.Name);
                try
                {
                    await collector.CollectAsync(context, machine, ct).ConfigureAwait(false);
                    machine.SetCollector(collector.Name, CollectorStatus.Ok);
                    ok++;
                }
                catch (OperationCanceledException) { throw; }
                catch (WmiException wex)
                {
                    machine.SetCollector(collector.Name, MapStatus(wex.Kind), wex.Hint ?? wex.Message);
                    if (wex.Kind is not WmiFailureKind.NotSupported) failed++;
                }
                catch (Exception ex)
                {
                    machine.SetCollector(collector.Name, CollectorStatus.Failed, ex.Message);
                    failed++;
                }
            }

            machine.LastScanned = DateTime.Now;
            machine.RefreshCounts();
            machine.Status = failed == 0 ? MachineStatus.Done
                : ok > 0 ? MachineStatus.Partial
                : MachineStatus.Error;
            machine.StatusDetail = failed == 0 ? null : $"{failed} collector(s) failed.";
            return new InventoryOutcome(true, winner.Label, machine.Status, machine.StatusDetail, clock.Stop(registry.Route));
        }
    }

    private List<CredentialCandidate> OrderCandidates(
        string host,
        IReadOnlyList<CredentialCandidate> candidates,
        IReadOnlyDictionary<string, CredentialCandidate>? overrides)
    {
        if (overrides is not null && overrides.TryGetValue(host, out var forced))
            return new List<CredentialCandidate> { forced };

        string? rememberedLabel;
        lock (_rememberLock) _remembered.TryGetValue(host, out rememberedLabel);

        if (rememberedLabel is null) return candidates.ToList();

        // Remembered set first, then the rest in order.
        var ordered = new List<CredentialCandidate>();
        var remembered = candidates.FirstOrDefault(c => c.Label == rememberedLabel);
        if (remembered is not null) ordered.Add(remembered);
        ordered.AddRange(candidates.Where(c => c.Label != rememberedLabel));
        return ordered;
    }

    private void Remember(string host, string label)
    {
        lock (_rememberLock) _remembered[host] = label;
    }

    /// <summary>A local (non-domain) account: empty domain, ".", or the target's own name — the case where UAC
    /// remote token filtering rejects the connection unless LocalAccountTokenFilterPolicy is set.</summary>
    private static bool IsLocalAccount(WmiCredential credential, Machine machine)
    {
        if (credential.UseCurrentToken) return false;
        var domain = credential.Domain?.Trim();
        return string.IsNullOrEmpty(domain)
            || domain == "."
            || string.Equals(domain, machine.Name, StringComparison.OrdinalIgnoreCase)
            || string.Equals(domain, machine.Address, StringComparison.OrdinalIgnoreCase);
    }

    private static CollectorStatus MapStatus(WmiFailureKind kind) => kind switch
    {
        WmiFailureKind.NotSupported => CollectorStatus.NotSupported,
        WmiFailureKind.AccessDenied or WmiFailureKind.AuthFailed => CollectorStatus.AccessDenied,
        _ => CollectorStatus.Failed,
    };
}
