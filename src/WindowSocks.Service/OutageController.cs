using System.Text.Json;
using WindowSocks.Core;

namespace WindowSocks.Service;

// The outage log: when a line or the whole computer was away, what that meant for which game, and every game connection
// that something other than the game ended. Observes only; nothing here changes a route.
public sealed partial class Controller
{
    internal static readonly TimeSpan QuietLine = TimeSpan.FromSeconds(10), LineCheckInterval = TimeSpan.FromSeconds(20);
    // After a crash the last heartbeat is all that tells when it happened, so there is one with every look (5 s apart).
    internal static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(4);
    private const int KeptOutages = 60;
    private sealed record Heartbeat(DateTimeOffset At, long TickCount, bool Clean, string[] Games);
    private sealed class LineLook { public DateTimeOffset At = DateTimeOffset.MinValue; public string? Problem; }
    private readonly OutageTracker outages = new();
    private readonly GameDisconnectTracker disconnects = new();
    private readonly UnreachableTracker unreachable = new();
    private readonly List<OutageRecord> outageLog = [];
    private readonly Dictionary<Guid, LineLook> lineLooks = [];
    private readonly Func<ProxyProfile, CancellationToken, Task<string?>> checkLine;
    private readonly Func<CancellationToken, Task<bool>> checkInternet;
    private readonly Func<bool> hasGateway;
    private DateTimeOffset? lastWatch, lastHeartbeat;
    private DateTimeOffset lastWatchWall;
    private readonly DateTimeOffset startedAt;
    // Some networks refuse the public addresses. Without one success, silence there does not prove the computer is offline.
    private bool internetSeen;
    private string OutageFile => Path.Combine(directory, "outages.jsonl");
    private string HeartbeatFile => Path.Combine(directory, "service-alive.json");

