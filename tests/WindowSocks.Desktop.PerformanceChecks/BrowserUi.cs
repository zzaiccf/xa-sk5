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
        var box = SandboxInstances.Create("遊戲 A", @"C:\SyntheticGame\Launcher.exe", nodes[2].Id) with { ColorIndex = 0 };
        var state = new Snapshot(nodes, [new InstanceBinding { TargetKey = running.TargetKey, Kind = "Browser", ProxyId = nodes[0].Id, Enabled = true, IncludeChildren = true }], [],
            [new ProbeResult(nodes[0].Id, true, true, true, true, "198.51.100.1", "198.51.100.1", 5, "ok", DateTimeOffset.UtcNow)], [], new(true, true, true, true, "0.1.40", "", [])) {
            SupportsBrowserInstances = true, BrowserInstances = [running], SandboxInstances = [box],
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
            // Free first, then what a sandbox or the global proxy uses (same IP by choice), last what another browser keeps.
            var offered = newNode.Items.Cast<BrowserWindow.NodeOption>().ToArray();
            Check(offered.Select(o => o.Id).SequenceEqual(new[] { nodes[1].Id, nodes[2].Id, nodes[3].Id, nodes[0].Id }) && offered.Select(o => o.Usable).SequenceEqual(new[] { true, true, true, false }), "New instance does not list free, shareable and taken nodes in that order.");
            Check(offered[1].Label.Contains("沙盒「遊戲 A」共用") && offered[2].Label.Contains("全局代理共用") && offered[3].Label.Contains("Chrome A") && Equals(newNode.SelectedValue, nodes[1].Id), "Node choices do not say who uses them, or a shared node was preselected.");
            Check(((BrowserWindow.BrowserRow)grid.Items[0]).Color != InstanceColors.Hex(box.ColorIndex), "A browser instance wears the colour of a sandbox instance.");
            newNode.IsDropDownOpen = true; await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(newNode.ItemContainerGenerator.ContainerFromIndex(3) is ComboBoxItem { IsEnabled: false } && newNode.ItemContainerGenerator.ContainerFromIndex(1) is ComboBoxItem { IsEnabled: true }, "A taken node can be clicked or a shareable one cannot.");
            newNode.IsDropDownOpen = false;
            Check(((TextBox)window.FindName("NewName")).Text == "Chrome B", "Default name should continue the A, B, C sequence.");
            Check(!((Button)window.FindName("StopButton")).IsEnabled && !((Button)window.FindName("LaunchButton")).IsEnabled, "Instance actions must wait for a selection.");
            grid.SelectedIndex = 0; await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Check(((Button)window.FindName("StopButton")).IsEnabled && !((Button)window.FindName("RemoveButton")).IsEnabled, "A running instance can be closed but not removed.");
            // Every row starts and closes its own instance, as in the sandbox window.
            var own = (BrowserWindow.BrowserRow)grid.Items[0];
            Check(!own.CanLaunch && own.CanStop, "The row of a running instance offers the wrong action.");
            Check(((UIElement)window.FindName("EmptyInstances")).Visibility == Visibility.Collapsed && ((UIElement)window.FindName("InstancePanel")).Visibility == Visibility.Visible, "The hint for an empty list is shown next to instances.");
            // Start pages: defaults with the IP lookup page ticked first; reorder, add and untick are saved.
            var pages = (ListBox)window.FindName("StartPageList");
            var rows = pages.Items.Cast<BrowserWindow.StartPageRow>().ToArray();
            Check(rows.Length == 3 && rows[0].Url == StartPages.IpPage && rows[0].Enabled && !rows[1].Enabled, "Default start pages wrong.");
            ((TextBox)window.FindName("NewStartPage")).Text = "example.com/start";
            ((Button)window.FindName("AddStartPageButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            pages.SelectedIndex = 3; ((Button)window.FindName("StartPageUp")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(StartPages.Opened(UiPreferences.Current.BrowserStartPages).SequenceEqual([StartPages.IpPage, "https://example.com/start"]), "Added start page was not saved in order.");
            pages.SelectedIndex = 2; ((Button)window.FindName("StartPageUp")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            pages.SelectedIndex = 1; ((Button)window.FindName("StartPageUp")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(StartPages.Opened(UiPreferences.Current.BrowserStartPages)[0] == "https://example.com/start", "Moved start page is not the first tab.");
            ((TextBox)window.FindName("NewStartPage")).Text = "javascript:alert(1)";
            ((Button)window.FindName("AddStartPageButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(pages.Items.Count == 4, "An unsafe start page address was accepted.");
            ((Button)window.FindName("ResetStartPageButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var change = (ComboBox)window.FindName("ChangeNode");
            Check(change.Items.Cast<BrowserWindow.NodeOption>().Any(o => o.Id == nodes[0].Id), "Changing node must offer the instance's current node.");
            // Neither the rows nor a node picked but not applied yet are disturbed by the refresh every three seconds.
            change.SelectedValue = nodes[2].Id; var shownRows = grid.ItemsSource;
            async Task Refresh() => await (Task)typeof(BrowserWindow).GetMethod("RefreshState", Private)!.Invoke(window, [])!;
            await Refresh();
            Check(ReferenceEquals(shownRows, grid.ItemsSource) && Equals(change.SelectedValue, nodes[2].Id), "Refreshing discarded the picked node or rebuilt unchanged rows.");
            backend.State = backend.State with { BrowserStatuses = [new(running.Id, true, false, true, "120.0.6099.1", "正在綁定節點", "")] };
            await Refresh();
            Check(((BrowserWindow.BrowserRow)grid.Items[0]).State == "正在綁定節點" && grid.SelectedItems.Count == 1 && Equals(change.SelectedValue, nodes[2].Id), "A changed row lost its selection or the picked node.");
            SaveBulkImage(window, Path.Combine(Output, "browser-normal.png"));
            ((Button)window.FindName("AddButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => backend.Saved is not null && grid.Items.Count == 2);
            Check(backend.Saved!.Name == "Chrome B" && backend.Saved.ProxyId == nodes[1].Id, "Adding did not send the chosen name and node.");
            Check(Equals(newNode.SelectedValue, nodes[2].Id) && newNode.Items.Cast<BrowserWindow.NodeOption>().Count(o => !o.Usable) == 2, "The next new instance still points at the node just taken.");
            Check(window.FindName("SharedNote") is TextBlock { Visibility: Visibility.Visible } note && note.Text.Contains("遊戲 A"), "A shared node was preselected without saying so.");
            window.Width = window.MinWidth; window.Height = window.MinHeight; window.UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            SaveBulkImage(window, Path.Combine(Output, "browser-minimum.png"));
            Check(((Button)window.FindName("AddButton")).ActualWidth > 60, "Add button collapsed at the minimum window size.");
            string Label(string value) => new MainWindow.TargetRow(new(running.TargetKey, running.Name, "Browser", "", -1, false, []), running.Name, "", "", value, "", "").StateLabel;
            Check(Label("尚未建立") == "未啟動" && Label("需要處理") == "需要處理", "The window list calls a browser instance that was never started unproxied.");
            Console.WriteLine("Browser multi-instance UI checks passed.");
        } finally { window.Close(); }
    }
}
