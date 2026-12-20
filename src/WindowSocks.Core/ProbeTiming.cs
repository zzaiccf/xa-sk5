namespace WindowSocks.Core;

public static class ProbeTiming
{
    public const int MaxConcurrentProbes = 5;
    public const int MaxSupplementalProbes = 2;
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(5);
    // Keep verified routes alive through one failed scheduled check and its retry, without a direct fallback.
    public static readonly TimeSpan HealthValidity = RefreshInterval + RetryInterval + TimeSpan.FromMinutes(2);
    // Two counted scheduler failures must be at least this far apart; a burst of quick checks during one blip counts once.
    public static readonly TimeSpan FailureSpacing = TimeSpan.FromSeconds(20);
    // After resume or a network change the last verified result keeps routing while the service re-checks quickly.
    public static readonly TimeSpan NetworkRecoveryGrace = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan MaxNetworkRecoveryGrace = TimeSpan.FromMinutes(5);
    // Adapter flapping (Hyper-V/WSL/VPN, VMware NAT restarts) must not chain grace windows or re-probe every node per event.
    public static readonly TimeSpan NetworkRecoveryCooldown = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan MinRecoveryProbeInterval = TimeSpan.FromSeconds(10);
    // Consecutive scheduled soft failures (relay carries data, exit IP never verified) that count as one hard failure.
    public const int SoftFailuresPerCount = 3;
    // The first retry is never shorter than the counting spacing, so the second counted failure is the second retry.
    private static readonly TimeSpan[] failureBackoff = [TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60), TimeSpan.FromMinutes(2), RetryInterval];
    private static readonly TimeSpan[] recoveryBackoff = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(60), TimeSpan.FromMinutes(2), RetryInterval];
    // Desktop schedule: unchanged 30 min after success / 5 min after failure.
    public static TimeSpan NextInterval(bool ready) => ready ? RefreshInterval : RetryInterval;
    // Service scheduler: 20 s, 30 s, 60 s, 2 min, then 5 min; after resume/network change 5 s, 10 s, 20 s, 40 s first.
    public static TimeSpan ServiceRetryDelay(int consecutiveFailures, bool recovering = false)
    {
        var steps = recovering ? recoveryBackoff : failureBackoff;
        return steps[Math.Clamp(consecutiveFailures, 1, steps.Length) - 1];
    }
    // A node that carries traffic (bindings, global, VMware) is re-checked at least this often while it fails:
    // its traffic is blocked meanwhile, so a node that came back must not wait out the 5-minute backoff.
    public static readonly TimeSpan InUseRetryCap = TimeSpan.FromSeconds(30);
    public static TimeSpan ServiceRetryDelay(int consecutiveFailures, bool recovering, bool inUse)
    {
        var delay = ServiceRetryDelay(consecutiveFailures, recovering);
        return inUse && delay > InUseRetryCap ? InUseRetryCap : delay;
    }
    public static bool IsStale(DateTimeOffset at, DateTimeOffset now) => now - at >= RefreshInterval;
}
