using Marco.Core.Model;
using Marco.Core.Scanning;
using Marco.Discovery;
using Xunit;

namespace Marco.Tests;

/// <summary>The probe's scheduling, against a fake network. Orderings are forced with signals, not sleeps.</summary>
public class LivenessProbeTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private static ScanSettings Settings(bool classify = true, int timeoutMs = 60_000) => new()
    {
        ClassificationEnabled = classify, IcmpTimeoutMs = timeoutMs, TcpTimeoutMs = timeoutMs,
    };

    private static async Task<bool> UntilDeadline(CancellationToken deadline)
    {
        try { await Task.Delay(Timeout.Infinite, deadline); } catch (OperationCanceledException) { }
        return false;
    }

    [Fact]
    public async Task WithClassificationOn_PingAndPortsStartTogether()
    {
        var connecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new LivenessProbe(
            async (_, _, _) => { await connecting.Task.WaitAsync(Patience); return (true, 128); }, // only a connect lets it answer
            (_, port, _) => { connecting.TrySetResult(); return Task.FromResult(port is 445 or 135); });

        var r = await probe.ProbeAsync("10.0.0.1", Settings(), default);

        Assert.True(r.IsAlive);
        Assert.Equal(DiscoveryMethod.Icmp, r.Method);
        Assert.Equal(128, r.IcmpTtl);
        Assert.Equal(new[] { 135, 445 }, r.OpenPorts);
    }

    [Theory]
    [InlineData("10.0.0.1", false)]  // no classification: a ping reply means no ports are touched at all
    [InlineData("some-host", true)]  // a name: the ping resolves it before the connects' clock starts
    public async Task OtherwiseThePingGoesFirst(string address, bool classify)
    {
        bool pinged = false;
        int connects = 0;
        var probe = new LivenessProbe(
            async (_, _, _) => { await Task.Yield(); pinged = true; return (true, 64); },
            (_, _, _) => { Assert.True(pinged); Interlocked.Increment(ref connects); return Task.FromResult(false); });

        var r = await probe.ProbeAsync(address, Settings(classify), default);

        Assert.True(r.IsAlive);
        Assert.Equal(classify ? Settings().AllProbePorts().Count() : 0, connects);
    }

    [Fact]
    public async Task HostThatIgnoresPing_IsFoundByAnOpenPort()
    {
        var probe = new LivenessProbe((_, _, _) => Task.FromResult<(bool, int?)>((false, null)),
            (_, port, _) => Task.FromResult(port == 9100));

        var r = await probe.ProbeAsync("10.0.0.1", Settings(), default);

        Assert.True(r.IsAlive);
        Assert.Equal(DiscoveryMethod.Tcp, r.Method);
        Assert.Null(r.IcmpTtl);
        Assert.Equal(new[] { 9100 }, r.OpenPorts);
    }

    [Fact]
    public async Task SilentAddress_IsDeadAfterOneDeadline()
    {
        var probe = new LivenessProbe((_, _, _) => Task.FromResult<(bool, int?)>((false, null)), (_, _, d) => UntilDeadline(d));

        var r = await probe.ProbeAsync("10.0.0.1", Settings(timeoutMs: 100), default).WaitAsync(Patience);

        Assert.Same(LivenessResult.Dead, r);
    }

    [Fact]
    public async Task APingReply_ShortensTheWaitForSilentPorts()
    {
        // Silent deadline 1.5 × 4 s = 6 s; a reply at once brings it back to 4 s.
        var probe = new LivenessProbe((_, _, _) => Task.FromResult<(bool, int?)>((true, 128)), (_, _, d) => UntilDeadline(d));
        var sw = System.Diagnostics.Stopwatch.StartNew();

        var r = await probe.ProbeAsync("10.0.0.1", Settings(timeoutMs: 4000), default);

        Assert.True(r.IsAlive);
        Assert.Empty(r.OpenPorts);
        Assert.InRange(sw.ElapsedMilliseconds, 3800, 5800);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stop_IsCancellation_NotADeadHost(bool classify)
    {
        using var cts = new CancellationTokenSource();
        var probe = new LivenessProbe((_, _, _) => Task.FromResult<(bool, int?)>((false, null)),
            (_, _, d) => { cts.Cancel(); return UntilDeadline(d); });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => probe.ProbeAsync("10.0.0.1", Settings(classify), cts.Token).WaitAsync(Patience));
    }
}
