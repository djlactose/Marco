using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Marco.Core.Model;
using Marco.Core.Scanning;

namespace Marco.Discovery;

/// <summary>
/// ICMP-echo liveness with optional TCP-connect fallback, plus classification-port probing. A host is alive if
/// ICMP answers OR any probed port is open — so a printer that answers only on 9100 and filters ICMP is still
/// found. TCP probes carry a hard per-host deadline and are always disposed, so a filtered address can never
/// pin a socket for ~20s and exhaust the ephemeral port range on a wide sweep.
/// </summary>
public sealed class LivenessProbe : ILivenessProbe
{
    /// <summary>Sends one echo; returns whether it was answered and the reply's TTL.</summary>
    public delegate Task<(bool Ok, int? Ttl)> PingHost(string address, int timeoutMs, CancellationToken ct);

    /// <summary>Opens and closes one TCP connection; returns whether it was accepted. The token is the deadline.</summary>
    public delegate Task<bool> ConnectPort(string address, int port, CancellationToken ct);

    private readonly PingHost _ping;
    private readonly ConnectPort _connect;

    public LivenessProbe() : this(TryIcmpAsync, TryConnectAsync) { }

    /// <summary>Test seam: replaces the network.</summary>
    public LivenessProbe(PingHost ping, ConnectPort connect)
    {
        _ping = ping;
        _connect = connect;
    }

    public async Task<LivenessResult> ProbeAsync(string address, ScanSettings settings, CancellationToken ct)
    {
        bool pingOk = false;
        int? ttl = null;
        IReadOnlyList<int> openPorts = Array.Empty<int>();

        if (settings.IcmpEnabled && settings.ClassificationEnabled && IPAddress.TryParse(address, out _))
        {
            // Every port gets probed whatever the ping says, so send both at once. Dead addresses are the bulk of a
            // sweep and cost two timeouts one after the other otherwise. Not for host names: there the ping goes
            // first so that a slow name lookup cannot use up the time the connects have.
            (pingOk, ttl, openPorts) = await PingAndConnectAsync(address, settings, ct).ConfigureAwait(false);
        }
        else
        {
            if (settings.IcmpEnabled)
                (pingOk, ttl) = await _ping(address, settings.IcmpTimeoutMs, ct).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();

            // Classification needs the full set (liveness ports feed the Windows rule); otherwise only the liveness
            // set is needed, and only if ICMP hasn't already proven the host up.
            IReadOnlyCollection<int> ports =
                settings.ClassificationEnabled ? settings.AllProbePorts().ToArray()
                : !pingOk && (settings.TcpFallbackEnabled || !settings.IcmpEnabled) ? settings.LivenessPorts.ToArray()
                : Array.Empty<int>();
            if (ports.Count > 0)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(settings.TcpTimeoutMs);
                openPorts = await ConnectAllAsync(address, ports, deadline.Token, ct).ConfigureAwait(false);
            }
        }

        if (pingOk) return new LivenessResult(true, DiscoveryMethod.Icmp, ttl, openPorts);
        return openPorts.Count > 0 ? new LivenessResult(true, DiscoveryMethod.Tcp, null, openPorts) : LivenessResult.Dead;
    }

    private async Task<(bool PingOk, int? Ttl, IReadOnlyList<int> OpenPorts)> PingAndConnectAsync(
        string address, ScanSettings settings, CancellationToken ct)
    {
        // Until the ping answers, allow half as long again: it used to wake a sleepy host and fill the ARP cache
        // before the first SYN went out, and the extra time covers one SYN retransmission (after 1 s by default).
        int silentDeadlineMs = settings.TcpTimeoutMs + settings.TcpTimeoutMs / 2;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(silentDeadlineMs);
        long started = Environment.TickCount64;

        async Task<(bool Ok, int? Ttl)> PingThenTightenAsync()
        {
            var reply = await _ping(address, settings.IcmpTimeoutMs, ct).ConfigureAwait(false);
            if (reply.Ok)
            {
                // Up: ports still silent a normal timeout from now are filtered, so don't hold a live host for longer.
                long left = silentDeadlineMs - (Environment.TickCount64 - started);
                if (left > settings.TcpTimeoutMs) deadline.CancelAfter(settings.TcpTimeoutMs);
            }
            return reply;
        }

        var ping = PingThenTightenAsync();
        var connects = ConnectAllAsync(address, settings.AllProbePorts().ToArray(), deadline.Token, ct);
        await Task.WhenAll(ping, connects).ConfigureAwait(false); // both finish before the deadline source is disposed
        var (ok, ttl) = await ping.ConfigureAwait(false);
        return (ok, ttl, await connects.ConfigureAwait(false));
    }

    private async Task<IReadOnlyList<int>> ConnectAllAsync(
        string address, IReadOnlyCollection<int> ports, CancellationToken deadline, CancellationToken ct)
    {
        var results = await Task.WhenAll(ports.Select(async port =>
            (port, open: await _connect(address, port, deadline).ConfigureAwait(false)))).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested(); // a Stop looks like the deadline to the connects; it is not "dead"
        return results.Where(r => r.open).Select(r => r.port).Order().ToList();
    }

    /// <summary>ICMP echo that honours cancellation, so a Cancel doesn't wait out every in-flight ping's timeout.
    /// A token cancel surfaces from Ping as an unwrapped OperationCanceledException; a plain timeout is
    /// IPStatus.TimedOut (or a PingException on some stacks) and must still read as "dead", not "cancelled".</summary>
    private static async Task<(bool ok, int? ttl)> TryIcmpAsync(string address, int timeoutMs, CancellationToken ct)
    {
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(address, TimeSpan.FromMilliseconds(timeoutMs), null, null, ct)
                .ConfigureAwait(false);
            if (reply.Status == IPStatus.Success)
                return (true, reply.Options?.Ttl);
            return (false, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return (false, null); // internal timeout token on some platforms — not our cancellation
        }
        catch (PingException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (PingException)
        {
            return (false, null);
        }
        catch (ArgumentException)
        {
            return (false, null); // unresolvable host name
        }
    }

    private static async Task<bool> TryConnectAsync(string host, int port, CancellationToken deadline)
    {
        using var client = new TcpClient();
        try
        {
            await client.ConnectAsync(host, port, deadline).ConfigureAwait(false);
            return client.Connected;
        }
        catch
        {
            return false; // refused, timed out, cancelled, unreachable, or unresolvable
        }
    }
}
