namespace WindowSocks.Core;

public sealed record ProxyRuleItem(string Key, string Name, string Type, string Allocation, string Capacity, string Members, string State, string Detail)
{
    // Identification colour of a sandbox or browser instance (null for other rules).
    public string? Color { get; init; }
}
public sealed record DeleteRuleRequest(string Key);

public static class ProxyRules
{
    public static bool HasAutomatic(AutoProxyRule rule, IEnumerable<InstanceBinding> bindings) => rule.Configured || rule.Enabled || rule.Kind is "Emulator" or "EmulatorSequence" || rule.Pattern.Length > 0 || rule.ClientPath.Length > 0 || rule.EmulatorAssignments.Length > 0 || bindings.Any(b => b.AutoManaged);
    public static ProxyRuleItem[] List(Snapshot state)
    {
        var rows = new List<ProxyRuleItem>(); var rule = state.AutoProxy;
        if (HasAutomatic(rule, state.Bindings)) {
            bool fixedMode = rule.Kind == "Emulator";
            string type = rule.Kind switch { "GameGroup" or "Process" => "遊戲／程式", _ => "模擬器" };
            string name = rule.Kind switch { "Process" => rule.Pattern, "GameGroup" => rule.Pattern + " ＋ " + rule.ClientPath, "Emulator" => "模擬器固定分配", "EmulatorSequence" when rule.EmulatorKind == "MuMu" => "MuMu 啟動順序", _ => "雷電啟動順序" };
            rows.Add(new("automatic", name, type, fixedMode ? "固定窗口" : rule.Kind is "LDPlayer" or "EmulatorSequence" ? "依啟動順序" : "自動匹配", fixedMode ? "依固定對應" : rule.ProxyCapacities.Count > 0 ? "各線路自訂數量" : $"每條線路 {rule.PerProxy} 個", fixedMode ? $"{rule.EmulatorAssignments.Length} 個固定窗口" : $"{state.Bindings.Count(b => b.AutoManaged)} 個管理中", state.HasPendingEmulatorConfiguration ? "等待服務套用" : rule.Enabled ? "已啟用" : "已暫停", state.AutoProxyStatus));
        }
        if (state.Vmware is { } vm && vm.Settings.Machines.Length > 0 && !vm.Settings.RuleDeleted) {
            var settings = vm.Settings;
            rows.Add(new("vmware", "VMware 虛擬機代理", "虛擬機", settings.ByStartup ? "依啟動順序" : "固定虛擬機", settings.ByStartup ? $"每 IP {settings.PerProxy} 個窗口" + (settings.OverflowToLocal ? " · 超額本地" : "") : "依固定對應", $"{settings.Machines.Length} 台虛擬機", !state.Diagnostics.ServiceOnline ? "待服務連線" : settings.PendingPreparation ? settings.PreparationError.Length > 0 ? "已儲存 · 準備未完成" : "已儲存 · 等待準備" : !settings.Enabled ? "已暫停" : !vm.Prepared ? "尚未準備" : "已啟用", string.Join("、", settings.Machines.Select(m => m.Name.Length > 0 ? m.Name : System.IO.Path.GetFileNameWithoutExtension(m.VmxPath))) + "；" + vm.Detail));
        }
        var sandboxColors = InstanceColors.ForSandboxes(state.SandboxInstances);
        var browserColors = InstanceColors.ForBrowsers(state.BrowserInstances);
        rows.AddRange(state.SandboxInstances.Select(p => {
            var status = state.SandboxStatuses.FirstOrDefault(s => s.Id == p.Id);
            return new ProxyRuleItem(p.TargetKey, p.Name, "桌面沙盒", p.UseLocalNetwork ? "跟隨全局代理（未指定節點）" : "固定線路", p.UseLocalNetwork ? state.GlobalProxy.Enabled ? "全局節點出口" : "本機網路（全局未開）" : ExitWithNode(state, p.ProxyId, status?.Network?.TcpExit), "1 個隔離實例", status?.State ?? "未啟動", p.LauncherPath) { Color = InstanceColors.Hex(sandboxColors[p.Id]) };
        }));
        rows.AddRange(state.BrowserInstances.Select(p => {
            var status = state.BrowserStatuses.FirstOrDefault(s => s.Id == p.Id);
            return new ProxyRuleItem(p.TargetKey, p.Name, "瀏覽器多開", "固定節點", ExitWithNode(state, p.ProxyId), "1 個瀏覽器實例", status?.State ?? "未啟動", BrowserCatalog.DisplayName(p.Browser) + " · " + p.MirrorDirectory) { Color = InstanceColors.Hex(browserColors[p.Id]) };
        }));
        rows.AddRange(state.Bindings.Where(b => !b.AutoManaged && b.Kind is not ("Sandbox" or "Browser")).Select(b => new ProxyRuleItem("binding:" + b.TargetKey, b.Name, EmulatorCatalog.IsEmulator(b.Kind) ? "模擬器" : "一般程序", "指定代理", b.SharedProxy ? "共用 IP" : "專用 IP", "1 個窗口", b.Enabled ? "已啟用" : "已暫停", b.Path)));
        return rows.ToArray();
    }
    // Verified exit IP of the node (for sandboxes the one seen inside the sandbox, when reported), then the node name.
    public static string ExitWithNode(Snapshot state, Guid proxyId, string? inside = null)
    {
        var node = state.Proxies.FirstOrDefault(n => n.Id == proxyId);
        if (node is null) return "節點已移除";
        string name = node.Name.Length > 0 ? node.Name : node.Endpoint;
        string? exit = !string.IsNullOrEmpty(inside) ? inside : state.Probes.FirstOrDefault(r => r.ProxyId == proxyId)?.TcpExit;
        return string.IsNullOrEmpty(exit) ? $"出口未驗證（{name}）" : $"{exit}（{name}）";
    }
    public static SavedConfig Delete(SavedConfig current, string key)
    {
        if (key == "automatic") return current with { AutoProxy = new(), PendingEmulatorRule = null, Bindings = current.Bindings.Where(b => !b.AutoManaged).ToList(), GameGroups = [], AutoExcludedTargets = [], AutoExcludedDescendants = [] };
        if (key == "vmware") return current with { Vmware = current.Vmware with { Enabled = false, PendingPreparation = false, RuleDeleted = true }, VmwareSessions = [] };
        if (key.StartsWith("binding:", StringComparison.Ordinal)) {
            string target = key[8..];
            if (!current.Bindings.Any(b => b.TargetKey == target)) throw new InvalidOperationException("此規則已移除，請重新整理。");
            return current with { Bindings = current.Bindings.Where(b => b.TargetKey != target).ToList(), AutoExcludedTargets = current.AutoExcludedTargets.Append(target).Distinct().ToList() };
        }
        throw new InvalidOperationException("無法辨識要刪除的規則。");
    }
}
