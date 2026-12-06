using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using WindowSocks.Core;

namespace WindowSocks.Desktop;

public partial class BrowserWindow : Window
{
    private readonly Backend backend;
    private Snapshot state;
    private BrowserInstall[] installs = [];
    private bool busy, refreshing;
    private Guid? preferred;
    private string nodeStamp = "";
    private readonly CancellationTokenSource lifetime = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(3) };
    public sealed record NodeOption(Guid Id, string Label);
    public sealed record BrowserRow(BrowserInstanceProfile Profile, string Name, string Browser, string Node, string State, string Exit, string Detail, bool Running, bool Preparing);
    public bool Changed { get; private set; }

    public BrowserWindow(Backend backend, Snapshot state, Guid? select = null)
    {
        this.backend = backend; this.state = state; preferred = select;
        InitializeComponent(); WindowFit.Attach(this);
        HighContrastFallback.Note(LimitNote, LimitText);
        Render();
        timer.Tick += async (_, _) => { if (!busy) await RefreshState(); };
        Loaded += async (_, _) => { await DetectInstalls(); await RefreshState(); timer.Start(); };
        Closed += (_, _) => { timer.Stop(); lifetime.Cancel(); };
    }

    private async Task DetectInstalls()
    {
        try {
            installs = await backend.DetectBrowsers(lifetime.Token);
            BrowserChoice.ItemsSource = installs;
            BrowserChoice.SelectedIndex = installs.Length > 0 ? 0 : -1;
            DetectHint.Text = installs.Length == 0
                ? "找不到 Google Chrome 或 Microsoft Edge。請先安裝瀏覽器，再重新開啟此視窗。"
                : "第一次啟動會建立專用資料夾；之後啟動只需數秒。";
        } catch (Exception ex) when (ex is not OutOfMemoryException) { if (!lifetime.IsCancellationRequested) DetectHint.Text = ex.Message; }
        UpdateButtons();
    }

    private HashSet<Guid> UsedNodes(Guid? except) =>
        state.Bindings.Where(b => b.TargetKey != (except is { } id ? BrowserInstances.KeyPrefix + id.ToString("N") : "")).Select(b => b.ProxyId)
            .Concat(state.SandboxInstances.Select(p => p.ProxyId))
            .Concat(state.BrowserInstances.Where(p => p.Id != except).Select(p => p.ProxyId))
            .Concat(state.GlobalProxy.Enabled ? [state.GlobalProxy.ProxyId] : [])
            // Same reservations the service enforces (fixed VMware machines and running VM sessions).
            .Concat(state.Vmware is { } vm && !vm.Settings.ByStartup ? vm.Settings.Machines.Where(m => !m.UseLocalNetwork).Select(m => m.ProxyId) : [])
            .Concat(state.Vmware?.Machines.Where(m => !m.UseLocalNetwork).Select(m => m.ProxyId) ?? [])
            .Where(id => id != Guid.Empty).ToHashSet();
    private NodeOption[] Nodes(Guid? except)
    {
        var used = UsedNodes(except);
        return state.Proxies.Where(p => !used.Contains(p.Id)).Select(p => new NodeOption(p.Id, ProxyNodeDisplay.PickerLabelFor(p, state.Probes))).ToArray();
    }

    private void Render()
    {
        var rows = state.BrowserInstances.Select(p => {
            var status = state.BrowserStatuses.FirstOrDefault(s => s.Id == p.Id);
            var node = state.Proxies.FirstOrDefault(n => n.Id == p.ProxyId);
            var probe = state.Probes.FirstOrDefault(r => r.ProxyId == p.ProxyId);
            return new BrowserRow(p, p.Name, BrowserCatalog.ShortName(p.Browser), node is null ? "節點已移除" : ProxyNodeDisplay.PickerLabelFor(node, state.Probes),
                status?.State ?? "未啟動", probe?.TcpExit ?? "未驗證", status?.Detail ?? "", status?.Running == true, status?.Preparing == true);
        }).ToArray();
        Guid? selected = (Instances.SelectedItem as BrowserRow)?.Profile.Id ?? preferred;
        Instances.ItemsSource = rows;
        Instances.SelectedItem = rows.FirstOrDefault(r => r.Profile.Id == selected);
        if (Instances.SelectedItem is not null) preferred = null;
        string stamp = string.Join("|", state.Proxies.Select(p => p.Id + ProxyNodeDisplay.PickerLabelFor(p, state.Probes))) + "#" + string.Join(",", UsedNodes(null));
        if (stamp != nodeStamp) {
            nodeStamp = stamp;
            var keep = NewNode.SelectedValue;
            NewNode.ItemsSource = Nodes(null);
            NewNode.SelectedValue = keep; if (NewNode.SelectedIndex < 0 && NewNode.Items.Count > 0) NewNode.SelectedIndex = 0;
            RenderChangeNode();
        }
        if (NewName.Text.Trim().Length == 0 || state.BrowserInstances.Any(p => p.Name.Equals(NewName.Text.Trim(), StringComparison.OrdinalIgnoreCase)))
            NewName.Text = BrowserInstances.NextName((BrowserChoice.SelectedItem as BrowserInstall)?.Browser ?? "Chrome", state.BrowserInstances.Select(p => p.Name));
        UpdateButtons();
    }
    private void RenderChangeNode()
    {
        if (Instances.SelectedItem is BrowserRow row) {
            ChangeNode.ItemsSource = Nodes(row.Profile.Id);
            ChangeNode.SelectedValue = row.Profile.ProxyId;
        } else ChangeNode.ItemsSource = Array.Empty<NodeOption>();
    }
    private void UpdateButtons()
    {
        var row = Instances.SelectedItem as BrowserRow;
        AddButton.IsEnabled = !busy && installs.Length > 0 && NewNode.Items.Count > 0 && state.BrowserInstances.Length < BrowserInstances.MaximumInstances;
        AddButton.ToolTip = installs.Length == 0 ? "找不到可用的瀏覽器" : NewNode.Items.Count == 0 ? "沒有可用的節點：每個實例需要一個未被其他窗口使用的節點" : state.BrowserInstances.Length >= BrowserInstances.MaximumInstances ? $"最多 {BrowserInstances.MaximumInstances} 個實例" : null;
        LaunchButton.IsEnabled = !busy && row is { Preparing: false };
        LaunchAllButton.IsEnabled = !busy && state.BrowserInstances.Length > 0;
        StopButton.IsEnabled = !busy && row is { Running: true };
        ShortcutButton.IsEnabled = !busy && row is not null;
        RemoveButton.IsEnabled = !busy && row is { Running: false, Preparing: false };
        ChangeNode.IsEnabled = ChangeNodeButton.IsEnabled = !busy && row is not null;
    }

    private async Task RefreshState()
    {
        if (refreshing || lifetime.IsCancellationRequested) return; refreshing = true;
        try { state = await backend.BrowserSnapshot(lifetime.Token); if (!lifetime.IsCancellationRequested) Render(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { if (!lifetime.IsCancellationRequested) ProgressText.Text = ex.Message; }
        finally { refreshing = false; }
    }
    private async Task Work(Func<CancellationToken, Task<string>> action)
    {
        if (busy) return; busy = true; UpdateButtons();
        try { string done = await action(lifetime.Token); if (!lifetime.IsCancellationRequested) ProgressText.Text = done; Changed = true; }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException) { if (!lifetime.IsCancellationRequested) ProgressText.Text = ex.Message; }
        finally { busy = false; if (!lifetime.IsCancellationRequested) { await RefreshState(); UpdateButtons(); } }
    }
    private Progress<string> Progress() => new(text => { if (!lifetime.IsCancellationRequested) ProgressText.Text = text; });

    private void BrowserChoiceChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (BrowserChoice.SelectedItem is BrowserInstall install)
            NewName.Text = BrowserInstances.NextName(install.Browser, state.BrowserInstances.Select(p => p.Name));
    }
    private void InstanceSelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) { RenderChangeNode(); UpdateButtons(); }
    private void InstanceDoubleClick(object sender, MouseButtonEventArgs e) { if (LaunchButton.IsEnabled) LaunchSelected(sender, e); }

    private async void AddInstance(object sender, RoutedEventArgs e)
    {
        if (BrowserChoice.SelectedItem is not BrowserInstall install || NewNode.SelectedValue is not Guid node) { ProgressText.Text = "請選擇瀏覽器與節點。"; return; }
        string name = NewName.Text.Trim();
        await Work(async ct => {
            var profile = await backend.SaveBrowser(new(null, name, install.Browser, node), ct);
            preferred = profile.Id;
            return $"已新增「{profile.Name}」。按「啟動」開始使用；第一次啟動會建立專用資料夾。";
        });
    }
    private async void LaunchSelected(object sender, RoutedEventArgs e)
    {
        if (Instances.SelectedItem is not BrowserRow row) return;
        await Work(async ct => { await backend.LaunchBrowser(row.Profile.Id, Progress(), ct); return $"已啟動「{row.Name}」。請在瀏覽器內開啟 IP 查詢網站核對實際 IP。"; });
    }
    private async void LaunchAll(object sender, RoutedEventArgs e) => await Work(async ct => {
        var failures = new List<string>(); int started = 0;
        foreach (var profile in state.BrowserInstances.ToArray()) {
            if (state.BrowserStatuses.FirstOrDefault(s => s.Id == profile.Id) is { Running: true }) continue;
            try { await backend.LaunchBrowser(profile.Id, Progress(), ct); started++; }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException) { failures.Add($"{profile.Name}：{ex.Message}"); }
        }
        return failures.Count == 0 ? $"已啟動 {started} 個實例。" : $"已啟動 {started} 個實例；未完成：\n" + string.Join("\n", failures);
    });
    private async void StopSelected(object sender, RoutedEventArgs e)
    {
        if (Instances.SelectedItem is not BrowserRow row) return;
        if (MessageBox.Show(this, $"關閉「{row.Name}」的所有視窗？未儲存的網頁內容可能遺失。", "關閉瀏覽器實例", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await Work(async ct => { await backend.StopBrowser(row.Profile.Id, ct); return $"已關閉「{row.Name}」。"; });
    }
    private void CreateShortcut(object sender, RoutedEventArgs e)
    {
        if (Instances.SelectedItem is not BrowserRow row) return;
        try {
            if (row.Profile.MirroredVersion.Length == 0) { ProgressText.Text = "請先啟動一次，建立專用資料夾後再建立捷徑。"; return; }
            ProgressText.Text = "已建立桌面捷徑：" + Backend.CreateBrowserShortcut(row.Profile);
        } catch (Exception ex) when (ex is not OutOfMemoryException) { ProgressText.Text = "無法建立捷徑：" + ex.Message; }
    }
    private async void RemoveSelected(object sender, RoutedEventArgs e)
    {
        if (Instances.SelectedItem is not BrowserRow row) return;
        var answer = MessageBox.Show(this, $"移除「{row.Name}」？\n\n按「是」：一併刪除此實例的登入資料、Cookie 與擴充功能。\n按「否」：只移除實例，保留這些資料在本機。\n\n移除後此實例的節點即可分配給其他窗口。",
            "移除瀏覽器實例", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
        if (answer == MessageBoxResult.Cancel) return;
        await Work(async ct => {
            await backend.RemoveBrowser(row.Profile.Id, deleteData: answer == MessageBoxResult.Yes, ct);
            return answer == MessageBoxResult.Yes ? $"已移除「{row.Name}」及其登入資料。" : $"已移除「{row.Name}」；登入資料保留在本機。";
        });
    }
    private async void ApplyNode(object sender, RoutedEventArgs e)
    {
        if (Instances.SelectedItem is not BrowserRow row || ChangeNode.SelectedValue is not Guid node) return;
        if (node == row.Profile.ProxyId) { ProgressText.Text = "節點沒有變更。"; return; }
        await Work(async ct => {
            await backend.SaveBrowser(new(row.Profile.Id, row.Profile.Name, row.Profile.Browser, node), ct);
            return row.Running ? $"「{row.Name}」已改用新節點；已開啟的網頁請重新整理。" : $"「{row.Name}」的節點已更新。";
        });
    }
    private void CloseWindow(object sender, RoutedEventArgs e) => Close();
}
