using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using WindowSocks.Core;
using WindowSocks.Desktop;

internal static partial class Program
{
    // Browser multi-instance window against an offline fake service: layout, rows, node choices, actions.
    private sealed class BrowserFakeBackend(Snapshot state) : Backend(Path.Combine(Path.GetTempPath(), "xa-browser-ui-" + Guid.NewGuid().ToString("N")))
    {
        public Snapshot State = state;
        public BrowserSaveRequest? Saved;
        public override Task<Snapshot> BrowserSnapshot(CancellationToken ct = default) => Task.FromResult(State);
        public override Task<BrowserInstall[]> DetectBrowsers(CancellationToken ct = default) =>
            Task.FromResult(new[] { new BrowserInstall("Chrome", @"C:\Program Files\Google\Chrome\Application", @"C:\Program Files\Google\Chrome\Application\chrome.exe", "120.0.6099.1") });
        public override Task<BrowserInstanceProfile> SaveBrowser(BrowserSaveRequest request, CancellationToken ct = default)
        {
            Saved = request;
            var profile = new BrowserInstanceProfile { Name = request.Name, Browser = request.Browser, ProxyId = request.ProxyId, MirrorDirectory = @"C:\ProgramData\WindowSocks\Browsers\x\Application" };
            State = State with { BrowserInstances = State.BrowserInstances.Append(profile).ToArray() };
            return Task.FromResult(profile);
        }
    }
    private static async Task RunBrowserUi()
    {
        var nodes = Enumerable.Range(1, 4).Select(i => new ProxyProfile { Name = "節點 " + i, Host = "192.0.2." + i, Port = 1080 }).ToArray();
        var running = new BrowserInstanceProfile { Name = "Chrome A", ProxyId = nodes[0].Id, MirrorDirectory = @"C:\ProgramData\WindowSocks\Browsers\a\Application", MirroredVersion = "120.0.6099.1" };
        var state = new Snapshot(nodes, [new InstanceBinding { TargetKey = running.TargetKey, Kind = "Browser", ProxyId = nodes[0].Id, Enabled = true, IncludeChildren = true }], [],
            [new ProbeResult(nodes[0].Id, true, true, true, true, "198.51.100.1", "198.51.100.1", 5, "ok", DateTimeOffset.UtcNow)], [], new(true, true, true, true, "0.1.40", "", [])) {
            SupportsBrowserInstances = true, BrowserInstances = [running],
            BrowserStatuses = [new(running.Id, true, false, true, "120.0.6099.1", "代理執行中", "")],
            GlobalProxy = new() { Enabled = true, ProxyId = nodes[3].Id } };
        var backend = new BrowserFakeBackend(state);
        var window = new BrowserWindow(backend, state) { ShowInTaskbar = false, Left = -5000, Top = -5000, WindowStartupLocation = WindowStartupLocation.Manual };
        try {
            window.Show();
            await Until(() => ((ComboBox)window.FindName("BrowserChoice")).Items.Count == 1);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var grid = (DataGrid)window.FindName("Instances");
            Check(grid.Items.Count == 1 && ((BrowserWindow.BrowserRow)grid.Items[0]).State == "代理執行中", "Saved browser instance row missing or wrong state.");
            var newNode = (ComboBox)window.FindName("NewNode");
            var offered = newNode.Items.Cast<BrowserWindow.NodeOption>().Select(o => o.Id).ToArray();
            Check(offered.SequenceEqual(new[] { nodes[1].Id, nodes[2].Id }), "New instance must only offer nodes unused by other instances and the global proxy.");
            Check(((TextBox)window.FindName("NewName")).Text == "Chrome B", "Default name should continue the A, B, C sequence.");
            Check(!((Button)window.FindName("StopButton")).IsEnabled && !((Button)window.FindName("LaunchButton")).IsEnabled, "Instance actions must wait for a selection.");
            grid.SelectedIndex = 0; await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(((Button)window.FindName("StopButton")).IsEnabled && !((Button)window.FindName("RemoveButton")).IsEnabled, "A running instance can be closed but not removed.");
            // Start pages: defaults with the IP lookup page ticked first; reorder, add and untick are saved.
            var pages = (ListBox)window.FindName("StartPageList");
            var rows = pages.Items.Cast<BrowserWindow.StartPageRow>().ToArray();
            Check(rows.Length == 3 && rows[0].Url == "https://ipinfo.io/" && rows[0].Enabled && !rows[1].Enabled, "Default start pages wrong.");
            ((TextBox)window.FindName("NewStartPage")).Text = "example.com/start";
            ((Button)window.FindName("AddStartPageButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            pages.SelectedIndex = 3; ((Button)window.FindName("StartPageUp")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(StartPages.Opened(UiPreferences.Current.BrowserStartPages).SequenceEqual(["https://ipinfo.io/", "https://example.com/start"]), "Added start page was not saved in order.");
            pages.SelectedIndex = 2; ((Button)window.FindName("StartPageUp")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            pages.SelectedIndex = 1; ((Button)window.FindName("StartPageUp")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(StartPages.Opened(UiPreferences.Current.BrowserStartPages)[0] == "https://example.com/start", "Moved start page is not the first tab.");
            ((TextBox)window.FindName("NewStartPage")).Text = "javascript:alert(1)";
            ((Button)window.FindName("AddStartPageButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(pages.Items.Count == 4, "An unsafe start page address was accepted.");
            ((Button)window.FindName("ResetStartPageButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var change = (ComboBox)window.FindName("ChangeNode");
            Check(change.Items.Cast<BrowserWindow.NodeOption>().Any(o => o.Id == nodes[0].Id), "Changing node must offer the instance's current node.");
            ((Button)window.FindName("AddButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => backend.Saved is not null && grid.Items.Count == 2);
            Check(backend.Saved!.Name == "Chrome B" && backend.Saved.ProxyId == nodes[1].Id, "Adding did not send the chosen name and node.");
            window.Width = window.MinWidth; window.Height = window.MinHeight; window.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(((Button)window.FindName("AddButton")).ActualWidth > 60, "Add button collapsed at the minimum window size.");
            Console.WriteLine("Browser multi-instance UI checks passed.");
        } finally { window.Close(); }
    }
}
