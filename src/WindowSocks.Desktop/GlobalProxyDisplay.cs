using System;
using System.Linq;
using WindowSocks.Core;

namespace WindowSocks.Desktop;

public sealed record GlobalProxyDisplay
{
    public string Title { get; init; } = "全局未開啟";
    public string Hint { get; init; } = "";
    public string Foreground { get; init; } = "#68778C";
    public string Background { get; init; } = "#FFFFFF";
    public string Border { get; init; } = "#E7ECF3";
    public bool ShowBanner { get; init; }
    public bool ShowNode { get; init; }
    public bool CanStop { get; init; }
    // The service died and Windows holds the block it left behind; the user may lift it.
    public bool CanRelease { get; init; }
    public string NodeName { get; init; } = "";
    public string ExitLabel { get; init; } = "實際 IP";
    public string ExitIp { get; init; } = "未驗證";
    public string ExitHint { get; init; } = "";
    public string AccountPort { get; init; } = "—";
    public string EntryIp { get; init; } = "—";
    public string RemotePolicy { get; init; } = "";
    public string LanPolicy { get; init; } = "";
    public string Detail { get; init; } = "";

    public static GlobalProxyDisplay From(Snapshot current, bool online, Snapshot? lastConnected = null, bool heldBlock = false) =>
        Themed(Compose(current, online, lastConnected, heldBlock), System.Windows.Forms.SystemInformation.HighContrast);

