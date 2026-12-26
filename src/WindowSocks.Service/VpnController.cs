using WindowSocks.Core;

namespace WindowSocks.Service;

// The global proxy as an ordinary VPN: one visible adapter that all programs use because the routes lead there. The
// packet driver is not loaded and no program is opened for it. A rule for a single program still needs the driver, so
// the two change places when such a rule comes or goes; they never run together. The block of the global guard spans
// the change, and nothing leaves directly in between.
public sealed partial class Controller
{
    private bool vpnEngine, vpnRouted, vpnLan;
    private string vpnError = "", vpnUnavailable = "";
    private int vpnFailures;

    // Why the adapter is not in use although the user chose VPN mode: a rule for one program, or Windows does not accept it.
    private string VpnBlocker() => vpnUnavailable.Length > 0 ? vpnUnavailable : VpnModePolicy.Blocker(config, VmwarePrepared);
    private bool VpnChosen(GlobalProxySettings global) => global is { Enabled: true, VpnMode: true } && VpnModePolicy.Blocker(config, VmwarePrepared).Length == 0;
    private bool VpnWanted => vpnUnavailable.Length == 0 && VpnChosen(config.GlobalProxy);
    private bool EngineFilesPresent => VpnWanted ? engineLifecycle.VpnPresent || engineLifecycle.DriverPresent : NativeEngine.DriverPresent;
    // An adapter that does not start by itself again must not leave the computer without its proxy: after three attempts the
    // driver carries it. The next service start, or the user applying the global settings, tries the adapter again.
    private bool GiveUpVpn()
    {
        if (!engineLifecycle.DriverPresent || engineLifecycle.VpnPresent && ++vpnFailures < 3) return false;
        vpnUnavailable = engineLifecycle.VpnPresent ? "VPN 網卡無法啟動" : "缺少 VPN 網卡元件（wintun.dll）";
        Log(vpnUnavailable + "，全局代理改用原本的方式繼續。重新套用全局設定會再試一次 VPN 模式。");
        return true;
    }

    private void StartVpnEngine()
    {
        if (!engineLifecycle.VpnPresent) throw new InvalidOperationException("缺少 wintun.dll，或核心版本不支援 VPN 模式。請重新安裝 xa sk5。");
        // An adapter that is gone (disabled or removed by hand) cannot be repaired, only replaced.
        if (started) LeaveEngine();
        globalSession.Synchronize(null, DateTimeOffset.UtcNow);
        sandboxFirewall?.WithdrawPermit();
        if (!engineLifecycle.StartVpn(Path.Combine(AppContext.BaseDirectory, NativeEngine.VpnLibrary))) {
            string reason = engineLifecycle.VpnMessage;
            engineError = $"VPN 網卡啟動失敗，Windows 錯誤 {engineLifecycle.Error}。";
            if (vpnError != engineError + reason) { vpnError = engineError + reason; Log(engineError + (reason.Length > 0 ? " " + reason : "")); }
            throw new InvalidOperationException(engineError);
        }
        lineage.Paused = true;
        started = vpnEngine = true; vpnRouted = false; engineFailureSince = null; vpnFailures = 0; vpnError = ""; engineError = "VPN 模式執行中（虛擬網卡 xa sk5）";
        sandboxFirewall?.AllowWhileHealthy();
        SyncGlobalGuard(); SyncVpnRoute();
    }
    // Stops whichever engine runs; the caller starts the other one or leaves it off.
    private void LeaveEngine()
    {
        bool vpn = vpnEngine;
        sandboxFirewall?.WithdrawPermit();
        globalSession.Synchronize(null, DateTimeOffset.UtcNow);
        engineLifecycle.Stop();
        if (engineLifecycle.Healthy) throw new InvalidOperationException($"停止目前的代理核心失敗（{engineLifecycle.Error}），沒有更換方式。");
        started = vpnEngine = vpnRouted = false; engineFailureSince = null; engineIdleSince = null; lineage.Paused = false;
        if (!vpn) ReleaseDriver(healthClock());
    }
    // Before rules are applied: the engine has to fit them.
    private void SyncEngineMode()
    {
        if (!started || vpnEngine == VpnWanted) return;
        bool vpn = !vpnEngine; string blocker = config.GlobalProxy is { Enabled: true, VpnMode: true } ? VpnBlocker() : "";
        // Switched off by the user: the block goes first. Some remote tools reconnect the moment the adapter disappears, and
        // one that meets the block then waits many seconds before it tries again.
        if (!config.GlobalProxy.Enabled) SyncGlobalGuard();
        LeaveEngine();
        if (!EngineNeeded) { engineError = EngineIdleText; return; }
        // The rules are applied in any case. The block stays until an engine runs, and the health check keeps trying.
        try { EnsureEngine(); } catch (InvalidOperationException ex) { engineError = ex.Message; return; }
        if (vpn != vpnEngine) return;
        Log(vpn ? "全局代理改用 VPN 模式：流量走虛擬網卡，不攔截其他程式。" : blocker.Length > 0 ? $"{blocker}，暫時改用原本的方式；不再需要時會自動回到 VPN 模式。" : "全局代理改用原本的方式。");
    }
    // Called after the guard was set, so that Windows already refuses the way around the adapter when programs are sent into
    // it. Should Windows not accept the guard, the traffic still belongs into the adapter; the guard is tried again.
    private void SyncVpnRoute()
    {
        if (!started || !vpnEngine || stopping) return;
        bool route = config.GlobalProxy.Enabled && engineLifecycle.Healthy, lan = config.GlobalProxy.BypassLan;
        if (route == vpnRouted && (!route || lan == vpnLan)) return;
        if (!engineLifecycle.RouteVpn(route, lan)) {
            string error = $"VPN 網卡的路由未設定（Windows 錯誤 {engineLifecycle.Error}），將自動重試。";
            if (vpnError != error) { vpnError = error; Log(error); }
            return;
        }
        vpnRouted = route; vpnLan = lan; vpnError = "";
    }
    // An event of the adapter names the program Windows lists for the socket. It is not opened, so there is no identity
    // that could belong to a rule, and there are no such rules in this mode.
    private void NoteVpnEvent(NativeEngine.FlowEvent raw, NetworkFlowEvent e)
    {
        if (raw.Proxy == 0) return; // a remote-control program that leaves directly
        string path = NativeEngine.ProgramPath(raw.Pid);
        NoteReach(raw, e, path, null);
        if (!config.GlobalProxy.Enabled || raw.Proxy != nativeIds.GetValueOrDefault(config.GlobalProxy.ProxyId)) return;
        string name = Path.GetFileName(path);
        disconnects.Note(e.StageCode == 4 ? e with { StageCode = 5 } : e, "global:" + name, name.Length > 0 ? name : "全局代理", path.Length > 0);
    }
}
