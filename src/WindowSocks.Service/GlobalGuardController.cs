using WindowSocks.Core;

namespace WindowSocks.Service;

// While the global proxy is on, Windows itself refuses direct connections whenever this service is not carrying
// them: a crashed or killed service leaves programs without a network instead of showing the real address.
// The block needs a running capture once, ends with the global proxy, and never survives a restart of the computer.
public sealed partial class Controller
{
    private static readonly TimeSpan RemoteImageInterval = TimeSpan.FromSeconds(10);
    // Null until the first update after start (a crashed run leaves its block behind); empty when nothing is blocked.
    private string? globalGuard;
    private string? globalGuardError;
    // Remote-control programs keep their connection. Windows knows programs by full path only, so every copy seen
    // running is remembered: one that is closed at the moment of a crash can still be opened then.
    private readonly HashSet<string> remoteImages = new(StringComparer.OrdinalIgnoreCase);
    private string remoteImageRules = "";
    private long remoteImagesRead;
    // Whether the previous run ended without lifting its block, as only a crash or a kill does.
    private bool blockedWhileDown;

    private bool GlobalGuarded => globalGuard is { Length: > 0 };

    private void SyncGlobalGuard()
    {
        if (sandboxFirewall is null || stopping) return;
        var global = config.GlobalProxy;
        try {
            if (!global.Enabled) {
                if (globalGuard is "") return;
                sandboxFirewall.ReleaseGlobal(); globalGuard = ""; globalGuardError = null; remoteImages.Clear(); remoteImageRules = "";
                return;
            }
            // Without capture nothing new is blocked, and a block left by a crashed run stays until capture is back.
            if (!started || !engineLifecycle.Healthy) return;
            ReadRemoteImages(global);
            string[] exempt = [.. remoteImages.Append(Environment.ProcessPath ?? "").Where(p => p.Length > 0).Order(StringComparer.OrdinalIgnoreCase)];
            string next = (global.BypassLan ? "lan" : "all") + "\n" + string.Join('\n', exempt);
            if (next.Equals(globalGuard, StringComparison.OrdinalIgnoreCase)) return;
            sandboxFirewall.GuardGlobal(global.BypassLan, exempt);
            globalGuard = next; globalGuardError = null;
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or EntryPointNotFoundException) {
            if (globalGuardError != ex.Message) { globalGuardError = ex.Message; Log("全局代理的服務中斷防護未更新，將自動重試：" + ex.Message); }
        }
    }
    private void ReadRemoteImages(GlobalProxySettings global)
    {
        string rules = RemoteControlBypass.PolicyImages(global); long now = Environment.TickCount64;
        if (rules == remoteImageRules && now - remoteImagesRead < RemoteImageInterval.TotalMilliseconds) return;
        if (rules != remoteImageRules) { remoteImages.Clear(); remoteImageRules = rules; }
        remoteImagesRead = now;
        remoteImages.UnionWith(RemoteControlBypass.RunningImages(global, ProcessCatalog.Names(), ProcessCatalog.ImagePath));
    }
    // Exit, stop and uninstall are the user's decision: the computer gets its normal network back.
    private void ReleaseGlobalGuard()
    {
        if (sandboxFirewall is null || globalGuard is "") return;
        try { sandboxFirewall.ReleaseGlobal(); globalGuard = ""; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or EntryPointNotFoundException) {
            Log("移除全局代理的服務中斷防護未完成，重新開機後會自動清除：" + ex.Message);
        }
    }
}
