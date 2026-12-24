using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Principal;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using WindowSocks.Core;
using WindowSocks.Service;
using Xunit;

namespace WindowSocks.Tests;

// Health gating, resume/network recovery, concurrent scheduling, global address refresh and pipe capacity.
public sealed class ConnectionStabilityTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
    private static ProbeResult Ready(Guid id, DateTimeOffset at) => new(id, true, true, true, true, "198.51.100.9", "198.51.100.9", 5, "synthetic ready", at);
    private static ProbeResult Hard(Guid id, DateTimeOffset at) => new(id, false, false, false, false, null, null, 5, "synthetic unreachable", at) { TcpFailure = ProbeFailureKind.Hard };
    private static ProbeResult Soft(Guid id, DateTimeOffset at) => new(id, true, true, false, false, null, null, 5, "synthetic echo outage", at) { TcpFailure = ProbeFailureKind.Soft };
    private static ProbeResult UdpOnly(Guid id, DateTimeOffset at) => new(id, true, true, true, false, "198.51.100.9", null, 5, "synthetic STUN outage", at);

    [Fact] public void WindowChecksOnlyClearFailuresAndScheduledFailuresMustBeSpaced()
    {
        var health = new ProxyHealthTracker(); var id = Guid.NewGuid();
        health.Record(id, Ready(id, T0), ProbeSource.Scheduled, T0);
        // Two quick "立即檢測" clicks during a blip never add a blocking failure...
        Assert.False(health.Record(id, Hard(id, T0.AddSeconds(1)), ProbeSource.OnDemand, T0.AddSeconds(1)));
        Assert.False(health.Record(id, Hard(id, T0.AddSeconds(2)), ProbeSource.OnDemand, T0.AddSeconds(2)));
        Assert.True(health.CanRoute(id, T0.AddSeconds(2))); Assert.Equal(0, health.CountedFailures(id));
        // ...but they ask the scheduler for its own spaced verification soon.
        Assert.False(health.IsDue(id, T0.AddSeconds(20))); Assert.True(health.IsDue(id, T0.AddSeconds(21)));
        var t1 = T0.AddSeconds(20);
        Assert.True(health.Record(id, Hard(id, t1), ProbeSource.Scheduled, t1));
        Assert.False(health.Record(id, Hard(id, t1.AddSeconds(5)), ProbeSource.Scheduled, t1.AddSeconds(5))); // inside the spacing window
        Assert.True(health.CanRoute(id, t1.AddSeconds(5)));
        Assert.True(health.Record(id, Hard(id, t1.AddSeconds(25)), ProbeSource.Scheduled, t1.AddSeconds(25)));
        Assert.False(health.CanRoute(id, t1.AddSeconds(25)));
        Assert.Contains("連續檢測失敗", health.Status(id, t1.AddSeconds(25)).State);
        // A passing window check clears the failures again.
        health.Record(id, Ready(id, t1.AddSeconds(30)), ProbeSource.OnDemand, t1.AddSeconds(30));
        Assert.True(health.CanRoute(id, t1.AddSeconds(30))); Assert.Equal(0, health.CountedFailures(id));
    }
    [Fact] public void SoftAndUdpOnlyFailuresNeverBlockAVerifiedRoute()
    {
        var health = new ProxyHealthTracker(); var id = Guid.NewGuid();
        health.Record(id, Ready(id, T0), ProbeSource.Scheduled, T0);
        for (int i = 1; i <= 4; i++) health.Record(id, i % 2 == 0 ? Soft(id, T0.AddMinutes(i)) : UdpOnly(id, T0.AddMinutes(i)), ProbeSource.Scheduled, T0.AddMinutes(i));
        Assert.True(health.CanRoute(id, T0.AddMinutes(4))); Assert.Equal(0, health.CountedFailures(id));
        // The node still answered, so the route stays fresh past the old validity window.
        var later = T0 + ProbeTiming.HealthValidity + TimeSpan.FromMinutes(1);
        health.Record(id, UdpOnly(id, later), ProbeSource.Scheduled, later);
        Assert.True(health.CanRoute(id, later)); Assert.True(health.UdpDegraded(id));
        Assert.Contains("UDP 異常", health.Status(id, later).State);
        Assert.True(UdpOnly(id, later).UdpDegraded); Assert.True(Soft(id, later).SoftFailure);
        // Hard failures are still counted after soft ones.
        Assert.True(health.Record(id, Hard(id, later.AddSeconds(30)), ProbeSource.Scheduled, later.AddSeconds(30)));
    }
    [Fact] public void ConsecutiveScheduledSoftFailuresCountAsHardButWindowSoftsDoNot()
    {
        var health = new ProxyHealthTracker(); var id = Guid.NewGuid();
        health.Record(id, Ready(id, T0), ProbeSource.Scheduled, T0);
        var at = T0;
        for (int i = 0; i < 6; i++) health.Record(id, Soft(id, at = at.AddSeconds(30)), ProbeSource.OnDemand, at);
        Assert.Equal(0, health.CountedFailures(id)); Assert.True(health.CanRoute(id, at));
        bool[] counted = Enumerable.Range(0, 6).Select(_ => health.Record(id, Soft(id, at = at.AddSeconds(30)), ProbeSource.Scheduled, at)).ToArray();
        Assert.Equal(new[] { false, false, true, false, false, true }, counted);
        Assert.False(health.CanRoute(id, at)); // a node that never verifies an exit is eventually quarantined (no direct fallback)
        health.Record(id, UdpOnly(id, at.AddSeconds(30)), ProbeSource.OnDemand, at.AddSeconds(30));
        Assert.True(health.CanRoute(id, at.AddSeconds(30))); // a verified TCP exit clears the failures
    }
    [Fact] public void RecoveryGraceIsCappedRateLimitedAndCooledDownAgainstAdapterFlapping()
    {
        var health = new ProxyHealthTracker(); var id = Guid.NewGuid();
        health.TrackUse([id], T0); health.Record(id, Ready(id, T0), ProbeSource.Scheduled, T0);
        var start = T0.AddMinutes(1);
        Assert.True(health.BeginRecovery([id], start));
        health.Record(id, Hard(id, start), ProbeSource.Scheduled, start); // NextDue = start + 5 s
        Assert.False(health.BeginRecovery([id], start.AddSeconds(3))); // within 10 s: no reset of this node's schedule
        Assert.False(health.IsDue(id, start.AddSeconds(4))); Assert.True(health.IsDue(id, start.AddSeconds(5)));
        // Events keep extending the window, but never past the cap measured from the first event of the burst.
        for (var at = start.AddSeconds(90); at < start.AddMinutes(6); at = at.AddSeconds(90)) health.BeginRecovery([id], at);
        Assert.Equal(start + ProbeTiming.MaxNetworkRecoveryGrace, health.RecoveryUntil(start.AddMinutes(4.9)));
        Assert.Null(health.RecoveryUntil(start + ProbeTiming.MaxNetworkRecoveryGrace));
        // A new window cannot open during the cool-down, so flapping cannot chain grace windows.
        Assert.False(health.BeginRecovery([id], start.AddMinutes(7))); Assert.Null(health.RecoveryUntil(start.AddMinutes(7)));
        Assert.True(health.BeginRecovery([id], start + ProbeTiming.NetworkRecoveryCooldown));
    }
    [Fact] public void IncompleteChecksKeepEarlierRequestsAndBackOffWhenAlreadyDue()
    {
        var health = new ProxyHealthTracker(); var id = Guid.NewGuid();
        health.Record(id, Ready(id, T0), ProbeSource.Scheduled, T0);
        health.ScheduleSoon(id, T0); // due at T0 + 20 s
        health.NoteIncomplete(id, T0.AddSeconds(1));
        Assert.True(health.IsDue(id, T0.AddSeconds(20)));
        health.NoteIncomplete(id, T0.AddSeconds(25)); // already due: pushed back instead of retrying every tick
        Assert.False(health.IsDue(id, T0.AddSeconds(26)));
    }
    [Fact] public void FirstCheckMustPassTcpAndUdpBeforeRoutingOpens()
    {
        var health = new ProxyHealthTracker(); var id = Guid.NewGuid();
        health.Record(id, UdpOnly(id, T0), ProbeSource.OnDemand, T0);
        health.Record(id, Soft(id, T0.AddSeconds(1)), ProbeSource.Scheduled, T0.AddSeconds(1));
        Assert.False(health.CanRoute(id, T0.AddSeconds(1)));
        health.Record(id, Ready(id, T0.AddSeconds(2)) with { UdpPending = true }, ProbeSource.OnDemand, T0.AddSeconds(2));
        Assert.False(health.CanRoute(id, T0.AddSeconds(2))); // a TCP-first preview is not health
        health.Record(id, Ready(id, T0.AddSeconds(3)), ProbeSource.OnDemand, T0.AddSeconds(3));
        Assert.True(health.CanRoute(id, T0.AddSeconds(3)));
    }
    [Fact] public void NodeCarryingTrafficIsRecheckedEveryThirtySecondsWhileItFails()
    {
        // Its traffic is blocked meanwhile; a node that came back must not wait out the 5-minute backoff.
        Assert.Equal(new[] { 20, 30, 30, 30, 30 }, Enumerable.Range(1, 5).Select(n => (int)ProbeTiming.ServiceRetryDelay(n, false, inUse: true).TotalSeconds));
        var health = new ProxyHealthTracker(); var used = Guid.NewGuid(); var idle = Guid.NewGuid(); var at = T0;
        health.TrackUse([used], at);
        for (int i = 0; i < 6; i++) { health.Record(used, Hard(used, at), ProbeSource.Scheduled, at); health.Record(idle, Hard(idle, at), ProbeSource.Scheduled, at); at = at.AddSeconds(30); }
        var last = at.AddSeconds(-30);
        Assert.True(health.IsDue(used, last.AddSeconds(30))); Assert.False(health.IsDue(idle, last.AddSeconds(30)));
        health.TrackUse([], at); health.Record(used, Hard(used, at), ProbeSource.Scheduled, at);
        Assert.False(health.IsDue(used, at.AddSeconds(30))); // no longer carrying traffic: the normal backoff again
    }
    [Fact] public void FailuresBackOffQuicklyAndSuccessKeepsTheThirtyMinuteInterval()
    {
        // The first retry is never shorter than the 20 s counting spacing, so the second counted failure is the second retry.
        Assert.Equal(new[] { 20, 30, 60, 120, 300, 300 }, Enumerable.Range(1, 6).Select(n => (int)ProbeTiming.ServiceRetryDelay(n).TotalSeconds));
        Assert.True(ProbeTiming.ServiceRetryDelay(1) >= ProbeTiming.FailureSpacing);
        Assert.Equal(new[] { 5, 10, 20, 40, 60, 120, 300, 300 }, Enumerable.Range(1, 8).Select(n => (int)ProbeTiming.ServiceRetryDelay(n, recovering: true).TotalSeconds));
        Assert.Equal(TimeSpan.FromMinutes(5), ProbeTiming.NextInterval(false)); // the window's own schedule is unchanged
        var health = new ProxyHealthTracker(); var id = Guid.NewGuid(); var at = T0;
        foreach (int expected in new[] { 20, 30, 60, 120, 300, 300 }) {
            health.Record(id, Hard(id, at), ProbeSource.Scheduled, at);
            Assert.False(health.IsDue(id, at.AddSeconds(expected - 1))); Assert.True(health.IsDue(id, at.AddSeconds(expected)));
            at = at.AddSeconds(expected);
        }
        health.Record(id, Ready(id, at), ProbeSource.Scheduled, at);
        Assert.False(health.IsDue(id, at + ProbeTiming.RefreshInterval - TimeSpan.FromSeconds(1)));
        Assert.True(health.IsDue(id, at + ProbeTiming.RefreshInterval));
    }
    [Fact] public void ResumeGraceKeepsVerifiedRoutesAndRechecksFast()
    {
        var health = new ProxyHealthTracker(); var used = Guid.NewGuid(); var blocked = Guid.NewGuid();
        health.TrackUse([used], T0); // the other node carries nothing
        health.Record(used, Ready(used, T0), ProbeSource.Scheduled, T0);
        health.Record(blocked, Ready(blocked, T0), ProbeSource.Scheduled, T0);
        health.Record(blocked, Hard(blocked, T0.AddSeconds(30)), ProbeSource.Scheduled, T0.AddSeconds(30));
        health.Record(blocked, Hard(blocked, T0.AddSeconds(60)), ProbeSource.Scheduled, T0.AddSeconds(60));
        var resume = T0.AddHours(3);
        // Stale after sleep, but no scheduled check has completed since the gap: nothing is cut yet.
        Assert.True(health.CanRoute(used, resume)); Assert.False(health.CanRoute(blocked, resume));
        health.BeginRecovery([used, blocked], resume);
        Assert.True(health.IsDue(used, resume)); Assert.Equal(resume + ProbeTiming.NetworkRecoveryGrace, health.RecoveryUntil(resume));
        // Wi-Fi is not back yet: failures inside the grace are not counted, retries are fast and the route stays.
        var at = resume;
        foreach (int delay in new[] { 5, 10, 20 }) {
            Assert.False(health.Record(used, Hard(used, at), ProbeSource.Scheduled, at));
            Assert.True(health.CanRoute(used, at));
            Assert.False(health.IsDue(used, at.AddSeconds(delay - 1))); Assert.True(health.IsDue(used, at.AddSeconds(delay)));
            at = at.AddSeconds(delay);
        }
        Assert.Contains("網路恢復中", health.Status(used, at).State);
        Assert.False(health.CanRoute(blocked, at)); // grace never reopens a route that was already blocked
        // Grace over and still no answer: what plays through the node keeps it and continues when the line is back.
        var after = resume + ProbeTiming.NetworkRecoveryGrace + TimeSpan.FromSeconds(1);
        Assert.Null(health.RecoveryUntil(after)); Assert.True(health.CanRoute(used, after)); Assert.False(health.LineDown(used));
        for (int i = 0; i < 2; i++) health.Record(used, Hard(used, after.AddSeconds(i * 30)), ProbeSource.Scheduled, after.AddSeconds(i * 30));
        Assert.True(health.CanRoute(used, after.AddHours(5))); Assert.True(health.LineDown(used));
        Assert.Contains("線路中斷", health.Status(used, after.AddMinutes(1)).State);
        // Nothing uses it any more: the next game waits for a passed check, as with any node.
        health.TrackUse([], after.AddMinutes(1)); Assert.False(health.CanRoute(used, after.AddMinutes(1)));
        health.Record(used, Ready(used, after.AddMinutes(2)), ProbeSource.Scheduled, after.AddMinutes(2));
        Assert.True(health.CanRoute(used, after.AddMinutes(2)));
    }
    [Fact] public void ARouteInUseIsKeptWhenItsCheckIsStaleButANewUseMustReverify()
    {
        var health = new ProxyHealthTracker(); var live = Guid.NewGuid(); var idle = Guid.NewGuid();
        health.TrackUse([live], T0);
        health.Record(live, Ready(live, T0), ProbeSource.Scheduled, T0);
        health.Record(idle, Ready(idle, T0), ProbeSource.OnDemand, T0);
        var stale = T0 + ProbeTiming.HealthValidity + TimeSpan.FromMinutes(1);
        health.TrackUse([live, idle], stale); // idle was not carrying traffic when it went stale
        Assert.False(health.CanRoute(idle, stale));
        Assert.True(health.CanRoute(live, stale));
        Assert.True(health.Record(live, Hard(live, stale), ProbeSource.Scheduled, stale));
        Assert.True(health.CanRoute(live, stale));
    }
    [Fact] public void RepeatedDialFailuresRequestAnImmediateRateLimitedRecheck()
    {
        var health = new ProxyHealthTracker(); var id = Guid.NewGuid();
        health.Record(id, Ready(id, T0), ProbeSource.Scheduled, T0);
        var now = T0.AddSeconds(10);
        Assert.False(health.IsDue(id, now));
        Assert.False(health.NoteDialFailure(id, T0.AddSeconds(1), now));
        Assert.False(health.NoteDialFailure(id, T0.AddSeconds(-120), now)); // outside the window
        Assert.False(health.NoteDialFailure(id, T0.AddSeconds(2), now));
        Assert.True(health.NoteDialFailure(id, T0.AddSeconds(3), now));
        Assert.True(health.IsDue(id, now));
        health.Record(id, Ready(id, T0.AddSeconds(15)), ProbeSource.Scheduled, T0.AddSeconds(15));
        for (int i = 0; i < 4; i++) Assert.False(health.NoteDialFailure(id, T0.AddSeconds(20 + i), T0.AddSeconds(25))); // cooldown
        Assert.True(health.CanRoute(id, T0.AddSeconds(25))); // passive signals never block by themselves
        Assert.True(ProxyHealth.IsProxyDialFailure(20)); Assert.True(ProxyHealth.IsProxyDialFailure(27)); Assert.False(ProxyHealth.IsProxyDialFailure(4));
    }
    [Fact] public async Task ProbeSeparatesHardNodeFailuresFromSoftEchoAndUdpFailures()
    {
        var options = new ProbeOptions("http://127.0.0.1:8080", "127.0.0.1", 3478, 3);
        // CONNECT accepted, then silence: an inbound that answers before dialing, or an exit that cannot relay. That is hard.
        await using (var fixture = new SocksFixture(closeAfterConnect: true)) {
            var silent = await ProxyProbe.RunAsync(fixture.Profile, options);
            Assert.False(silent.Tcp); Assert.True(silent.Reachable); Assert.True(silent.Authenticated);
            Assert.Equal(ProbeFailureKind.Hard, silent.TcpFailure); Assert.Equal(ProbeOutcome.Hard, ProxyHealth.Classify(silent));
        }
        // The relay carried bytes but the echo exchange failed (TLS against a plain responder): soft.
        await using (var fixture = new SocksFixture()) {
            var soft = await ProxyProbe.RunAsync(fixture.Profile, options with { TcpUrl = "https://127.0.0.1:8080" });
            Assert.False(soft.Tcp); Assert.True(soft.Authenticated);
            Assert.Equal(ProbeFailureKind.Soft, soft.TcpFailure); Assert.Equal(ProbeOutcome.Soft, ProxyHealth.Classify(soft));
        }
        await using (var fixture = new SocksFixture()) {
            var rejected = await ProxyProbe.RunAsync(fixture.Profile with { Password = "wrong" }, options);
            Assert.False(rejected.Authenticated); Assert.Equal(ProbeFailureKind.Hard, rejected.TcpFailure);
        }
        await using (var fixture = new SocksFixture(udpEnabled: false)) {
            var udpOnly = await ProxyProbe.RunAsync(fixture.Profile, options);
            Assert.True(udpOnly.UdpDegraded); Assert.Equal(ProbeFailureKind.None, udpOnly.TcpFailure); Assert.Equal(ProbeOutcome.UdpOnly, ProxyHealth.Classify(udpOnly));
        }
        var closed = new TcpListener(IPAddress.Loopback, 0); closed.Start(); int port = ((IPEndPoint)closed.LocalEndpoint).Port; closed.Stop();
        var unreachable = await ProxyProbe.RunAsync(new ProxyProfile { Host = "127.0.0.1", Port = port, Username = "u", Password = "p" }, options);
        Assert.False(unreachable.Reachable); Assert.Equal(ProbeFailureKind.Hard, unreachable.TcpFailure);
    }
    [Fact] public async Task FallbackEchoAndStunServicesAreTriedAfterAFailure()
    {
        Assert.Equal(3, new ProbeOptions().TcpUrls.Length); Assert.Equal(3, new ProbeOptions().StunServers.Length);
        Assert.Single(new ProbeOptions("http://127.0.0.1:8080").TcpUrls); Assert.Single(new ProbeOptions(StunHost: "127.0.0.1").StunServers);
        await using var fixture = new SocksFixture();
        // HTTPS against the plain fixture fails after CONNECT; the unresolvable STUN host fails before sending.
        var options = new ProbeOptions("https://127.0.0.1:8080", "stun.invalid", 3478, 3) {
            FallbackTcpUrls = ["http://127.0.0.1:8080"], FallbackStunServers = [("127.0.0.1", 3478)]
        };
        var result = await ProxyProbe.RunAsync(fixture.Profile, options);
        Assert.True(result.Ready, result.Message); Assert.Equal("198.51.100.7", result.TcpExit); Assert.Equal(result.TcpExit, result.UdpExit);
    }

    private static string NewDirectory()
    {
        string directory = Path.Combine(Path.GetTempPath(), "WindowSocksTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory); File.WriteAllText(Path.Combine(directory, "owner.sid"), WindowsIdentity.GetCurrent().User!.Value);
        return directory;
    }
    // Emulator bindings without running instances: the nodes count as "in use" but no process rows are produced.
    private static SavedConfig Emulators(int count)
    {
        var proxies = Enumerable.Range(0, count).Select(i => new ProxyProfile { Name = $"節點{i}", Host = "127.0.0.1", Port = 30000 + i }).ToList();
        const string console = @"C:\WindowSocksFixture\LDPlayer\ldconsole.exe";
        return new() { Proxies = proxies, Bindings = proxies.Select((p, i) => new InstanceBinding {
            TargetKey = LdPlayer.Key(console, i), Kind = "LDPlayer", Name = $"雷電 {i}", Path = console, Index = i, ProxyId = p.Id, Enabled = true, SharedProxy = false }).ToList() };
    }
    private static async Task<Snapshot> Fresh(Controller service)
    {
        // Any gated command republishes the snapshot with the current clock.
        Assert.True((await service.Dispatch(Command.Create("getLdPath", new { }), default)).Ok);
        return Json.Read<Snapshot>((await service.Dispatch(Command.Create("snapshot", new { }), default)).Data);
    }
    private static async Task Until(Func<Task<bool>> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!await condition()) await Task.Delay(20, deadline.Token);
    }
    [Fact] public async Task TickStartsEveryDueCheckInParallelWithoutWaitingForResults()
    {
        string directory = NewDirectory(); new ConfigStore(directory).Save(Emulators(3));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int active = 0, measured = 0, peak = 0;
        try {
            using var service = new Controller(directory, measureProxy: async (profile, _, ct) => {
                int now = Interlocked.Increment(ref active); Interlocked.Increment(ref measured);
                for (int seen = Volatile.Read(ref peak); now > seen && Interlocked.CompareExchange(ref peak, now, seen) != seen; seen = Volatile.Read(ref peak)) { }
                try { await release.Task.WaitAsync(ct); return Ready(profile.Id, DateTimeOffset.UtcNow); } finally { Interlocked.Decrement(ref active); }
            });
            await service.Tick(default).WaitAsync(TimeSpan.FromSeconds(10)); // returns while every check is still running
            await Until(() => Task.FromResult(Volatile.Read(ref measured) == 3));
            Assert.Equal(3, Volatile.Read(ref peak));
            await service.Tick(default).WaitAsync(TimeSpan.FromSeconds(10)); // a running check is never started twice
            Assert.Equal(3, Volatile.Read(ref measured));
            Assert.All((await Fresh(service)).ProxyHealthStatuses, h => Assert.False(h.Routing));
            release.TrySetResult();
            await Until(async () => (await Fresh(service)).ProxyHealthStatuses.All(h => h.Routing));
        } finally { release.TrySetResult(); NativeEngine.Core_ReplacePolicy([], 0, "\0\0"); Directory.Delete(directory, true); }
    }
    [Fact] public async Task ResumeNotificationKeepsRoutingAndRechecksUsedNodesImmediately()
    {
        string directory = NewDirectory(); new ConfigStore(directory).Save(Emulators(2));
        var now = T0; bool fail = false; int measured = 0;
        try {
            using var service = new Controller(directory, measureProxy: (profile, _, _) => {
                Interlocked.Increment(ref measured); return Task.FromResult(Volatile.Read(ref fail) ? Hard(profile.Id, now) : Ready(profile.Id, now));
            }, healthClock: () => now);
            await service.Tick(default);
            await Until(async () => (await Fresh(service)).ProxyHealthStatuses.All(h => h.Routing));
            now = T0.AddHours(3); Volatile.Write(ref fail, true);
            Assert.All((await Fresh(service)).ProxyHealthStatuses, h => Assert.True(h.Routing)); // stale, but not cut before a fresh check
            await service.NotifyNetworkInterruptionAsync(NetworkInterruptionSignal.Resume);
            await Until(() => Task.FromResult(Volatile.Read(ref measured) >= 4));
            await Until(async () => (await Fresh(service)).ProxyHealthStatuses.All(h => h.LastAnswered == T0 && h.NextCheck == now.AddSeconds(5)));
            var recovering = await Fresh(service);
            Assert.Equal(now + ProbeTiming.NetworkRecoveryGrace, recovering.NetworkRecoveryUntil);
            Assert.All(recovering.ProxyHealthStatuses, h => { Assert.True(h.Routing); Assert.Equal(0, h.CountedFailures); Assert.True(h.Recovering); });
            Assert.Contains(recovering.Diagnostics.Logs, line => line.Contains(NetworkInterruptionSignal.Resume, StringComparison.Ordinal));
            now += ProbeTiming.NetworkRecoveryGrace + TimeSpan.FromSeconds(1);
            var expired = await Fresh(service);
            Assert.Null(expired.NetworkRecoveryUntil); Assert.All(expired.ProxyHealthStatuses, h => Assert.True(h.Routing));
            Volatile.Write(ref fail, false); await service.Tick(default);
            await Until(async () => (await Fresh(service)).ProxyHealthStatuses.All(h => h.Routing));
        } finally { NativeEngine.Core_ReplacePolicy([], 0, "\0\0"); Directory.Delete(directory, true); }
    }
    [Fact] public async Task TickGapAfterSleepStartsRecoveryInsteadOfCuttingRoutes()
    {
        string directory = NewDirectory(); new ConfigStore(directory).Save(Emulators(1));
        var now = T0; bool fail = false; int measured = 0;
        try {
            using var service = new Controller(directory, measureProxy: (profile, _, _) => {
                Interlocked.Increment(ref measured); return Task.FromResult(Volatile.Read(ref fail) ? Hard(profile.Id, now) : Ready(profile.Id, now));
            }, healthClock: () => now);
            await service.Tick(default);
            await Until(async () => (await Fresh(service)).ProxyHealthStatuses.All(h => h.Routing));
            now = T0.AddHours(8); Volatile.Write(ref fail, true);
            await service.Tick(default);
            await Until(() => Task.FromResult(Volatile.Read(ref measured) >= 2));
            await Until(async () => (await Fresh(service)).ProxyHealthStatuses.Single().NextCheck == now.AddSeconds(5));
            var state = await Fresh(service);
            Assert.NotNull(state.NetworkRecoveryUntil); Assert.True(state.ProxyHealthStatuses.Single().Routing);
            Assert.Contains(state.Diagnostics.Logs, line => line.Contains("背景排程中斷後恢復", StringComparison.Ordinal));
        } finally { NativeEngine.Core_ReplacePolicy([], 0, "\0\0"); Directory.Delete(directory, true); }
    }
    [Fact] public async Task GlobalNodeAddressIsVerifiedBeforeSwitchingAndNeverFlapsWhilePinnedStillWorks()
    {
        string directory = NewDirectory();
        var proxy = new ProxyProfile { Name = "全局節點", Host = "node.example.test", Port = 1080 };
        new ConfigStore(directory).Save(new() { Proxies = [proxy], GlobalProxy = new() { Enabled = true, ProxyId = proxy.Id, ResolvedHost = "192.0.2.10", BypassRemoteControl = false } });
        var now = T0; string[]? answers = ["192.0.2.11", "192.0.2.10"]; int lookups = 0;
        var healthy = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>();
        var measured = new System.Collections.Concurrent.ConcurrentQueue<string>();
        try {
            using var service = new Controller(directory, measureProxy: (p, _, _) => {
                    measured.Enqueue(p.Host);
                    return Task.FromResult(healthy.GetValueOrDefault(p.Host) ? Ready(p.Id, now) with { TcpExit = p.Host, UdpExit = p.Host } : Hard(p.Id, now));
                }, healthClock: () => now,
                resolveHost: (host, _) => {
                    Assert.Equal("node.example.test", host); Interlocked.Increment(ref lookups);
                    return Volatile.Read(ref answers) is { } current ? Task.FromResult(current.Select(IPAddress.Parse).ToArray()) : Task.FromException<IPAddress[]>(new SocketException(11001));
                });
            var resolve = typeof(Controller).GetField("globalResolve", BindingFlags.Instance | BindingFlags.NonPublic)!;
            async Task Resolved() => await ((Task)resolve.GetValue(service)!).WaitAsync(TimeSpan.FromSeconds(10));
            async Task TickAndResolve() { await service.Tick(default); await Resolved(); }
            async Task<string> Pinned() => (await Fresh(service)).GlobalProxy.ResolvedHost;
            await TickAndResolve();
            Assert.Equal(1, lookups); Assert.Equal("192.0.2.10", await Pinned()); // still among the answers
            now = now.AddMinutes(1); await TickAndResolve(); Assert.Equal(1, lookups); // not before the interval
            // The pinned address drops out of a rotating answer set but still verifies: the route does not move.
            healthy["192.0.2.10"] = true; Volatile.Write(ref answers, ["192.0.2.20"]); now = now.AddMinutes(5); await TickAndResolve();
            Assert.Equal(2, lookups); Assert.Equal("192.0.2.10", await Pinned()); Assert.DoesNotContain("192.0.2.20", measured);
            // Pinned now dead, candidate also failing: keep the old address rather than switch to an unverified one.
            healthy["192.0.2.10"] = false; now = now.AddMinutes(5); await TickAndResolve();
            Assert.Equal("192.0.2.10", await Pinned()); Assert.Contains("192.0.2.20", measured);
            Assert.Contains((await Fresh(service)).Diagnostics.Logs, line => line.Contains("新解析位址未通過檢測", StringComparison.Ordinal));
            // Sinkhole/bogus answers are never candidates; only the verified unicast address is used.
            healthy["192.0.2.20"] = true; healthy["0.0.0.1"] = healthy["127.0.0.1"] = healthy["169.254.1.1"] = healthy["224.0.0.1"] = healthy["255.255.255.255"] = true;
            Volatile.Write(ref answers, ["0.0.0.1", "127.0.0.1", "169.254.1.1", "224.0.0.1", "255.255.255.255", "192.0.2.20"]); now = now.AddMinutes(5); await TickAndResolve();
            var changed = await Fresh(service);
            Assert.Equal("192.0.2.20", changed.GlobalProxy.ResolvedHost); Assert.True(changed.GlobalProxy.Enabled);
            Assert.Equal("192.0.2.20", new ConfigStore(directory).Load().GlobalProxy.ResolvedHost);
            Assert.Equal("192.0.2.20", changed.Probes.Single(p => p.ProxyId == proxy.Id).TcpExit); // health reflects the verified new address
            Assert.DoesNotContain(measured, host => host is "0.0.0.1" or "127.0.0.1" or "169.254.1.1" or "224.0.0.1" or "255.255.255.255");
            Assert.Contains(changed.Diagnostics.Logs, line => line.Contains("全局節點位址已變更", StringComparison.Ordinal));
            Volatile.Write(ref answers, null); now = now.AddMinutes(5); await TickAndResolve();
            var kept = await Fresh(service);
            Assert.Equal("192.0.2.20", kept.GlobalProxy.ResolvedHost); // the last good address is kept
            Assert.Contains(kept.Diagnostics.Logs, line => line.Contains("暫時無法重新解析全局節點位址", StringComparison.Ordinal));
            // A network change re-resolves at once instead of waiting for the interval.
            int before = lookups; Volatile.Write(ref answers, ["192.0.2.20"]); now = now.AddSeconds(30);
            await service.NotifyNetworkInterruptionAsync("網路介面位址已變更"); await Resolved();
            Assert.Equal(before + 1, lookups);
        } finally { NativeEngine.Core_ReplacePolicy([], 0, "\0\0"); Directory.Delete(directory, true); }
    }
    private static byte[] DnsReply(ushort id, string question, byte[][]? answers = null, byte flags2 = 0x80, byte rcode = 0)
    {
        answers ??= [];
        var b = new List<byte> { (byte)(id >> 8), (byte)id, flags2, rcode, 0, 1, 0, (byte)answers.Length, 0, 0, 0, 0 };
        foreach (var label in question.Split('.')) { b.Add((byte)label.Length); b.AddRange(System.Text.Encoding.ASCII.GetBytes(label)); }
        b.AddRange([0, 0, 1, 0, 1]);
        foreach (var answer in answers) b.AddRange(answer);
        return b.ToArray();
    }
    private static byte[] Name(string name) { var b = new List<byte>(); foreach (var label in name.Split('.')) { b.Add((byte)label.Length); b.AddRange(System.Text.Encoding.ASCII.GetBytes(label)); } b.Add(0); return b.ToArray(); }
    private static byte[] Record(byte[] owner, int type, byte[] data) => [.. owner, 0, (byte)type, 0, 1, 0, 0, 0, 60, (byte)(data.Length >> 8), (byte)data.Length, .. data];
    private static readonly byte[] QuestionPointer = [0xC0, 12];
    [Fact] public void DirectDnsResolverAcceptsOnlyAnswersToTheExactQuery()
    {
        const ushort id = 0x1234; const string host = "node.example.test";
        var query = DirectDnsResolver.BuildQuery(id, host);
        Assert.Equal(new byte[] { 0x12, 0x34, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 4, (byte)'n' }, query[..14]);
        Assert.Equal(new byte[] { 0, 0, 1, 0, 1 }, query[^5..]);
        // Compression pointer back to the question name.
        var direct = DnsReply(id, host, answers: [Record(QuestionPointer, 1, [192, 0, 2, 30])]);
        Assert.Equal(new[] { IPAddress.Parse("192.0.2.30") }, DirectDnsResolver.ParseResponse(direct, id, host));
        Assert.Equal(new[] { IPAddress.Parse("192.0.2.30") }, DirectDnsResolver.ParseResponse(direct, id, "NODE.example.test."));
        // CNAME chain (compressed and uncompressed names); an unrelated A record is ignored.
        var chained = DnsReply(id, host, answers: [
            Record(QuestionPointer, 5, Name("edge.cdn.test")), Record(Name("edge.cdn.test"), 5, Name("pop.cdn.test")),
            Record(Name("pop.cdn.test"), 1, [192, 0, 2, 31]), Record(Name("other.test"), 1, [192, 0, 2, 99])]);
        Assert.Equal(new[] { IPAddress.Parse("192.0.2.31") }, DirectDnsResolver.ParseResponse(chained, id, host));
        // Our reply but unusable: RCODE != 0 and truncated (TC) replies are never used, even with answers.
        Assert.Empty(DirectDnsResolver.ParseResponse(DnsReply(id, host, rcode: 3), id, host)!);
        Assert.Empty(DirectDnsResolver.ParseResponse(DnsReply(id, host, flags2: 0x82, answers: [Record(QuestionPointer, 1, [192, 0, 2, 32])]), id, host)!);
        // Not a reply to this query.
        Assert.Null(DirectDnsResolver.ParseResponse(direct, 0x4321, host)); // wrong ID
        Assert.Null(DirectDnsResolver.ParseResponse(DnsReply(id, "evil.example.test", answers: [Record(QuestionPointer, 1, [203, 0, 113, 1])]), id, host)); // question mismatch
        Assert.Null(DirectDnsResolver.ParseResponse(DnsReply(id, host, flags2: 0x00), id, host)); // a query, not a response
        for (int length = 0; length < direct.Length; length++) Assert.Null(DirectDnsResolver.ParseResponse(direct.AsSpan(0, length), id, host)); // truncated buffers
        var loop = DnsReply(id, host, answers: [Record([0xC0, 0x40], 1, [192, 0, 2, 33])]); // forward/self pointer
        Assert.Null(DirectDnsResolver.ParseResponse(loop, id, host));
        Assert.True(DirectDnsResolver.IsUsableNodeAddress(IPAddress.Parse("192.0.2.1")));
        Assert.True(DirectDnsResolver.IsUsableNodeAddress(IPAddress.Parse("10.0.0.5")));
        foreach (var bad in new[] { "0.0.0.0", "0.1.2.3", "127.0.0.1", "169.254.10.1", "224.0.0.251", "239.1.1.1", "240.0.0.1", "255.255.255.255", "::1" })
            Assert.False(DirectDnsResolver.IsUsableNodeAddress(IPAddress.Parse(bad)), bad);
    }
    [Fact] public async Task PauseStopAndSnapshotGetThroughWhileManySlowChecksHoldThePipe()
    {
        string directory = NewDirectory(); string pipeName = "WindowSocks.Tests." + Guid.NewGuid().ToString("N");
        var config = Emulators(1);
        config.Proxies.AddRange(Enumerable.Range(1, 19).Select(i => new ProxyProfile { Name = $"節點{i}", Host = "127.0.0.1", Port = 31000 + i }));
        new ConfigStore(directory).Save(config);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lifetime = new Lifetime();
        try {
            using var service = new Controller(directory, measureProxy: async (p, _, ct) => { await release.Task.WaitAsync(ct); return Ready(p.Id, DateTimeOffset.UtcNow); });
            using var worker = new PipeWorker(service, NullLogger<PipeWorker>.Instance, lifetime, pipeName);
            await worker.StartAsync(default);
            try {
                var checks = config.Proxies.Select(p => PipeTransport.CallAsync<ProbeResult>(Command.Create("probe", new ProxyRequest(p.Id)), default, pipeName)).ToArray();
                // Checks beyond the slow-call budget are answered at once with a recognisable busy signal.
                await Until(() => Task.FromResult(checks.Count(t => t.IsCompleted) >= checks.Length - PipeWorker.MaxSlowHandlers));
                Assert.All(checks.Where(t => t.IsCompleted), t => Assert.IsType<ServiceBusyException>(t.Exception!.InnerException));
                async Task<T> Call<T>(string action, object data) {
                    var watch = Stopwatch.StartNew();
                    var result = await PipeTransport.CallAsync<T>(Command.Create(action, data), default, pipeName).WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"{action} took {watch.Elapsed}");
                    return result;
                }
                Assert.Equal(20, (await Call<Snapshot>("snapshot", new { })).Proxies.Length);
                Assert.True(await Call<bool>("pause", new TargetRequest(config.Bindings[0].TargetKey)));
                Assert.False(new ConfigStore(directory).Load().Bindings[0].Enabled);
                Assert.True(await Call<bool>("stopService", new { }));
                await Until(() => Task.FromResult(lifetime.Stops == 1));
                release.TrySetResult();
                var outcomes = await Task.WhenAll(checks.Select(async t => { try { return (await t).Ready; } catch (ServiceBusyException) { return false; } }));
                Assert.Equal(PipeWorker.MaxSlowHandlers, outcomes.Count(ready => ready));
            } finally { release.TrySetResult(); await worker.StopAsync(default); }
        } finally { release.TrySetResult(); NativeEngine.Core_ReplacePolicy([], 0, "\0\0"); Directory.Delete(directory, true); }
    }
    [Fact] public async Task MonitorStopsCleanlyOnShutdownWithoutRequestingARestart()
    {
        string directory = NewDirectory(); var lifetime = new Lifetime(); int exitCode = Environment.ExitCode;
        try {
            using var service = new Controller(directory);
            using var worker = new MonitorWorker(service, NullLogger<MonitorWorker>.Instance, lifetime);
            await worker.StartAsync(default);
            await Task.Delay(2500); // at least one tick
            await worker.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(30));
            // Only an unexpected failure that ends the loop requests a restart with an error exit code.
            Assert.Equal(0, lifetime.Stops); Assert.Equal(exitCode, Environment.ExitCode);
        } finally { Environment.ExitCode = exitCode; NativeEngine.Core_ReplacePolicy([], 0, "\0\0"); Directory.Delete(directory, true); }
    }
    private sealed class Lifetime : IHostApplicationLifetime
    {
        public int Stops;
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => Interlocked.Increment(ref Stops);
    }
}
