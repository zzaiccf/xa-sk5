using System.Text.Json.Serialization;

namespace WindowSocks.Core;

// An address a program keeps asking for and does not get through its line, although the line itself answers.
public sealed record UnreachableDestination(Guid ProxyId, string Node, string Program, string Address, int Port, int Attempts, DateTimeOffset First, DateTimeOffset Last)
{
    public const string Advice = "節點有回應，但連不到這個位址：可能是線路到不了，也可能是對方伺服器沒有開放。可以按「比對線路」用其他線路各試一次，或把位址交給線路商檢查。";
    // What the line answered the last time; empty from an older service.
    public string Reason { get; init; } = "";
    [JsonIgnore] public string Key => $"{ProxyId:N}|{Address}:{Port}";
    [JsonIgnore] public string Label => $"{Program} → {Address}:{Port}（節點「{Node}」，連續失敗 {Attempts} 次，最近 {Last.ToLocalTime():HH:mm:ss}{(Reason.Length > 0 ? "；" + Reason : "")}）";

    // One line for a window without room.
    public static string Brief(IReadOnlyList<UnreachableDestination> items) => items.Count == 0 ? "" :
        $"{items[0].Program} → {items[0].Address}:{items[0].Port}{(items.Count > 1 ? $" 等 {items.Count} 個位址" : "")} 連不到，節點有回應。游標停在這裡看詳情。";
    public static string Summary(IReadOnlyList<UnreachableDestination> items, int most = 3) => items.Count == 0 ? "" :
        $"有程式透過代理連不到伺服器{Environment.NewLine}{string.Join(Environment.NewLine, items.Take(most).Select(i => i.Label))}" +
        (items.Count > most ? $"{Environment.NewLine}另有 {items.Count - most} 個位址" : "") + Environment.NewLine + Advice;
}

// Collects refused connections per line and address. One refusal may be chance; two in a row without a success are shown.
// Not thread-safe: the controller uses it under its configuration gate.
public sealed class UnreachableTracker
{
    public const int Failures = 2;
    public static readonly TimeSpan Kept = TimeSpan.FromMinutes(10);
    private const int Limit = 256;
    private sealed class Entry { public string Program = "", Reason = ""; public int Count; public DateTimeOffset First, Last; }
    private readonly Dictionary<(Guid Node, string Address, int Port), Entry> entries = [];

    // Browsers show their own error page, and parts of Windows that miss a server are not what the user is waiting for.
    // A program the user assigned a node to always counts, unless it is a browser.
    public static bool Concerns(string path, bool assigned)
    {
        if (path.Length == 0) return false;
        if (Path.GetFileName(path).ToLowerInvariant() is "chrome.exe" or "msedge.exe" or "msedgewebview2.exe" or "firefox.exe" or "brave.exe" or "opera.exe" or "vivaldi.exe") return false;
        return assigned || !path.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
    // True once, when the address has just failed often enough to be shown.
    public bool Failed(Guid node, string address, int port, string program, DateTimeOffset at, string reason = "")
    {
        if (!entries.TryGetValue((node, address, port), out var entry) || at - entry.Last > Kept) {
            if (entry is null && entries.Count >= Limit) entries.Remove(entries.MinBy(e => e.Value.Last).Key);
            entries[(node, address, port)] = entry = new() { First = at };
        }
        entry.Program = program; entry.Reason = reason; entry.Last = at;
        return ++entry.Count == Failures;
    }
    public void Reached(Guid node, string address, int port) { if (entries.Count > 0) entries.Remove((node, address, port)); }
    // While the line or the computer was away every address failed; that says nothing about a single one.
    public void Forget(Guid? node = null)
    {
        foreach (var key in entries.Keys.Where(k => node is null || k.Node == node).ToArray()) entries.Remove(key);
    }
    // name: what the node is called, null while it is not in use or does not work itself.
    public UnreachableDestination[] Current(DateTimeOffset now, Func<Guid, string?> name)
    {
        foreach (var key in entries.Where(e => now - e.Value.Last > Kept).Select(e => e.Key).ToArray()) entries.Remove(key);
        return entries.Where(e => e.Value.Count >= Failures).OrderByDescending(e => e.Value.Last)
            .Select(e => (e.Key, e.Value, Name: name(e.Key.Node))).Where(e => e.Name is not null)
            .Select(e => new UnreachableDestination(e.Key.Node, e.Name!, e.Value.Program, e.Key.Address, e.Key.Port, e.Value.Count, e.Value.First, e.Value.Last) { Reason = e.Value.Reason }).ToArray();
    }
}
