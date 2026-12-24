using System.Text.Json.Serialization;

namespace WindowSocks.Core;

// What took a game offline: its line, the whole computer, sleep, the program itself, or one game's own connection.
[JsonConverter(typeof(JsonStringEnumConverter<OutageKind>))]
public enum OutageKind { Line, Computer, Sleep, Stopped, Game }

public sealed record OutageRecord(Guid Id, OutageKind Kind, string Subject, DateTimeOffset Start, DateTimeOffset? End, string Detail, string[] Games)
{
    // Ended without anyone seeing the line come back: nothing used it any more, or the service stopped.
    public bool Unresolved { get; init; }
    [JsonIgnore] public string KindLabel => Kind switch {
        OutageKind.Line => "線路中斷", OutageKind.Computer => "整台電腦斷網", OutageKind.Sleep => "電腦睡眠",
        OutageKind.Stopped => "服務中斷", _ => "連線中斷" };
    [JsonIgnore] public string DurationLabel => Kind == OutageKind.Game ? "—" : End is { } end ? (Unresolved ? "至少 " : "") + Span(end - Start) : "尚未恢復";
    [JsonIgnore] public string StartLabel => Start.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    [JsonIgnore] public string GamesLabel => Games.Length == 0 ? "—" : string.Join("、", Games);
    [JsonIgnore] public string Label => $"{StartLabel} · {KindLabel} · {Subject} · {DurationLabel} · {Detail}" + (Games.Length == 0 ? "" : " · 影響：" + GamesLabel);
    public static string Span(TimeSpan span) => span.TotalSeconds < 1 ? "不到 1 秒" : span.TotalMinutes < 1 ? $"{(int)span.TotalSeconds} 秒" :
        span.TotalHours < 1 ? $"{(int)span.TotalMinutes} 分 {span.Seconds} 秒" : $"{(int)span.TotalHours} 小時 {span.Minutes} 分";
}

// One look at a line that carries something: whether it answered, and what depends on it.
public sealed record LineSample(Guid Id, string Name, bool Up, string Reason, string[] Games);

// Turns single looks into outages. One failed look may be a lost packet; two in a row are an outage, dated to the first.
// Lines that fail while the computer itself has no network belong to that outage and get no record of their own.
// Not thread-safe: the controller uses it under its configuration gate.
public sealed class OutageTracker
{
    public const int Failures = 2;
    private sealed class State { public int Failed; public DateTimeOffset Since; public OutageRecord? Open; }
    private readonly Dictionary<Guid, State> lines = [];
    private readonly State computer = new();

    public bool ComputerDown => computer.Open is not null;
    public bool LineDown(Guid id) => lines.TryGetValue(id, out var line) && line.Open is not null;
    public bool Watching => computer.Failed > 0 || lines.Values.Any(l => l.Failed > 0);

    // online: null when the computer's own network was not looked at, or cannot be told apart from the line.
    // Returns the records that were opened or closed.
    public OutageRecord[] Observe(IReadOnlyCollection<LineSample> samples, bool? online, DateTimeOffset now)
    {
        var changed = new List<OutageRecord>();
        bool offline = online == false && !samples.Any(s => s.Up);
        string[] games = samples.SelectMany(s => s.Games).Distinct().ToArray();
        if (offline) Fail(computer, now, () => new(Guid.NewGuid(), OutageKind.Computer, "這台電腦", computer.Since, null, "電腦無法連上網路，不是單一線路的問題", games), changed);
        else if (online == true || samples.Any(s => s.Up) || computer.Open is null) Recover(computer, now, games, changed);
        foreach (var sample in samples) {
            if (!lines.TryGetValue(sample.Id, out var line)) lines[sample.Id] = line = new();
            if (sample.Up) Recover(line, now, sample.Games, changed);
            else if (offline) { if (line.Open is null) line.Failed = 0; }
            else Fail(line, now, () => new(Guid.NewGuid(), OutageKind.Line, sample.Name, line.Since, null, sample.Reason, sample.Games), changed);
        }
        var watched = samples.Select(s => s.Id).ToHashSet();
        foreach (var id in lines.Keys.Where(id => !watched.Contains(id)).ToArray()) {
            if (lines[id].Open is { } open) changed.Add(open with { End = now, Unresolved = true, Detail = open.Detail + "；之後已沒有遊戲使用這條線路" });
            lines.Remove(id);
        }
        return changed.ToArray();
    }
    private static void Fail(State state, DateTimeOffset now, Func<OutageRecord> open, List<OutageRecord> changed)
    {
        if (state.Failed++ == 0) state.Since = now;
        if (state.Open is null && state.Failed >= Failures) changed.Add(state.Open = open());
    }
    private static void Recover(State state, DateTimeOffset now, string[] games, List<OutageRecord> changed)
    {
        state.Failed = 0;
        if (state.Open is not { } open) return;
        changed.Add(open with { End = now, Games = open.Games.Union(games).ToArray() }); state.Open = null;
    }
}

// A game connection that was ended by something other than the game. Short ones and finished web requests are not worth
// a line; several that end together are one event.
public sealed class GameDisconnectTracker
{
    public static readonly TimeSpan Established = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan Together = TimeSpan.FromSeconds(10);
    private sealed class Pending { public string Name = "", Destination = ""; public DateTimeOffset First; public TimeSpan Longest; public int Count; public uint Stage; }
    private readonly Dictionary<ulong, DateTimeOffset> connected = [];
    private readonly Dictionary<string, Pending> pending = new(StringComparer.OrdinalIgnoreCase);

    // key/name: the game the connection belongs to, null when it is nobody's concern. Only the game's own program can end a
    // connection on purpose, so nothing is noted once it has exited.
    public void Note(NetworkFlowEvent e, string? key, string name, bool running)
    {
        bool tcp = e.Protocol == "TCP";
        if (e.StageCode == 1) return;
        if (e.StageCode == 2) { if (key is not null) { if (connected.Count >= 8192) connected.Clear(); connected.TryAdd(e.FlowId, e.At); } return; }
        if (e.StageCode == 4 && !tcp) return; // The association is renewed for the same game socket.
        if (!connected.Remove(e.FlowId, out var since) || key is null || !running) return;
        bool line = e.StageCode is 20 or 21 or 22 or 24 or 25 or 27, server = e.StageCode == 4 && e.DestinationPort is not (80 or 443), own = e.StageCode == 6;
        if (!line && !server && !own || e.At - since < Established) return;
        if (!pending.TryGetValue(key, out var entry)) pending[key] = entry = new() { Name = name, First = e.At, Stage = e.StageCode, Destination = $"{e.DestinationAddress}:{e.DestinationPort}" };
        entry.Count++; if (line) entry.Stage = e.StageCode;
        if (e.At - since > entry.Longest) entry.Longest = e.At - since;
    }
    public OutageRecord[] Take(DateTimeOffset now, bool all = false)
    {
        var ready = pending.Where(p => all || now - p.Value.First >= Together).ToArray();
        foreach (var (key, _) in ready) pending.Remove(key);
        return ready.Select(p => new OutageRecord(Guid.NewGuid(), OutageKind.Game, p.Value.Name, p.Value.First, p.Value.First,
            Cause(p.Value.Stage) + $"；{p.Value.Count} 條連線，最長已維持 {OutageRecord.Span(p.Value.Longest)}（{p.Value.Destination}）", [p.Value.Name])).ToArray();
    }
    private static string Cause(uint stage) => stage switch {
        4 => "遊戲伺服器或線路主動結束連線", 6 => "在本程式中變更了規則（暫停、解除、換線路或修改節點）",
        _ => "線路傳輸中斷" };
}
