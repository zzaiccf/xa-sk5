namespace WindowSocks.Core;

public static class SandboxNetworkRules
{
    public static NativeEngine.Rule Build(SandboxInstanceProfile profile, ProcessIdentity process, uint proxy,
        bool enabled, bool conflicted, bool proxyReady) => new() {
        Pid = (uint)process.Pid, Created = (ulong)process.CreatedFileTime, Proxy = profile.UseLocalNetwork ? 0 : proxy,
        // Without its own node a sandbox follows the global proxy (3: the global fallback applies; with the
        // global proxy off that is the local network). Explicit direct (2) is no longer used for sandboxes.
        // Retain ancestry, no-Job and driver-health flags for BOTH network modes.
        Blocked = !enabled || conflicted ? 1u : profile.UseLocalNetwork ? profile.ProxyId == Guid.Empty ? 3u : 1u : proxyReady && proxy != 0 ? 0u : 1u, Reserved = 13
    };
}
