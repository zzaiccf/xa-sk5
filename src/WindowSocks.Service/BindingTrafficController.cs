using WindowSocks.Core;

namespace WindowSocks.Service;

// Per-binding traffic totals. The engine counts each process; a launcher's short-lived children
// leave the member list when they exit, so their last totals are kept for the binding's lifetime.
public sealed partial class Controller
{
    private readonly object trafficSync = new();
    private readonly Dictionary<string, (long Sent, long Received)> retiredTraffic = [];
    private readonly Dictionary<string, Dictionary<ProcessIdentity, (long Sent, long Received)>> memberTraffic = [];

    private (long Sent, long Received) BindingTraffic(string key, Dictionary<ProcessIdentity, (long Sent, long Received)> live)
    {
        lock (trafficSync) {
            var retired = retiredTraffic.GetValueOrDefault(key);
            if (memberTraffic.TryGetValue(key, out var previous))
                foreach (var (member, total) in previous)
                    if (!live.ContainsKey(member)) retired = (retired.Sent + total.Sent, retired.Received + total.Received);
            retiredTraffic[key] = retired; memberTraffic[key] = live;
            return (retired.Sent + live.Values.Sum(v => v.Sent), retired.Received + live.Values.Sum(v => v.Received));
        }
    }

    private void ForgetTraffic()
    {
        lock (trafficSync)
            foreach (string key in retiredTraffic.Keys.Where(k => config.Bindings.All(b => b.TargetKey != k)).ToArray()) { retiredTraffic.Remove(key); memberTraffic.Remove(key); }
    }
}