    // Under Windows High Contrast the banner uses the system text/background colours instead of
    // the brand tints, which would otherwise ignore the user's theme. The normal look is unchanged.
    public static GlobalProxyDisplay Themed(GlobalProxyDisplay display, bool highContrast)
    {
        if (!highContrast) return display;
        static string Hex(System.Drawing.Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";
        return display with { Foreground = Hex(System.Drawing.SystemColors.WindowText), Background = Hex(System.Drawing.SystemColors.Window), Border = Hex(System.Drawing.SystemColors.WindowFrame) };
    }

    private static GlobalProxyDisplay Compose(Snapshot current, bool online, Snapshot? lastConnected, bool heldBlock)
    {
        bool connected = online && current.Diagnostics.ServiceOnline;
        var source = connected ? current : lastConnected;
        var settings = source?.GlobalProxy;
        var profile = source?.Proxies.FirstOrDefault(p => p.Id == settings?.ProxyId);
        var probe = source?.Probes.FirstOrDefault(p => p.ProxyId == profile?.Id);
        bool enabled = settings?.Enabled == true;
        bool engine = connected && current.Diagnostics.EngineRunning;
        var result = new GlobalProxyDisplay {
            ShowBanner = enabled,
            ShowNode = enabled && profile is not null,
            CanStop = connected && enabled,
            NodeName = profile?.Name ?? (enabled ? "指定節點不存在" : ""),
            ExitIp = string.IsNullOrWhiteSpace(probe?.TcpExit) ? "未驗證" : probe.TcpExit,
            ExitLabel = !connected ? "上次實際 IP" : probe is not null && ProbeTiming.IsStale(probe.At, DateTimeOffset.UtcNow) ? "實際 IP（已過期）" : "實際 IP",
            ExitHint = probe is null ? "尚無節點 TCP 出口檢測結果。" : $"節點 TCP 出口檢測：{probe.At.ToLocalTime():yyyy-MM-dd HH:mm:ss}。各程式的實際出口仍須從程式內確認。",
            AccountPort = profile is null ? "—" : $"{(string.IsNullOrEmpty(profile.Username) ? "免帳號" : profile.Username)}／{profile.Port}",
            EntryIp = profile?.Host ?? "—",
            Detail = connected ? current.GlobalProxyStatus : "背景服務未連線，無法確認目前代理與封鎖狀態。" + (enabled ? "顯示上次連線取得的節點資料。" : "")
        };
        if (!connected && enabled && heldBlock && source!.GlobalGuarded) return result with {
            Title = "服務中斷，外網已擋住", CanRelease = true,
            Hint = "為避免露出真實 IP，已暫停連外網。背景服務會自動重新啟動並接續；若一直沒有恢復，可按「恢復本地網路」，或重新啟動電腦。",
            Detail = "背景服務意外中斷，Windows 正擋住其餘程式的外網連線。",
            RemotePolicy = $"遠控直連：{(settings!.BypassRemoteControl ? "維持" : "關閉")}", LanPolicy = $"區網直連：{(settings.BypassLan ? "維持" : "關閉")}",
            Foreground = "#B5473C", Background = "#FFF3F1", Border = "#F3CCC6"
        };
        if (!connected) return Warning(result with {
            Title = "全局狀態未確認", Hint = enabled ? "背景服務未連線；以下為上次節點資料，當前狀態未確認。" : "背景服務未連線，請重新連線後確認。",
            RemotePolicy = enabled ? $"遠控直連：上次{(settings!.BypassRemoteControl ? "開啟" : "關閉")}" : "遠控直連：未確認",
            LanPolicy = enabled ? $"區網直連：上次{(settings!.BypassLan ? "開啟" : "關閉")}" : "區網直連：未確認"
        });
        if (!enabled) return settings?.ExpiryFallbackOn.HasValue == true ? result with { Title = "全局已切回本地" } : result;
        result = result with {
            RemotePolicy = !settings!.BypassRemoteControl ? "遠控直連：關閉"
                : !current.SupportsRemoteControlBypass ? "遠控直連：待更新核心"
                : !engine ? "遠控直連：待核心啟用" : "遠控直連：開啟",
            LanPolicy = $"區網直連：{(settings.BypassLan ? "開啟" : "關閉")}"
        };
        if (current.SupportsGlobalExpiryFallback && settings.RdHostDirect != settings.BypassRemoteControl) {
            string host = !settings.RdHostDirect ? "隨全局" : !current.SupportsRemoteControlBypass ? "待更新核心" : !engine ? "待核心啟用" : "直連";
            result = result with { RemotePolicy = $"{result.RemotePolicy} · Host {host}" };
        }
        if (!engine) return Warning(result with { Title = "全局尚未生效", Hint = "全局設定已開啟，代理核心尚未執行。" });
        if (profile is null) return Warning(result with { Title = "全局代理受阻", Hint = "找不到指定節點，請重新選擇節點。" });

        // Compatibility with 0.1.9–0.1.18 services. Match the complete state prefix,
        // including the node name, rather than mistaking a name for a routing result.
        bool? routing = current.GlobalProxyRouting;
        if (routing is null) {
            string prefix = $"全局：{profile.Name} · ";
            if (current.GlobalProxyStatus.StartsWith(prefix + "代理執行中 · ", StringComparison.Ordinal)) routing = true;
            else if (current.GlobalProxyStatus.StartsWith(prefix + "代理未通過檢測，外網保持封鎖 · ", StringComparison.Ordinal)) routing = false;
        }
        if (routing is null) return Warning(result with { Title = "全局狀態未確認", Hint = "已開啟全局設定，尚未確認節點狀態。" });
        if (!routing.Value && current.ProxyHealthStatuses.Any(h => h.ProxyId == profile.Id && h.Unchecked)) return Warning(result with { Title = "正在檢測節點", Hint = "通過後自動接續，完成前其餘外網暫停連線。" });
        if (!routing.Value) return result with {
            Title = "全局外網已封鎖", Hint = "節點檢測未通過，其餘外網保持封鎖。",
            Foreground = "#B5473C", Background = "#FFF3F1", Border = "#F3CCC6"
        };
        if (current.ComputerOffline || current.ProxyHealthStatuses.Any(h => h.ProxyId == profile.Id && h.LineDown)) return result with {
            Title = current.ComputerOffline ? "電腦網路中斷" : "全局線路中斷",
            Hint = current.ComputerOffline ? "這台電腦目前無法連上網路，不是單一線路的問題。網路恢復後會自動接續。" : "節點沒有回應，正在自動重試；恢復後自動接續，期間不會改走直連。",
            Foreground = "#B5473C", Background = "#FFF3F1", Border = "#F3CCC6"
        };
        return result with {
            Title = "全局代理中", Hint = current.VpnActive ? "VPN 模式：所有程式經虛擬網卡「xa sk5」使用此節點，不攔截其他程式。"
                : "其餘 IPv4 TCP／UDP 使用此節點；指定窗口規則優先。" + (current.VpnBlocker.Length > 0 ? $"VPN 模式暫停：{current.VpnBlocker}。" : ""),
            Foreground = "#218552", Background = "#EDF8F1", Border = "#BFE3CD"
        };
    }
    private static GlobalProxyDisplay Warning(GlobalProxyDisplay result) => result with { Foreground = "#A36D14", Background = "#FFF8EB", Border = "#EED9AD" };

    public static string Duration(Snapshot? current, bool online, DateTimeOffset now)
    {
        if (current is null || !online || !current.Diagnostics.ServiceOnline) return "未確認";
        if (!current.GlobalProxy.Enabled || !current.Diagnostics.EngineRunning || current.GlobalProxyRouting == false) return "—";
        if (current.GlobalProxyRouting is null || current.GlobalProxyConnectedAt is null) return "待服務提供";
        return ProxySessionTracker.Duration(current.GlobalProxyConnectedAt, now);
    }
}
