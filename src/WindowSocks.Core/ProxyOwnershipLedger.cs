namespace WindowSocks.Core;

// One reservation identity per target. A stopped sandbox/fixed VM still owns its
// configured line; process liveness does not turn a persistent reservation into a free slot.
public sealed class ProxyOwnershipLedger
{
    public InstanceBinding[] Entries { get; }
    public ProxyOwnershipLedger(IEnumerable<InstanceBinding> entries) => Entries=entries.Where(e=>e.ProxyId!=Guid.Empty).GroupBy(e=>e.TargetKey,StringComparer.OrdinalIgnoreCase).Select(g=>g.Last()).ToArray();
    public static ProxyOwnershipLedger From(SavedConfig config,IEnumerable<VmwareRuntime>? runtime=null)
    {
        var entries=config.Bindings.Select(b=>b with{}).ToList();
        entries.AddRange(config.SandboxInstances.Select(p=>new InstanceBinding{TargetKey=p.TargetKey,Kind="Sandbox",ProxyId=p.ProxyId,Name=p.Name}));
        if(!config.Vmware.ByStartup) entries.AddRange(config.Vmware.Machines.Where(m=>!m.UseLocalNetwork).Select(m=>Vm(m.VmxPath,m.ProxyId)));
        entries.AddRange((runtime??config.VmwareSessions).Where(r=>!r.UseLocalNetwork&&r.ProxyId!=Guid.Empty).Select(r=>Vm(r.VmxPath,r.ProxyId)));
        if(config.GlobalProxy.Enabled)entries.Add(new(){TargetKey="global",Kind="Global",ProxyId=config.GlobalProxy.ProxyId});
        return new(entries);
    }
    private static InstanceBinding Vm(string path,Guid proxy)=>new(){TargetKey="vmware:"+VmwareVmx.NormalizePath(path),Kind="VMware",ProxyId=proxy,SharedProxy=true};
    public InstanceBinding[] Outside(string kind)=>Entries.Where(e=>e.Kind!=kind).Select(e=>e with{SharedProxy=false}).ToArray();
    public void Require(Guid proxy,string owner,string kind,bool shared=false)
    {
        var self=new InstanceBinding{Kind=kind,SharedProxy=shared};
        var holder=Entries.FirstOrDefault(e=>e.ProxyId==proxy&&!e.TargetKey.Equals(owner,StringComparison.OrdinalIgnoreCase)&&!Together(self,e));
        if(holder is not null)throw new InvalidOperationException($"此線路已由{Holder(holder)}使用，不能重複分配；請改選其他節點，或先解除該目標的線路。");
    }
    public static string Holder(InstanceBinding e)=>e.Kind switch{
        "Global"=>"全局代理","Sandbox"=>$"沙盒「{e.Name}」","Browser"=>$"瀏覽器實例「{e.Name}」","VMware"=>"VMware 虛擬機",
        _=>e.Name.Length>0?$"「{e.Name}」":"其他目標"};
    // Browsing next to a game from the same address is a choice the user makes: a browser instance may use the node of a
    // sandbox or of the global proxy. Two games, or two browsers, never get one node this way.
    public static bool MayShare(InstanceBinding a,InstanceBinding b)=>
        a.Kind=="Browser"&&b.Kind is "Sandbox" or "Global"||b.Kind=="Browser"&&a.Kind is "Sandbox" or "Global";
    private static bool Together(InstanceBinding a,InstanceBinding b)=>MayShare(a,b)||a.SharedProxy&&b.SharedProxy&&a.Kind==b.Kind;
    public bool Conflicted(Guid id)
    {
        var uses=Entries.Where(e=>e.ProxyId==id).ToArray();
        return uses.Where((a,i)=>uses.Skip(i+1).Any(b=>!Together(a,b))).Any();
    }
    public bool DuplicateExit(Guid id,IReadOnlyDictionary<Guid,ProbeResult> probes,string? owner=null)=>Conflicted(id)||ExitTwin(id,probes,owner) is not null;
    // Another target whose different node leaves from the same address. A browser and a game may meet there: opening a
    // browser instance must not stop a game, nor the other way round. owner limits the check to one user of the node.
    public InstanceBinding? ExitTwin(Guid id,IReadOnlyDictionary<Guid,ProbeResult> probes,string? owner=null)
    {
        var users=Entries.Where(e=>e.ProxyId==id&&(owner is null||e.TargetKey.Equals(owner,StringComparison.OrdinalIgnoreCase))).ToArray();
        return Entries.FirstOrDefault(e=>e.ProxyId!=id&&(users.Length==0||users.Any(u=>(u.Kind=="Browser")==(e.Kind=="Browser")))&&AssignmentPlanner.HasDuplicateExit(id,[e],probes));
    }
    public void ValidateBindings(IEnumerable<InstanceBinding> bindings)
    {
        var proposed=bindings.ToArray();var keys=proposed.Select(b=>b.TargetKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var next=new ProxyOwnershipLedger(Entries.Where(e=>!keys.Contains(e.TargetKey)).Concat(proposed));
        if(next.Entries.Any(e=>next.Conflicted(e.ProxyId)))throw new InvalidOperationException("線路保留衝突，請先解除其他目標的占用。");
    }
}
