using WindowSocks.Core;

namespace WindowSocks.Service;

// Bound programs stay blocked whenever the service is not routing them (see BindingFirewall).
public sealed partial class Controller
{
    // Null until the first update after start: a previous run that crashed may have left other
    // binding images in the persistent set, so the first update always replaces the whole set.
    private string[]? bindingFirewallImages;
    private string? bindingFirewallError;
    // Every program seen in a binding is remembered until the binding is removed: a launcher's
    // game or a child that is not running at the moment of a crash is still blocked then.
    private readonly Dictionary<string, HashSet<string>> bindingSeenImages = [];

    private string[] BindingImages(IEnumerable<string?> paths) =>
        BindingFirewall.Images(paths, Environment.GetFolderPath(Environment.SpecialFolder.Windows), AppContext.BaseDirectory);

    private void SyncBindingFirewall(IEnumerable<(string Key, string? Path)> seen)
    {
        if (sandboxFirewall is null || stopping) return;
        foreach (var (key, path) in seen) {
            if (string.IsNullOrWhiteSpace(path)) continue;
            if (!bindingSeenImages.TryGetValue(key, out var set)) bindingSeenImages[key] = set = new(StringComparer.OrdinalIgnoreCase);
            set.Add(path);
        }
        foreach (string key in bindingSeenImages.Keys.Where(k => config.Bindings.All(b => b.TargetKey != k)).ToArray()) bindingSeenImages.Remove(key);
        var next = BindingImages(bindingSeenImages.Values.SelectMany(s => s));
        if (bindingFirewallImages is not null && next.SequenceEqual(bindingFirewallImages, StringComparer.OrdinalIgnoreCase)) return;
        // Before sandbox/browser initialisation the shared set is incomplete; initialisation applies
        // the whole set, these images included, and the next rule update retries.
        if (!sandboxFirewallReady) return;
        var previous = bindingFirewallImages; bindingFirewallImages = next;
        try { ApplyFirewallImages(sandboxFirewallImages, browserImages); bindingFirewallError = null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) {
            bindingFirewallImages = previous;
            if (bindingFirewallError != ex.Message) { bindingFirewallError = ex.Message; Log("綁定程式的服務中斷防護未更新，將自動重試：" + ex.Message); }
        }
    }

    // Exit, stop and uninstall are intentional: bound programs get their normal network back.
    private void ReleaseBindingFirewall()
    {
        if (sandboxFirewall is null || bindingFirewallImages is not { Length: > 0 } || !sandboxFirewallReady) return;
        var previous = bindingFirewallImages; bindingFirewallImages = [];
        try { ApplyFirewallImages(sandboxFirewallImages, browserImages); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) {
            bindingFirewallImages = previous; Log("移除綁定程式的服務中斷防護未完成：" + ex.Message);
        }
    }
}
