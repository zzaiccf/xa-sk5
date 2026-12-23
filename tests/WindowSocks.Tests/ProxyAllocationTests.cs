using WindowSocks.Core;
using Xunit;

namespace WindowSocks.Tests;

public sealed class ProxyAllocationTests
{
    private static readonly ProxyProfile A = new() { Name = "A" }, B = new() { Name = "B" };
    private static InstanceBinding Window(Guid node, int n, bool shared = true) => new() { TargetKey = "pid:" + n, Kind = "Process", Name = "遊戲 " + n, ProxyId = node, SharedProxy = shared, AutoManaged = shared };
    private static Snapshot State(AutoProxyRule? rule = null, params InstanceBinding[] bindings) =>
        new([A, B], bindings, [], [], [], new(true, true, true, true, "0", "", [])) { AutoProxy = rule ?? new() };
    private static readonly AutoProxyRule Five = new() { Enabled = true, Kind = "Process", Pattern = "Login.exe", PerProxy = 5, ProxyCapacities = new() { [B.Id] = 2 } };

    [Fact] public void ShowsPlacesLeftPerNodeIncludingCustomCounts()
    {
        var state = State(Five, Window(A.Id, 1), Window(A.Id, 2), Window(B.Id, 3), Window(B.Id, 4));
        var a = ProxyAllocation.For(state, A.Id); var b = ProxyAllocation.For(state, B.Id);
        Assert.Equal((3, "剩 3 / 5", "free"), (a.Remaining, a.Label, a.Tone)); Assert.Equal([true, true, false, false, false], a.Places);
        Assert.Equal((0, "已滿 2/2", "full"), (b.Remaining, b.Label, b.Tone)); Assert.Equal([true, true], b.Places);
        Assert.Equal(3, ProxyAllocation.TotalRemaining(state, [a, b]));
    }
    [Fact] public void MatchesWhatAutomaticAssignmentActuallyAdds()
    {
        InstanceBinding[] bound = [Window(A.Id, 1), Window(B.Id, 2, shared: false)]; var state = State(Five, bound);
        var candidates = Enumerable.Range(100, 20).Select(n => new TargetInstance("pid:" + n, "Login", "Process", @"C:\Login.exe", -1, true, [new(n, n)]));
        var added = AutoProxyPlanner.Additions(candidates, bound, [A, B], Five.PerProxy, [], capacities: Five.ProxyCapacities);
        foreach (var node in new[] { A, B }) Assert.Equal(added.Count(i => i.ProxyId == node.Id), ProxyAllocation.For(state, node.Id).Remaining);
        Assert.Equal(added.Length, ProxyAllocation.TotalRemaining(state, [ProxyAllocation.For(state, A.Id), ProxyAllocation.For(state, B.Id)]));
        // Ten windows in total is the limit even when the nodes themselves have room.
        var busy = State(Five with { PerProxy = 10, ProxyCapacities = [] }, Enumerable.Range(1, 8).Select(n => Window(A.Id, n)).ToArray());
        Assert.Equal(2, ProxyAllocation.TotalRemaining(busy, [ProxyAllocation.For(busy, A.Id), ProxyAllocation.For(busy, B.Id)]));
    }
    [Fact] public void NodesHeldAloneOfferNothing()
    {
        var box = new SandboxInstanceProfile { Name = "沙盒甲", ProxyId = B.Id };
        var state = State(Five) with { GlobalProxy = new() { Enabled = true, ProxyId = A.Id }, SandboxInstances = [box] };
        Assert.Equal((0, "專用"), (ProxyAllocation.For(state, A.Id).Remaining, ProxyAllocation.For(state, A.Id).Label));
        Assert.Contains("全局代理", ProxyAllocation.For(state, A.Id).Detail); Assert.Contains("沙盒甲", ProxyAllocation.For(state, B.Id).Detail);
        Assert.Empty(ProxyAllocation.For(state, B.Id).Places);
        Assert.Contains("遊戲 1", ProxyAllocation.For(State(Five, Window(A.Id, 1, shared: false)), A.Id).Detail);
    }
    [Fact] public void WithoutARuleOnlyTheUsedCountIsShown()
    {
        var state = State(null, Window(A.Id, 1));
        Assert.Equal("已用 1", ProxyAllocation.For(state, A.Id).Label); Assert.Equal("未設上限", ProxyAllocation.For(state, B.Id).Label);
        Assert.Null(ProxyAllocation.TotalRemaining(state, [ProxyAllocation.For(state, A.Id)]));
        Assert.Equal("不分配", ProxyAllocation.For(State(Five with { ProxyCapacities = new() { [A.Id] = 0 } }), A.Id).Label);
        // Lowering the number keeps running windows; it never shows a negative remainder.
        Assert.Equal("已滿 2/1", ProxyAllocation.For(State(Five with { PerProxy = 1 }, Window(A.Id, 1), Window(A.Id, 2)), A.Id).Label);
    }
}