    // Every few seconds, by its own worker and outside the gate while it waits for the network.
    public async Task WatchConnections(CancellationToken ct)
    {
        (ProxyProfile Node, string[] Games, bool Look)[] lines; bool wasDown, gateway = hasGateway();
        await Gate.WaitAsync(ct);
        try {
            if (stopping) return;
            var now = healthClock(); var wall = handoffClock();
            var (previous, previousWall) = (lastWatch, lastWatchWall); lastWatch = now; lastWatchWall = wall;
            if (previous is null) ReadPreviousSession(wall);
            else if (now - previous > SchedulingGap)
                AddOutage(new(Guid.NewGuid(), OutageKind.Sleep, "這台電腦", previousWall, wall, "電腦進入睡眠或休眠，期間所有連線都會中斷", GamesInUse().SelectMany(g => g.Value).Distinct().ToArray()));
            var games = GamesInUse();
            foreach (var id in lineLooks.Keys.Where(id => !games.ContainsKey(id)).ToArray()) lineLooks.Remove(id);
            lines = games.Select(g => {
                var node = FindProxy(g.Key); var heard = NativeEngine.ProxyHeard(nativeIds.GetValueOrDefault(g.Key));
                if (!lineLooks.TryGetValue(g.Key, out var look)) lineLooks[g.Key] = look = new();
                // A line that delivers data is up. A quiet one is asked now and then, a failing one every time.
                bool due = !(heard < QuietLine) && (look.Problem is not null || now - look.At >= LineCheckInterval);
                if (heard < QuietLine) look.Problem = null;
                if (config.GlobalProxy.Enabled && g.Key == config.GlobalProxy.ProxyId) node = node with { Host = config.GlobalProxy.ResolvedHost };
                return (node, g.Value, due);
            }).ToArray();
            wasDown = outages.ComputerDown;
        } finally { Gate.Release(); }

        var looked = await Task.WhenAll(lines.Where(l => l.Look).Select(async l => (l.Node.Id, Problem: await checkLine(l.Node, ct))));
        bool failing = looked.Any(l => l.Problem is not null);
        bool? online = null;
        if (failing || wasDown || !gateway || !internetSeen && lines.Length > 0) {
            bool reached = await checkInternet(ct); internetSeen |= reached;
            online = reached ? true : internetSeen || !gateway ? false : null;
        }

        await Gate.WaitAsync(ct);
        bool changed = false;
        try {
            if (stopping) return;
            var now = healthClock(); var wall = handoffClock();
            foreach (var (id, problem) in looked) if (lineLooks.TryGetValue(id, out var look)) { look.At = now; look.Problem = problem; }
            foreach (var record in outages.Observe(lines.Select(l => {
                string? problem = lineLooks.GetValueOrDefault(l.Node.Id)?.Problem;
                return new LineSample(l.Node.Id, l.Node.Name, problem is null, problem ?? "", l.Games);
            }).ToArray(), online, wall)) {
                AddOutage(record); changed = true;
                if (record.Kind == OutageKind.Line) RecheckLine(record); else unreachable.Forget();
            }
            foreach (var record in disconnects.Take(wall)) { AddOutage(record); changed = true; }
            if (lastHeartbeat is not { } beat || now - beat >= HeartbeatInterval) { WriteHeartbeat(false); lastHeartbeat = now; }
        } finally { if (changed) ReleaseGate(); else Gate.Release(); }
    }
    // The full check follows at once: its result opens the line for games that wait, and names the cause.
    private void RecheckLine(OutageRecord record)
    {
        foreach (var node in config.Proxies.Where(p => p.Name == record.Subject)) {
            unreachable.Forget(node.Id);
            if (lineLooks.ContainsKey(node.Id)) health.RequestProbe(node.Id, healthClock());
        }
    }
    // Nodes that carry something running right now, with the names the user knows it by.
    private Dictionary<Guid, string[]> GamesInUse()
    {
        static bool Alive(ProcessIdentity p) => LdPlayer.Identity(p.Pid) == p;
        var used = config.Bindings.Where(b => b.Enabled && b.ProxyId != Guid.Empty && b.Processes.Concat(b.Descendants).Any(Alive)).Select(b => (b.ProxyId, Name: b.Name.Length > 0 ? b.Name : Path.GetFileName(b.Path)))
            .Concat(config.Vmware.Enabled ? vmwareRuntime.Where(r => r.ProxyId != Guid.Empty && !r.UseLocalNetwork && r.Process is { } p && Alive(p)).Select(r => (r.ProxyId, Name: Path.GetFileNameWithoutExtension(r.VmxPath))) : [])
            .Concat(config.GlobalProxy.Enabled ? [(config.GlobalProxy.ProxyId, Name: "全局代理")] : []);
        return used.Where(u => config.Proxies.Any(p => p.Id == u.ProxyId)).GroupBy(u => u.ProxyId).ToDictionary(g => g.Key, g => g.Select(u => u.Name).Distinct().ToArray());
    }
    internal void NoteDisconnects(IEnumerable<(NativeEngine.FlowEvent Raw, NetworkFlowEvent Event)> events)
    {
        InstanceBinding[]? bindings = null; var owners = new Dictionary<ProcessIdentity, InstanceBinding>();
        foreach (var (raw, e) in events) {
            // A relay that already failed is worth a look at the line now rather than at its next turn.
            if (raw.Stage is 20 or 21 or 24 or 25 or 27 && nativeIds.FirstOrDefault(n => n.Value == raw.Proxy).Key is var node && lineLooks.TryGetValue(node, out var look)) look.At = DateTimeOffset.MinValue;
            if (raw.Created == 0) { NoteVpnEvent(raw, e); continue; }
            if (bindings is null) {
                bindings = config.Bindings.ToArray();
                foreach (var b in bindings) foreach (var p in b.Processes.Concat(b.Descendants).Concat(config.GameGroups.FirstOrDefault(g => g.Key == b.TargetKey)?.Members.Select(m => m.Identity) ?? [])) owners.TryAdd(p, b);
            }
            // A launcher can open connections for its game; the core then names the game's process as well.
            var owner = raw.Reserved == 0 ? default : owners.Keys.FirstOrDefault(p => p.Pid == raw.Reserved);
            var process = owner.Pid != 0 ? owner : e.Process;
            bool running = LdPlayer.Identity(process.Pid) == process;
            owners.TryGetValue(process, out var binding);
            NoteReach(raw, e, running ? ProcessCatalog.ImagePath(process.Pid) : binding?.Path ?? "", binding);
            if (binding is not null) disconnects.Note(e, binding.TargetKey, binding.Name.Length > 0 ? binding.Name : Path.GetFileName(binding.Path), running);
            else if (config.GlobalProxy.Enabled && raw.Proxy == nativeIds.GetValueOrDefault(config.GlobalProxy.ProxyId)) {
                // Everything on the computer uses this node: servers that end a finished connection are not news, lost lines are.
                string name = Path.GetFileName(ProcessCatalog.ImagePath(process.Pid));
                disconnects.Note(e.StageCode == 4 ? e with { StageCode = 5 } : e, "global:" + name, name.Length > 0 ? name : "全局代理", running);
            }
            else disconnects.Note(e, null, "", false);
        }
    }
    // "Proxying" only says that the line works. Whether it gets a program to its server shows here.
    private void NoteReach(NativeEngine.FlowEvent raw, NetworkFlowEvent e, string path, InstanceBinding? binding)
    {
        if (raw.Stage is not (2 or 21) || raw.Protocol != 6 || raw.Proxy == 0 || e.DestinationPort == 53) return;
        var node = nativeIds.FirstOrDefault(n => n.Value == raw.Proxy).Key;
        if (node == Guid.Empty) return;
        if (raw.Stage == 2) { unreachable.Reached(node, e.DestinationAddress, e.DestinationPort); return; }
        if (!UnreachableTracker.Concerns(path, binding is not null)) return;
        string program = Path.GetFileName(path), reason = LineReply.Reason(e.Error);
        if (unreachable.Failed(node, e.DestinationAddress, e.DestinationPort, program, e.At, reason) && WorkingNode(node) is { } name)
            Log($"「{program}」透過節點「{name}」連不到 {e.DestinationAddress}:{e.DestinationPort}，已連續失敗 {UnreachableTracker.Failures} 次：{reason}。{UnreachableDestination.Advice}未改走直連。");
    }
    // The name of a node that is in use and works itself; a line that is away is reported as such.
    private string? WorkingNode(Guid id) =>
        !outages.ComputerDown && Healthy(id) && !LineDown(id) && probes.GetValueOrDefault(id)?.Tcp != false &&
        (config.GlobalProxy.Enabled && config.GlobalProxy.ProxyId == id || config.Bindings.Any(b => b.Enabled && b.ProxyId == id)) ? config.Proxies.FirstOrDefault(p => p.Id == id)?.Name : null;
    private void AddOutage(OutageRecord record)
    {
        int known = outageLog.FindIndex(o => o.Id == record.Id);
        if (known >= 0) outageLog[known] = record; else outageLog.Add(record);
        if (outageLog.Count > KeptOutages) outageLog.RemoveRange(0, outageLog.Count - KeptOutages);
        string affected = record.Games.Length > 0 && record.Kind != OutageKind.Game ? "；影響：" + record.GamesLabel : "";
        Log(record.Kind switch {
            OutageKind.Line => record.End is null ? $"線路「{record.Subject}」中斷：{record.Detail}{affected}。持續自動重試，未改走直連。" : $"線路「{record.Subject}」{(record.Unresolved ? "中斷紀錄結束：" + record.Detail : "恢復")}，共中斷 {record.DurationLabel}{affected}。",
            OutageKind.Computer => record.End is null ? $"整台電腦斷網：{record.Detail}{affected}。" : $"電腦網路恢復，共中斷 {record.DurationLabel}{affected}。",
            OutageKind.Game => $"「{record.Subject}」連線中斷：{record.Detail}。",
            _ => $"{record.KindLabel}：{record.Detail}，{record.DurationLabel}{affected}。" });
        try {
            if (File.Exists(OutageFile) && new FileInfo(OutageFile).Length > 2 * 1024 * 1024) File.Move(OutageFile, Path.Combine(directory, "outages.previous.jsonl"), true);
            File.AppendAllText(OutageFile, JsonSerializer.Serialize(record, Json.Options) + Environment.NewLine);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
    // The file keeps one line per change, so the last one of an outage counts.
    private void LoadOutages()
    {
        try {
            if (!File.Exists(OutageFile)) return;
            var records = new Dictionary<Guid, OutageRecord>(); var order = new List<Guid>();
            foreach (string line in File.ReadLines(OutageFile)) {
                OutageRecord? record; try { record = JsonSerializer.Deserialize<OutageRecord>(line, Json.Options); } catch (JsonException) { continue; } // A line cut off by a power loss.
                if (record is not { Subject: not null, Detail: not null, Games: not null }) continue;
                if (!records.ContainsKey(record.Id)) order.Add(record.Id);
                records[record.Id] = record;
            }
            outageLog.AddRange(order.TakeLast(KeptOutages).Select(id => records[id]));
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log("無法讀取先前的斷線紀錄：" + ex.Message); }
    }
    private void ReadPreviousSession(DateTimeOffset now)
    {
        Heartbeat? last = null;
        try { if (File.Exists(HeartbeatFile)) last = JsonSerializer.Deserialize<Heartbeat>(File.ReadAllText(HeartbeatFile), Json.Options); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        foreach (var open in outageLog.Where(o => o.End is null).ToArray())
            AddOutage(open with { End = last is { } seen && seen.At > open.Start ? seen.At : open.Start, Unresolved = true, Detail = open.Detail + "；背景服務隨後停止，之後未再觀察" });
        if (last is not { Games: not null } || last.At > now || last.TickCount is < 0 or > 315_360_000_000) return; // Not older than ten years of uptime.
        // The tick count restarts with the computer. The boot time is the second opinion: a long pause can pass the old count.
        long ticks = Environment.TickCount64; var bootShift = (now - TimeSpan.FromMilliseconds(ticks) - (last.At - TimeSpan.FromMilliseconds(last.TickCount))).Duration();
        bool rebooted = ticks < last.TickCount || bootShift > TimeSpan.FromMinutes(10);
        // A normal stop with nothing connected cost nobody anything.
        if (last.Clean && last.Games.Length == 0) return;
        // The interruption ends with the start of this run, not with its first look some seconds later.
        AddOutage(new(Guid.NewGuid(), OutageKind.Stopped, "這台電腦", last.At, startedAt > last.At ? startedAt : now, last.Clean ? rebooted ? "電腦關機或重新開機" : "電腦關機，或背景服務停止（更新、退出）"
            : rebooted ? "電腦未正常關機（當機、斷電或強制重新開機）" : "背景服務意外結束，已重新啟動" + (blockedWhileDown ? "；期間已擋住外網，沒有改走直連" : ""), last.Games));
    }
    private void WriteHeartbeat(bool clean)
    {
        try {
            string temporary = HeartbeatFile + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(new Heartbeat(handoffClock(), Environment.TickCount64, clean, GamesInUse().SelectMany(g => g.Value).Distinct().ToArray()), Json.Options));
            File.Move(temporary, HeartbeatFile, true);
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
