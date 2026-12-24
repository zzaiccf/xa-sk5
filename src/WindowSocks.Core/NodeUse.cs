namespace WindowSocks.Core;

/// <summary>What a node picker says about one node for one kind of instance.</summary>
/// <param name="BlockedBy">Who keeps the node to itself; empty when it can be chosen.</param>
/// <param name="SharedWith">Who already uses it and allows this kind of instance next to it.</param>
public sealed record NodeUse(string BlockedBy, string SharedWith)
{
    public bool Usable => BlockedBy.Length == 0;
    // Appended to the node's name, the same words in every picker.
    public string Note => BlockedBy.Length > 0 ? $" · 已被{BlockedBy}使用" : SharedWith.Length > 0 ? $" · 與{SharedWith}共用同一個 IP" : "";

    // Everything that holds a node, running or not: windows, sandbox and browser instances, virtual machines and the global proxy.
    public static InstanceBinding[] Holders(Snapshot state)
    {
        var entries = state.Bindings.Select(b => b with { }).ToList();
        entries.AddRange(state.SandboxInstances.Where(p => !p.UseLocalNetwork).Select(p => new InstanceBinding { TargetKey = p.TargetKey, Kind = "Sandbox", Name = p.Name, ProxyId = p.ProxyId }));
        entries.AddRange(state.BrowserInstances.Select(p => new InstanceBinding { TargetKey = p.TargetKey, Kind = "Browser", Name = p.Name, ProxyId = p.ProxyId }));
        if (state.Vmware is { } vm) {
            // Same reservations the service enforces: fixed machines, also while switched off, and running sessions.
            if (!vm.Settings.ByStartup && !vm.Settings.RuleDeleted) entries.AddRange(vm.Settings.Machines.Where(m => !m.UseLocalNetwork).Select(m => Machine(m.VmxPath, m.ProxyId)));
            entries.AddRange(vm.Machines.Where(m => !m.UseLocalNetwork).Select(m => Machine(m.VmxPath, m.ProxyId)));
        }
        if (state.GlobalProxy.Enabled) entries.Add(new() { TargetKey = "global", Kind = "Global", ProxyId = state.GlobalProxy.ProxyId });
        return new ProxyOwnershipLedger(entries).Entries;
    }
    private static InstanceBinding Machine(string path, Guid proxy) => new() { TargetKey = "vmware:" + path, Kind = "VMware", ProxyId = proxy, SharedProxy = true };

    /// <param name="own">Instances edited in the same window; they never count against each other here.</param>
    public static NodeUse For(IEnumerable<InstanceBinding> holders, Guid node, string kind, IReadOnlySet<string> own)
    {
        var self = new InstanceBinding { Kind = kind };
        var others = holders.Where(h => h.ProxyId == node && !own.Contains(h.TargetKey)).ToLookup(h => ProxyOwnershipLedger.MayShare(self, h));
        return new(string.Join("、", others[false].Select(ProxyOwnershipLedger.Holder)), string.Join("、", others[true].Select(ProxyOwnershipLedger.Holder)));
    }
}
