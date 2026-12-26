namespace WindowSocks.Core;

public enum LineOutcome { Reached, ClosedAtOnce, Missed, LineAway, Unknown }
// One address asked for once through one line. Current: the line the program used when it failed.
public sealed record LineAttempt(UnreachableDestination Destination, ProxyProfile Line, bool Current)
{
    public string Address => $"{Destination.Address}:{Destination.Port}";
    public string LineName => Line.Name.Trim() is { Length: > 0 } name && name != Line.Endpoint ? name : Line.Endpoint;
}
public sealed record LineAttemptResult(LineAttempt Check, LineOutcome Outcome, string Reason, long Milliseconds)
{
    public string Text => Outcome switch {
        LineOutcome.Reached => "線路回報已連上", LineOutcome.ClosedAtOnce => "接通後馬上被關閉", LineOutcome.LineAway => "線路本身連不上",
        LineOutcome.Missed => "連不上：" + Reason, _ => "沒有測到：" + Reason };
}
// SwitchTo: another line for the global proxy that reached everything the current one did not.
public sealed record LineVerdict(string Text, Guid? SwitchTo);
public sealed record LinePlan(LineAttempt[] Checks, int SkippedLines, int SkippedAddresses);

// The same address through several lines tells a line that cannot get there from a server that answers nobody.
// Every line asks once and nothing is repeated: a burst of empty connections could look like an attack to the other side.
// The computer's own network is never used for this, it would show the real address.
public static class LineComparison
{
    public const int MaximumLines = 8, MaximumAddresses = 3, AtOnce = 4, LimitSeconds = 6;
    public static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(30);

    public static LinePlan Plan(Snapshot state, IEnumerable<UnreachableDestination> shown, DateOnly today)
    {
        var addresses = shown.DistinctBy(d => (d.Address, d.Port)).ToArray(); var taken = addresses.Take(MaximumAddresses).ToArray();
        var inUse = taken.Select(d => d.ProxyId).ToHashSet();
        // Lines in question first, then lines that work, so that a long list is cut where it matters least.
        var lines = state.Proxies.Where(p => inUse.Contains(p.Id) || p.ExpiresOn is not { } end || end > today)
            .OrderByDescending(p => inUse.Contains(p.Id)).ThenByDescending(p => state.Probes.Any(r => r.ProxyId == p.Id && r.Tcp)).ToArray();
        var asked = lines.Take(MaximumLines).ToArray();
        return new(taken.SelectMany(d => asked.Select(p => new LineAttempt(d, p, p.Id == d.ProxyId)).OrderByDescending(c => c.Current)).ToArray(), lines.Length - asked.Length, addresses.Length - taken.Length);
    }
    public static LineAttemptResult Result(LineAttempt check, TargetProbeResult probe) => new(check,
        probe.Connected ? probe.UpstreamEof && probe.ReceivedBytes == 0 ? LineOutcome.ClosedAtOnce : LineOutcome.Reached : probe.LineAway ? LineOutcome.LineAway : LineOutcome.Missed,
        probe.Reason, probe.Connected ? probe.ConnectMs : probe.ObservedMs);

    public static LineVerdict Conclude(Snapshot state, IReadOnlyList<LineAttemptResult> results)
    {
        var text = new List<string>(); bool unexplained = false; HashSet<Guid>? better = null; bool global = true;
        foreach (var address in results.GroupBy(r => r.Check.Address)) {
            var current = address.FirstOrDefault(r => r.Check.Current); var others = address.Where(r => !r.Check.Current).ToArray();
            string name = $"{address.First().Check.Destination.Program} → {address.Key}：";
            if (current?.Outcome == LineOutcome.Reached) { text.Add(name + "這條線路現在連得到，請回程式再試一次。"); continue; }
            var reached = others.Where(r => r.Outcome == LineOutcome.Reached).ToArray();
            var ids = reached.Select(r => r.Check.Line.Id).ToHashSet(); if (better is null) better = ids; else better.IntersectWith(ids);
            global &= state.GlobalProxy.Enabled && state.GlobalProxy.ProxyId == address.First().Check.Destination.ProxyId;
            if (reached.Length > 0) { text.Add($"{name}換成{string.Join("、", reached.Select(r => $"「{r.Check.LineName}」"))}就連得到。"); continue; }
            int known = address.Count(r => r.Outcome is LineOutcome.Missed or LineOutcome.ClosedAtOnce), closed = address.Count(r => r.Outcome == LineOutcome.ClosedAtOnce);
            if (known == 0) { text.Add(name + "線路本身都沒有回應，還看不出這個位址通不通。"); continue; }
            unexplained = true;
            text.Add(name + (others.Length == 0 ? "目前連不上，也沒有其他線路可以比對。" : $"測到的 {known} 條線路都連不上。") + (closed > 0 ? $"其中 {closed} 條接通後馬上被關閉。" : ""));
        }
        // Three causes look the same from here. Naming one of them would send the user the wrong way.
        if (unexplained) text.Add("可能是伺服器沒開、只放行特定 IP，或程式版本太舊；這裡分不出是哪一種。");
        Guid? target = null;
        if (better is { Count: > 0 }) {
            var holders = NodeUse.Holders(state); var own = new HashSet<string> { "global" };
            if (global) target = results.Select(r => r.Check.Line.Id).FirstOrDefault(id => better.Contains(id) && NodeUse.For(holders, id, "Global", own).Usable) is var id && id != Guid.Empty ? id : null;
            // A line that belongs to another instance is worth knowing, but not for taking.
            if (global && target is null) text.Add("連得到的線路已被其他實例使用，要先替那個實例換節點，才能改給全局代理。");
            if (!global) text.Add("要換線路：到「窗口列表」選這個程式，按「分配節點」。");
        }
        return new(string.Join(Environment.NewLine, text), target);
    }
}
