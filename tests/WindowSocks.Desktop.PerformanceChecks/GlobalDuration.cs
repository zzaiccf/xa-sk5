using System;
using System.Linq;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using WindowSocks.Core;
using WindowSocks.Desktop;

internal static partial class Program
{
    private static async Task RunGlobalDuration()
    {
        string output = Path.Combine(Root, "artifacts", "global-duration"); Directory.CreateDirectory(output);
        var fixture = new Fixture(); fixture.Discovery.TrySetResult([]); fixture.Adapters.TrySetResult([]);
        var profile = new ProxyProfile { Name = "測試線路", Host = "192.0.2.10", Port = 1080 };
        var since = DateTimeOffset.UtcNow.AddHours(-25).AddMinutes(-2);
        fixture.State = fixture.State with {
            Proxies = [profile], Probes = [new(profile.Id, true, true, true, true, "203.0.113.20", "203.0.113.20", 5, "synthetic", DateTimeOffset.UtcNow)],
            GlobalProxy = new() { Enabled = true, ProxyId = profile.Id },
            GlobalProxyRouting = true, GlobalProxyConnectedAt = since,
            Diagnostics = fixture.State.Diagnostics with { EngineRunning = true }
        };
        var backend = new FakeBackend(fixture);
        var alerts = new System.Collections.Generic.List<string>();
        var main = new MainWindow(backend, backgroundNotification: (_, message, _) => alerts.Add(message)) { ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -5000, Top = -5000 };
        Task Refresh() => (Task)typeof(MainWindow).GetMethod("Refresh", Private)!.Invoke(main, [false, true])!;
        try {
            main.Show(); await Until(() => backend.Snapshots > 0 && ((TextBlock)main.FindName("GlobalDuration")).Text.StartsWith("1 天 01:02:"));
            ((DispatcherTimer)typeof(MainWindow).GetField("timer", Private)!.GetValue(main)!).Stop();
            await Until(() => backend.Snapshots >= 2);
            var duration = (TextBlock)main.FindName("GlobalDuration");
            string first = duration.Text; int calls = backend.Snapshots;
            await Until(() => duration.Text != first);
            Check(backend.Snapshots == calls, "Second ticks queried the service instead of using its session timestamp.");
            main.Width = main.MinWidth; main.Height = main.MinHeight; main.UpdateLayout();
            SaveBulkImage(main, Path.Combine(output, "global-duration-minimum.png"));
            var policies = (FrameworkElement)main.FindName("GlobalPolicies");
            var bounds = duration.TransformToAncestor(policies).TransformBounds(new Rect(duration.RenderSize));
            Check(duration.ActualWidth > 0 && bounds.Left >= 0 && bounds.Right <= policies.ActualWidth + 1 && bounds.Bottom <= policies.ActualHeight + 1,
                "Duration was clipped at the minimum window size.");
            main.Width = 1280; main.Height = 820; main.UpdateLayout();
            SaveBulkImage(main, Path.Combine(output, "global-duration-normal.png"));
            fixture.State = fixture.State with { GlobalProxyRouting = false, GlobalProxyConnectedAt = null }; await Refresh();
            Check(duration.Text == "—", "Blocked global routing continued counting.");
            fixture.State = fixture.State with { GlobalProxyRouting = true, GlobalProxyConnectedAt = DateTimeOffset.UtcNow }; await Refresh();
            Check(duration.Text.StartsWith("00:00:"), "Restored global session did not reset its display.");
            backend.Disconnect();
            typeof(MainWindow).GetMethod("UpdateGlobalDuration", Private)!.Invoke(main, null);
            Check(duration.Text == "未確認", "Disconnected service kept counting cached time.");
            fixture.State = fixture.State with { GlobalProxyConnectedAt = null }; await Refresh();
            Check(duration.Text == "待服務提供", "An older service fabricated a local duration.");
            int durationRpcCalls = backend.Snapshots - calls - 3;
            var today = DateOnly.FromDateTime(DateTime.Today);
            profile.ExpiresOn = today.AddDays(3);
            fixture.State = fixture.State with { SupportsGlobalExpiryFallback = true };
            await Refresh(); await Refresh();
            var text = (TextBlock)main.FindName("ExpiryText");
            Check(alerts.Count == 1 && text.Text.Contains("00:00"), "The advance warning was missing or repeated on refresh.");
            profile.ExpiresOn = today.AddDays(1);
            await Refresh();
            Check(alerts.Count == 2 && text.Text.Contains("剩 1 天"), "The last-day reminder was missing.");
            profile.ExpiresOn = today;
            fixture.State = fixture.State with { GlobalProxy = fixture.State.GlobalProxy with { Enabled = false, ExpiryFallbackOn = today } };
            await Refresh(); await Refresh();
            Check(alerts.Count == 3 && text.Text.Contains("已切換本地網路"), "The local fallback confirmation was missing or repeated.");
            var dialog = new GlobalProxyWindow([profile], new() { BypassRemoteControl = false, BypassRdHost = true });
            Check(((CheckBox)dialog.FindName("BypassRdHost")).IsChecked == true && ((CheckBox)dialog.FindName("BypassRemoteControl")).IsChecked == false,
                "The independent host choice was lost when the remote group was off.");
            dialog.Close();
            // The global picker says who holds a node: a sandbox keeps it, a browser instance shares it.
            ProxyProfile held = new() { Name = "沙盒節點", Host = "192.0.2.11", Port = 1080 }, browsing = new() { Name = "瀏覽器節點", Host = "192.0.2.12", Port = 1080 };
            var occupied = fixture.State with { GlobalProxy = new(), Bindings = [], SandboxInstances = [SandboxInstances.Create("遊戲 A", @"C:\SyntheticGame\Launcher.exe", held.Id)], BrowserInstances = [new() { Name = "Chrome A", ProxyId = browsing.Id }] };
            dialog = new GlobalProxyWindow([held, browsing], new(), state: occupied) { ShowInTaskbar = false, Left = -5000, Top = -5000, WindowStartupLocation = WindowStartupLocation.Manual };
            var picker = (ComboBox)dialog.FindName("Proxy"); var offered = picker.Items.Cast<ProxyNodeDisplay>().ToArray();
            Check(!offered[0].Usable && offered[0].UseNote.Contains("遊戲 A") && offered[1].Usable && offered[1].UseNote.Contains("共用") && Equals(picker.SelectedValue, browsing.Id), "The global node picker does not say who uses a node or preselects a taken one.");
            dialog.Show(); picker.IsDropDownOpen = true; await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(picker.ItemContainerGenerator.ContainerFromIndex(0) is ComboBoxItem { IsEnabled: false }, "A node held by a sandbox can be chosen as the global one.");
            picker.IsDropDownOpen = false; SaveBulkImage(dialog, Path.Combine(output, "global-node-picker.png")); dialog.Close();
            File.WriteAllText(Path.Combine(output, "summary.json"), System.Text.Json.JsonSerializer.Serialize(new {
                version = AppReleasePackage.CurrentVersion, passed = true, perSecondRpcCalls = durationRpcCalls, expiryAlerts = alerts.Count,
                checks = new[] { "service timestamp with days", "one-second ticks without RPC", "minimum window layout", "interruption and restoration", "offline state", "legacy service", "expiry banner and notification deduplication", "independent host checkbox" },
                scope = "Isolated WPF with synthetic backend. No live proxy or service changes."
            }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine("Global duration WPF verification passed: " + output);
        } finally { typeof(MainWindow).GetField("quitting", Private)!.SetValue(main, true); main.Close(); }
    }
}
