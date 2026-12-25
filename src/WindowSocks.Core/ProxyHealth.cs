namespace WindowSocks.Core;

// Who asked for a check. Only the service's own spaced scheduler may add a failure that stops routing;
// checks requested from the window update the display and can only clear failures.
public enum ProbeSource { Scheduled, OnDemand }
// Why the TCP leg failed. Soft: the node accepted the SOCKS CONNECT but the exit-IP service failed or timed out.
// Hard: the node could not be reached, rejected authentication or refused every CONNECT.
public enum ProbeFailureKind { None, Soft, Hard }
public enum ProbeOutcome { Ready, UdpOnly, Soft, Hard, Pending }

public sealed record ProxyHealthStatus(Guid ProxyId, bool Routing, string State, int CountedFailures,
    DateTimeOffset? LastVerified, DateTimeOffset? LastAnswered, DateTimeOffset? NextCheck, bool Recovering)
{
    // In use, but the line does not answer. Its games stay on it and continue when it is back.
    public bool LineDown { get; init; }
    // No check has passed or failed yet, as right after the service started: nothing is known against the node.
    // A node that answered without passing (UDP away, exit not verified) has been checked.
    [System.Text.Json.Serialization.JsonIgnore] public bool Unchecked => !Routing && LastVerified is null && LastAnswered is null && CountedFailures == 0;
}

public static class ProxyHealth
{
    public const int BlockingFailures = 2;
    public static ProbeOutcome Classify(ProbeResult result) =>
        result.UdpPending ? ProbeOutcome.Pending : result.Ready ? ProbeOutcome.Ready : result.Tcp ? ProbeOutcome.UdpOnly :
        result.TcpFailure == ProbeFailureKind.Soft ? ProbeOutcome.Soft : ProbeOutcome.Hard;
    // TCP passed, or only the echo service failed after the node accepted the SOCKS CONNECT.
    public static bool ProxyAnswered(ProbeResult result) => Classify(result) is ProbeOutcome.Ready or ProbeOutcome.UdpOnly or ProbeOutcome.Soft;
    // Native flow stages pointing at the upstream itself: cannot connect, SOCKS negotiation, send to node, UDP associate.
    public static bool IsProxyDialFailure(uint stage) => stage is 20 or 21 or 25 or 27;
    public static bool CanRoute(ProbeResult? latest, DateTimeOffset? lastSuccess, int failures, DateTimeOffset now)
    {
        if (latest is null || now - latest.At >= ProbeTiming.HealthValidity) return false;
        if (latest.Ready) return true;
        // Grace protects an already verified session; a first failed check must never open quarantine.
        if (lastSuccess is not { } success) return false;
        // UDP-only and echo-service failures keep TCP routing; traffic still goes to the node only.
        if (ProxyAnswered(latest)) return true;
        return now - success < ProbeTiming.HealthValidity && failures < BlockingFailures;
    }
}

// Service-side routing health for each node. Not thread-safe: the controller uses it under its configuration gate.
public sealed class ProxyHealthTracker
{
    public const int PassiveFailureThreshold = 3;
    public static readonly TimeSpan PassiveWindow = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan PassiveCooldown = TimeSpan.FromMinutes(2);
    private sealed class Entry
    {
        public ProbeResult? Latest;
        public DateTimeOffset? LastReady, LastAnswered, LastCountedFailure, LastScheduled, LastPassiveRequest, InUseSince, LastRecoveryProbe;
        public int CountedFailures, Consecutive, ConsecutiveSoft;
        public DateTimeOffset NextDue = DateTimeOffset.MinValue;
        public bool Recovering, GraceEligible;
        // Passed its checks and carries a game, the global proxy or a virtual machine right now. A check can be wrong or
        // late, and a connection that still works must not be closed because of one: from here on only the line decides.
        // Traffic keeps going to this node only, so a dead line shows as a failed connection and never as a direct one.
        public bool Carrying;
        public readonly Queue<DateTimeOffset> DialFailures = new();
    }
    private readonly Dictionary<Guid, Entry> entries = [];
    private DateTimeOffset? graceStarted;
    private DateTimeOffset graceUntil = DateTimeOffset.MinValue;
    private Entry Get(Guid id) { if (!entries.TryGetValue(id, out var entry)) entries[id] = entry = new(); return entry; }

