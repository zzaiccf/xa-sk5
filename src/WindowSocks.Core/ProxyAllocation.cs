namespace WindowSocks.Core;

/// <summary>How many more windows a node can still take, as automatic assignment sees it.</summary>
/// <param name="Limit">Null when no rule sets a number of windows per node.</param>
/// <param name="ReservedBy">Who holds the node alone; empty when it can be shared.</param>
public sealed record ProxyAllocation(int Used, int? Limit, string ReservedBy = "")
{
    public const int MaximumWindows = 10;
    public int? Remaining => ReservedBy.Length > 0 ? 0 : Limit is { } limit ? Math.Max(0, limit - Used) : null;
    public string Label => ReservedBy.Length > 0 ? "專用" : Limit is not { } limit ? Used == 0 ? "未設上限" : $"已用 {Used}" :
        limit == 0 && Used == 0 ? "不分配" : Remaining == 0 ? $"已滿 {Used}/{limit}" : $"剩 {Remaining} / {limit}";
    public string Detail => ReservedBy.Length > 0 ? $"由{ReservedBy}專用，不再分配給其他窗口。" :
        Limit is not { } limit ? $"已分配 {Used} 個窗口。啟用自動代理規則後，會依規則顯示剩餘數量。" :
        limit == 0 ? $"規則設定為不分配新窗口；目前已分配 {Used} 個。" :
        $"可分配 {limit} 個，已用 {Used} 個，剩餘 {Remaining} 個。數量在「自動代理規則」調整。";
    // One entry per place on the node, true when taken.
    public bool[] Places => ReservedBy.Length > 0 || Limit is not { } limit ? [] : Enumerable.Range(0, limit).Select(i => i < Used).ToArray();
    public string Tone => ReservedBy.Length > 0 || Limit is null or 0 ? "neutral" : Remaining == 0 ? "full" : "free";
    // Fewest places first; nodes that are held alone or have no limit come last.
    public int SortKey => ReservedBy.Length > 0 ? 1000 : Remaining ?? 1001;

    public static ProxyAllocation For(Snapshot state, Guid id)
    {
        // A stopped sandbox or browser still owns its node, so profiles count as well as running bindings.
        var holders = state.Bindings.Where(b => b.ProxyId == id && !b.Idle)
            .Concat(state.SandboxInstances.Where(p => p.ProxyId == id).Select(p => new InstanceBinding { TargetKey = p.TargetKey, Kind = "Sandbox", Name = p.Name, ProxyId = id }))
            .Concat(state.BrowserInstances.Where(p => p.ProxyId == id).Select(p => new InstanceBinding { TargetKey = p.TargetKey, Kind = "Browser", Name = p.Name, ProxyId = id }))
            .DistinctBy(b => b.TargetKey, StringComparer.OrdinalIgnoreCase).ToList();
        // Running machines, plus fixed machines that keep their node while switched off.
        int machines = state.Vmware is not { } vmware ? 0 : vmware.Machines.Where(m => m.ProxyId == id && !m.UseLocalNetwork && m.Process.HasValue).Select(m => m.VmxPath)
            .Concat(vmware.Settings.ByStartup || vmware.Settings.RuleDeleted ? [] : vmware.Settings.Machines.Where(m => m.ProxyId == id && !m.UseLocalNetwork).Select(m => m.VmxPath)).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        int used = holders.Count + machines; var rule = state.AutoProxy;
        bool automatic = rule.Enabled && rule.Kind != "Emulator", byStartup = state.Vmware is { } vm && vm.Settings is { Enabled: true, ByStartup: true, RuleDeleted: false };
        // A browser instance may sit next to a sandbox or the global proxy, so there can be more than one.
        var alone = holders.Where(b => !b.SharedProxy).Select(ProxyOwnershipLedger.Holder).ToList();
        if (state.GlobalProxy.Enabled && state.GlobalProxy.ProxyId == id) alone.Insert(0, "全局代理");
        if (alone.Count > 0) return new(used, null, string.Join("、", alone));
        // Windows and virtual machines never share a node with each other.
        if (machines > 0) return byStartup ? new(used, state.Vmware!.Settings.PerProxy) : new(used, null, "VMware 虛擬機");
        return new(used, automatic ? ProxyCapacity.For(id, rule.PerProxy, rule.ProxyCapacities) : holders.Count == 0 && byStartup ? state.Vmware!.Settings.PerProxy : null);
    }
    /// <summary>Windows that can still be assigned over all nodes; null when no node has a limit.</summary>
    public static int? TotalRemaining(Snapshot state, IEnumerable<ProxyAllocation> nodes)
    {
        var limited = nodes.Where(n => n.ReservedBy.Length == 0 && n.Limit.HasValue).ToArray();
        return limited.Length == 0 ? null : Math.Min(limited.Sum(n => n.Remaining!.Value), Math.Max(0, MaximumWindows - state.Bindings.Count(b => b.TakesPlace)));
    }
}