    public DateTimeOffset? RecoveryUntil(DateTimeOffset now) => now < graceUntil ? graceUntil : null;
    public bool IsDue(Guid id, DateTimeOffset now) => !entries.TryGetValue(id, out var entry) || entry.NextDue <= now;
    public int CountedFailures(Guid id) => entries.TryGetValue(id, out var entry) ? entry.CountedFailures : 0;
    public void Forget(Guid id) => entries.Remove(id);
    // Nodes currently carrying bindings, global or VMware traffic. Only those may keep a stale route until re-checked.
    public void TrackUse(IEnumerable<Guid> ids, DateTimeOffset now)
    {
        var used = ids.ToHashSet();
        foreach (var id in used) { var entry = Get(id); entry.InUseSince ??= now; NoteCarrying(entry, now); }
        foreach (var (id, entry) in entries) if (!used.Contains(id)) { entry.InUseSince = null; entry.Carrying = false; }
    }
    private void NoteCarrying(Entry entry, DateTimeOffset now) => entry.Carrying |= entry.InUseSince is not null && (InGrace(entry, now) || RoutesWithoutGrace(entry, now));
    // Returns true when this result was counted as a line failure (which keeps an unused node from being taken into use).
    public bool Record(Guid id, ProbeResult result, ProbeSource source, DateTimeOffset now)
    {
        var outcome = ProxyHealth.Classify(result);
        if (outcome == ProbeOutcome.Pending) return false;
        var entry = Get(id); entry.Latest = result; bool counted = false;
        if (source == ProbeSource.Scheduled) entry.LastScheduled = now;
        if (outcome == ProbeOutcome.Ready) entry.LastReady = now;
        // Soft: the relay carried data but no exit IP was verified. It keeps the route fresh, never clears failures,
        // and several consecutive scheduled softs count as one hard failure (a node that cannot reach its exit).
        if (outcome != ProbeOutcome.Hard) entry.LastAnswered = now;
        if (outcome is ProbeOutcome.Ready or ProbeOutcome.UdpOnly) { entry.CountedFailures = 0; entry.LastCountedFailure = null; entry.ConsecutiveSoft = 0; }
        else if (source == ProbeSource.Scheduled) {
            bool countable = outcome == ProbeOutcome.Hard;
            if (outcome == ProbeOutcome.Soft && ++entry.ConsecutiveSoft >= ProbeTiming.SoftFailuresPerCount) { countable = true; entry.ConsecutiveSoft = 0; }
            else if (outcome == ProbeOutcome.Hard) entry.ConsecutiveSoft = 0;
            if (countable && !InGrace(entry, now) && (entry.LastCountedFailure is not { } last || now - last >= ProbeTiming.FailureSpacing)) {
                entry.CountedFailures++; entry.LastCountedFailure = now; counted = true;
            }
        }
        if (outcome == ProbeOutcome.Ready) { entry.Consecutive = 0; entry.Recovering = false; entry.NextDue = now + ProbeTiming.RefreshInterval; }
        else if (source == ProbeSource.Scheduled) { entry.Consecutive++; entry.NextDue = now + ProbeTiming.ServiceRetryDelay(entry.Consecutive, entry.Recovering, entry.InUseSince is not null); }
        else ScheduleSoon(entry, now);
        NoteCarrying(entry, now);
        return counted;
    }
    // A failed or incomplete window check asks the scheduler for its own spaced verification.
    public void ScheduleSoon(Guid id, DateTimeOffset now) => ScheduleSoon(Get(id), now);
    private static void ScheduleSoon(Entry entry, DateTimeOffset now)
    {
        var soon = now + ProbeTiming.ServiceRetryDelay(1, entry.Recovering);
        if (entry.NextDue > soon) entry.NextDue = soon;
    }
    public void RequestProbe(Guid id, DateTimeOffset now) { var entry = Get(id); if (entry.NextDue > now) entry.NextDue = now; }
    // A scheduled check that ended without a result (error, invalidated by a setting change) retries with backoff, uncounted.
    public void NoteIncomplete(Guid id, DateTimeOffset now)
    {
        var entry = Get(id); entry.Consecutive++;
        var next = now + ProbeTiming.ServiceRetryDelay(entry.Consecutive, entry.Recovering, entry.InUseSince is not null);
        // Keep an earlier pending request; only an already-due entry is pushed back (no retry storm on a failing check).
        if (entry.NextDue <= now || entry.NextDue > next) entry.NextDue = next;
    }
    // Passive health: repeated dial failures seen by the engine trigger an immediate scheduled re-check (rate limited).
    public bool NoteDialFailure(Guid id, DateTimeOffset at, DateTimeOffset now)
    {
        if (now - at > PassiveWindow) return false;
        var entry = Get(id); entry.DialFailures.Enqueue(at);
        while (entry.DialFailures.Count > 0 && (now - entry.DialFailures.Peek() > PassiveWindow || entry.DialFailures.Count > 64)) entry.DialFailures.Dequeue();
        if (entry.DialFailures.Count < PassiveFailureThreshold || entry.LastPassiveRequest is { } last && now - last < PassiveCooldown) return false;
        entry.LastPassiveRequest = now; entry.DialFailures.Clear(); RequestProbe(id, now);
        return true;
    }
    // Resume or network change: routes that were usable keep routing for a short grace while every used node is re-checked quickly.
    // Returns true when a new grace window opened. Within a burst the total grace never exceeds the cap from its first event;
    // a new window opens only after the cool-down, and each node is re-probed at most once per minimum interval.
    public bool BeginRecovery(IEnumerable<Guid> ids, DateTimeOffset now)
    {
        bool opened = false;
        if (now < graceUntil && graceStarted is { } started) {
            var until = now + ProbeTiming.NetworkRecoveryGrace; var cap = started + ProbeTiming.MaxNetworkRecoveryGrace;
            if (until > graceUntil) graceUntil = until < cap ? until : cap;
        }
        else if (graceStarted is not { } previous || now - previous >= ProbeTiming.NetworkRecoveryCooldown) {
            graceStarted = now; graceUntil = now + ProbeTiming.NetworkRecoveryGrace; opened = true;
            foreach (var entry in entries.Values) entry.GraceEligible = RoutesWithoutGrace(entry, now);
        }
        foreach (var id in ids) {
            var entry = Get(id);
            if (entry.LastRecoveryProbe is { } last && now - last < ProbeTiming.MinRecoveryProbeInterval && now >= last) continue;
            entry.LastRecoveryProbe = now; entry.Recovering = true; entry.Consecutive = 0; entry.NextDue = now;
        }
        return opened;
    }
    public bool CanRoute(Guid id, DateTimeOffset now) => entries.TryGetValue(id, out var entry) && (entry.Carrying || InGrace(entry, now) || RoutesWithoutGrace(entry, now));
    // In use, but its own spaced checks keep failing.
    public bool LineDown(Guid id) => entries.TryGetValue(id, out var entry) && entry.Carrying && entry.CountedFailures >= ProxyHealth.BlockingFailures;
    private bool InGrace(Entry entry, DateTimeOffset now) => now < graceUntil && entry.GraceEligible;
    private static bool RoutesWithoutGrace(Entry entry, DateTimeOffset now)
    {
        // Never fully verified (TCP and UDP) since start or since the node changed: a failed first check never opens quarantine.
        if (entry.LastReady is not { } verified || entry.CountedFailures >= ProxyHealth.BlockingFailures) return false;
        var answered = entry.LastAnswered ?? verified;
        if (now - answered < ProbeTiming.HealthValidity) return true;
        // A gap (sleep, stalled scheduler) never cuts a route that was in use before at least one scheduled attempt completes after it.
        return entry.InUseSince is { } since && since - answered < ProbeTiming.HealthValidity &&
            (entry.LastScheduled is not { } attempt || attempt - answered < ProbeTiming.HealthValidity);
    }
    public ProxyHealthStatus Status(Guid id, DateTimeOffset now)
    {
        if (!entries.TryGetValue(id, out var entry)) return new(id, false, "尚未檢測", 0, null, null, null, false);
        bool routing = CanRoute(id, now), grace = InGrace(entry, now);
        var outcome = entry.Latest is { } latest ? ProxyHealth.Classify(latest) : ProbeOutcome.Pending;
        string state = entry.LastReady is null ? "尚未通過 TCP／UDP 完整檢測，保持封鎖"
            : grace && outcome is ProbeOutcome.Hard ? "網路恢復中，沿用上次通過的檢測結果"
            : !routing ? entry.CountedFailures >= ProxyHealth.BlockingFailures ? "連續檢測失敗，已封鎖；未改走直連" : "檢測結果已過期，已封鎖；未改走直連"
            : entry.CountedFailures >= ProxyHealth.BlockingFailures ? "線路中斷，持續自動重試；保留既有連線，未改走直連"
            : outcome == ProbeOutcome.UdpOnly ? "UDP 異常；TCP 繼續轉送"
            : outcome == ProbeOutcome.Soft ? "出口檢測服務未回應；節點可轉送資料，繼續轉送"
            : entry.CountedFailures > 0 ? $"檢測失敗 {entry.CountedFailures} 次，等待重試"
            : outcome == ProbeOutcome.Hard ? "手動檢測未通過；等待背景重新檢測"
            : "正常";
        return new(id, routing, state, entry.CountedFailures, entry.LastReady, entry.LastAnswered,
            entry.NextDue == DateTimeOffset.MinValue ? null : entry.NextDue, grace || entry.Recovering);
    }
    public bool UdpDegraded(Guid id) => entries.TryGetValue(id, out var entry) && entry.Latest is { } latest && ProxyHealth.Classify(latest) == ProbeOutcome.UdpOnly;
}
