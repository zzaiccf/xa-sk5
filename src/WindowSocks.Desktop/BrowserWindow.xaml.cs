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
    private HashSet<Guid> preferred;
    private bool rendering;
    // The instance shown in the change-node picker and the node it had when shown.
    private (Guid Instance, Guid Node)? changing;
    private readonly CancellationTokenSource lifetime = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(3) };
    public sealed record NodeOption(Guid Id, string Label, bool Usable = true, string SharedWith = "") { public bool Free => Usable && SharedWith.Length == 0; }
    public sealed record BrowserRow(BrowserInstanceProfile Profile, string Name, string Browser, string Node, string State, string Exit, string Detail, bool Running, bool Preparing)
    {
        public string? Color { get; init; }
        public bool CanLaunch { get; init; }
        public bool CanStop { get; init; }
        public string StateTip => Detail.Length > 0 ? State + "\n" + Detail : State;
    }
    public bool Changed { get; private set; }

    public BrowserWindow(Backend backend, Snapshot state, Guid? select = null, IEnumerable<Guid>? selectMany = null)
    {
        this.backend = backend; this.state = state; preferred = (selectMany ?? []).Concat(select is { } one ? [one] : []).ToHashSet();
        InitializeComponent(); WindowFit.Attach(this);
        HighContrastFallback.Note(LimitNote, LimitText);
        LoadStartPages();
        Render();
        timer.Tick += async (_, _) => { if (!busy) await RefreshState(); };
        Loaded += async (_, _) => { await DetectInstalls(); await RefreshState(); timer.Start(); };
        Closing += (_, e) => {
            if (busy && MessageBox.Show(this, "還有工作在進行，關閉視窗會中斷它；啟動到一半的瀏覽器會被關閉。確定關閉？", "瀏覽器多開", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) e.Cancel = true;
        };
        Closed += (_, _) => { timer.Stop(); lifetime.Cancel(); };
    }

    // ---- start pages (stored per user in UiPreferences, applied when xa sk5 starts an instance) ----
    public sealed class StartPageRow : System.ComponentModel.INotifyPropertyChanged
    {
        private bool enabled;
        public StartPageRow(string url, bool enabled) { Url = url; this.enabled = enabled; }
        public string Url { get; }
        public bool Enabled { get => enabled; set { enabled = value; PropertyChanged?.Invoke(this, new(nameof(Enabled))); } }
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    }
    private readonly System.Collections.ObjectModel.ObservableCollection<StartPageRow> startPages = [];
    private void LoadStartPages()
    {
        startPages.Clear();
        foreach (var page in UiPreferences.Current.BrowserStartPages ?? []) startPages.Add(new(page.Url, page.Enabled));
        StartPageList.ItemsSource = startPages; UpdateStartPageButtons();
    }
    private void SaveStartPages()
    {
        UiPreferences.Current.BrowserStartPages = startPages.Select(p => new BrowserStartPage(p.Url, p.Enabled)).ToList();
        UiPreferences.Current.Save();
        int opened = StartPages.Opened(UiPreferences.Current.BrowserStartPages).Length;
        ProgressText.Text = opened == 0 ? "已儲存：啟動時不開啟網頁。" : $"已儲存：啟動時開啟 {opened} 個網頁，第一個分頁是 {StartPages.Opened(UiPreferences.Current.BrowserStartPages)[0]}。";
        UpdateStartPageButtons();
    }
    private void UpdateStartPageButtons()
    {
        int index = StartPageList.SelectedIndex;
        StartPageUp.IsEnabled = index > 0; StartPageDown.IsEnabled = index >= 0 && index < startPages.Count - 1; StartPageRemove.IsEnabled = index >= 0;
        AddStartPageButton.IsEnabled = startPages.Count < StartPages.Max;
    }
    private void StartPageSelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) => UpdateStartPageButtons();
    private void StartPageToggled(object sender, RoutedEventArgs e) => SaveStartPages();
    private void MoveStartPage(int delta)
    {
        int index = StartPageList.SelectedIndex, target = index + delta;
        if (index < 0 || target < 0 || target >= startPages.Count) return;
        startPages.Move(index, target); StartPageList.SelectedIndex = target; SaveStartPages();
    }
    private void MoveStartPageUp(object sender, RoutedEventArgs e) => MoveStartPage(-1);
    private void MoveStartPageDown(object sender, RoutedEventArgs e) => MoveStartPage(1);
    private void RemoveStartPage(object sender, RoutedEventArgs e)
    {
        int index = StartPageList.SelectedIndex; if (index < 0) return;
        startPages.RemoveAt(index); StartPageList.SelectedIndex = Math.Min(index, startPages.Count - 1); SaveStartPages();
    }
    private void ResetStartPages(object sender, RoutedEventArgs e)
    {
        startPages.Clear(); foreach (var page in StartPages.Defaults()) startPages.Add(new(page.Url, page.Enabled));
        SaveStartPages();
    }
    private void AddStartPage(object sender, RoutedEventArgs e)
    {
        string url;
        try { url = StartPages.Normalize(NewStartPage.Text); } catch (InvalidOperationException ex) { ProgressText.Text = ex.Message; return; }
        if (startPages.Count >= StartPages.Max) { ProgressText.Text = $"最多 {StartPages.Max} 個網頁。"; return; }
        if (startPages.FirstOrDefault(p => p.Url == url) is { } existing) { existing.Enabled = true; StartPageList.SelectedItem = existing; }
        else { startPages.Add(new(url, true)); StartPageList.SelectedIndex = startPages.Count - 1; }
        NewStartPage.Clear(); SaveStartPages();
    }
    private void NewStartPageKeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { AddStartPage(sender, e); e.Handled = true; } }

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

    private static HashSet<string> Own(Guid? instance) => new(StringComparer.OrdinalIgnoreCase) { instance is { } id ? BrowserInstances.KeyPrefix + id.ToString("N") : "" };
    // Free nodes first, then those shared with a sandbox or the global proxy, then the ones that cannot be chosen.
    private NodeOption[] Nodes(Guid? instance)
    {
        var holders = NodeUse.Holders(state); var own = Own(instance);
        return state.Proxies.Select(p => {
            var use = NodeUse.For(holders, p.Id, "Browser", own);
            return new NodeOption(p.Id, ProxyNodeDisplay.PickerLabelFor(p, state.Probes) + use.Note, use.Usable, use.SharedWith);
        }).OrderBy(o => o.Free ? 0 : o.Usable ? 1 : 2).ToArray();
    }

    private void ArrangeClick(object sender, RoutedEventArgs e)
    {
        var menu = ArrangeButton.ContextMenu;
        InstanceWindows.FillArrangeMenu(menu, () => InstanceWindows.Groups(state, (Selected() is { Length: > 0 } rows ? rows.Select(r => r.Profile) : state.BrowserInstances).Select(p => p.TargetKey)), text => ProgressText.Text = text);
        menu.PlacementTarget = ArrangeButton; menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom; menu.IsOpen = true;
    }
    private void Render()
    {
        var colors = InstanceColors.For(state.SandboxInstances, state.BrowserInstances); var holders = NodeUse.Holders(state);
        var rows = state.BrowserInstances.Select(p => {
            var status = state.BrowserStatuses.FirstOrDefault(s => s.Id == p.Id);
            var node = state.Proxies.FirstOrDefault(n => n.Id == p.ProxyId);
            var probe = state.Probes.FirstOrDefault(r => r.ProxyId == p.ProxyId);
            return new BrowserRow(p, p.Name, BrowserCatalog.ShortName(p.Browser), node is null ? "節點已移除" : ProxyNodeDisplay.PickerLabelFor(node, state.Probes) + NodeUse.For(holders, node.Id, "Browser", Own(p.Id)).Note,
                status?.State ?? "未啟動", probe?.TcpExit ?? "未驗證", status?.Detail ?? "", status?.Running == true, status?.Preparing == true) {
                Color = InstanceColors.Hex(colors[p.Id]), CanLaunch = !busy && status is not { Running: true } and not { Preparing: true }, CanStop = !busy && status?.Running == true };
        }).ToArray();
        // Rebuilding unchanged rows every refresh would drop a click that lands mid-rebuild and reset the pickers below.
        if (preferred.Count > 0 || Instances.ItemsSource is not BrowserRow[] shown || !shown.SequenceEqual(rows)) {
            var selected = Selected().Select(r => r.Profile.Id).ToHashSet(); selected.UnionWith(preferred);
            rendering = true;
            try {
                Instances.ItemsSource = rows;
                foreach (var row in rows.Where(r => selected.Contains(r.Profile.Id))) Instances.SelectedItems.Add(row);
            } finally { rendering = false; }
            if (Instances.SelectedItems.Count > 0) preferred.Clear();
        }
        var nodes = Nodes(null);
        if (NewNode.ItemsSource is not NodeOption[] offered || !offered.SequenceEqual(nodes)) {
            var keep = NewNode.SelectedValue as Guid?;
            NewNode.ItemsSource = nodes;
            NewNode.SelectedItem = nodes.FirstOrDefault(o => o.Usable && o.Id == keep) ?? nodes.FirstOrDefault(o => o.Usable);
        }
        RenderChangeNode();
        EmptyInstances.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        InstancePanel.Visibility = rows.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (NewName.Text.Trim().Length == 0 || state.BrowserInstances.Any(p => p.Name.Equals(NewName.Text.Trim(), StringComparison.OrdinalIgnoreCase)))
            NewName.Text = BrowserInstances.NextName((BrowserChoice.SelectedItem as BrowserInstall)?.Browser ?? "Chrome", state.BrowserInstances.Select(p => p.Name));
        UpdateButtons();
    }
    private BrowserRow[] Selected() => Instances.SelectedItems.OfType<BrowserRow>().ToArray();
    private void RenderChangeNode()
    {
        if (Selected() is not [var row]) { changing = null; ChangeNode.ItemsSource = Array.Empty<NodeOption>(); return; }
        var options = Nodes(row.Profile.Id); var current = (row.Profile.Id, row.Profile.ProxyId);
        // A node picked but not applied yet survives the refresh every few seconds.
        var node = changing == current && ChangeNode.SelectedItem is NodeOption picked && options.Any(o => o.Id == picked.Id && o.Usable) ? picked.Id : row.Profile.ProxyId;
        if (ChangeNode.ItemsSource is not NodeOption[] shown || !shown.SequenceEqual(options)) ChangeNode.ItemsSource = options;
        ChangeNode.SelectedValue = node; changing = current;
    }
    private void UpdateButtons()
    {
        var rows = Selected(); var row = rows.Length == 1 ? rows[0] : null;
        bool nodes = NewNode.Items.OfType<NodeOption>().Any(o => o.Usable);
        AddButton.IsEnabled = !busy && installs.Length > 0 && nodes && state.BrowserInstances.Length < BrowserInstances.MaximumInstances;
        AddButton.ToolTip = installs.Length == 0 ? "找不到可用的瀏覽器" : !nodes ? "沒有可用的節點：請先匯入節點，或解除其他窗口的分配" : state.BrowserInstances.Length >= BrowserInstances.MaximumInstances ? $"最多 {BrowserInstances.MaximumInstances} 個實例" : null;
        LaunchButton.IsEnabled = !busy && rows.Any(r => !r.Preparing);
        LaunchAllButton.IsEnabled = !busy && state.BrowserInstances.Length > 0;
        StopButton.IsEnabled = !busy && rows.Any(r => r.Running);
        ShortcutButton.IsEnabled = !busy && rows.Length > 0;
        RemoveButton.IsEnabled = !busy && rows.Any(r => !r.Running && !r.Preparing);
        RemoveButton.Content = rows.Length > 1 ? $"移除選取（{rows.Count(r => !r.Running && !r.Preparing)} 個）…" : "移除實例…";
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
        if (busy) return; busy = true; Render();
        try { string done = await action(lifetime.Token); if (!lifetime.IsCancellationRequested) ProgressText.Text = done; Changed = true; }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException) { if (!lifetime.IsCancellationRequested) ProgressText.Text = ex.Message; }
        finally { busy = false; if (!lifetime.IsCancellationRequested) { await RefreshState(); Render(); } }
    }
    private Progress<string> Progress() => new(text => { if (!lifetime.IsCancellationRequested) ProgressText.Text = text; });

    private void BrowserChoiceChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (BrowserChoice.SelectedItem is BrowserInstall install)
            NewName.Text = BrowserInstances.NextName(install.Browser, state.BrowserInstances.Select(p => p.Name));
    }
    private void InstanceSelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) { if (rendering) return; RenderChangeNode(); UpdateButtons(); }
    private void InstanceDoubleClick(object sender, MouseButtonEventArgs e) { if (LaunchButton.IsEnabled && Selected().Length == 1) LaunchSelected(sender, e); }

    // The picker cuts long names off, so a shared node is also spelled out below it.
    private void NewNodeChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        string with = (NewNode.SelectedItem as NodeOption)?.SharedWith ?? "";
        SharedNote.Text = with.Length > 0 ? $"這個節點和{with}共用：兩邊會是同一個 IP。" : "";
        SharedNote.Visibility = with.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
    private void NewNameKeyDown(object sender, KeyEventArgs e) { if (e.Key != Key.Enter) return; e.Handled = true; if (AddButton.IsEnabled) AddInstance(sender, e); }
    private async void AddInstance(object sender, RoutedEventArgs e)
    {
        if (BrowserChoice.SelectedItem is not BrowserInstall install || NewNode.SelectedValue is not Guid node) { ProgressText.Text = "請選擇瀏覽器與節點。"; return; }
        string name = NewName.Text.Trim();
        await Work(async ct => {
            var profile = await backend.SaveBrowser(new(null, name, install.Browser, node), ct);
            preferred.Clear(); preferred.Add(profile.Id);
            return $"已新增「{profile.Name}」。按「啟動」開始使用；第一次啟動會建立專用資料夾。";
        });
    }
    private async void LaunchRow(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.DataContext is BrowserRow row) await Launch([row]); }
    private async void StopRow(object sender, RoutedEventArgs e) { if ((sender as FrameworkElement)?.DataContext is BrowserRow row) await Stop([row]); }
    private async void LaunchSelected(object sender, RoutedEventArgs e) => await Launch(Selected());
    private async Task Launch(BrowserRow[] chosen)
    {
        var rows = chosen.Where(r => !r.Preparing).ToArray();
        if (rows.Length == 0) return;
        await Work(async ct => {
            var failures = new List<string>(); int started = 0; string note = "";
            foreach (var row in rows)
                try { note = await backend.LaunchBrowser(row.Profile.Id, Progress(), ct); started++; }
                catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException) { failures.Add($"{row.Name}：{ex.Message}"); }
            string done = rows.Length == 1 && started == 1 ? $"已啟動「{rows[0].Name}」。{note}" : $"已啟動 {started} 個實例。";
            return failures.Count == 0 ? done : done + "未完成：\n" + string.Join("\n", failures);
        });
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
    private async void StopSelected(object sender, RoutedEventArgs e) => await Stop(Selected());
    private async Task Stop(BrowserRow[] chosen)
    {
        var rows = chosen.Where(r => r.Running).ToArray();
        if (rows.Length == 0) return;
        string names = string.Join("、", rows.Take(6).Select(r => "「" + r.Name + "」")) + (rows.Length > 6 ? $" 等 {rows.Length} 個" : "");
        if (MessageBox.Show(this, $"關閉{names}的所有視窗？未儲存的網頁內容可能遺失。", "關閉瀏覽器實例", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await Work(async ct => { foreach (var row in rows) await backend.StopBrowser(row.Profile.Id, ct); return rows.Length == 1 ? $"已關閉「{rows[0].Name}」。" : $"已關閉 {rows.Length} 個實例。"; });
    }
    private void CreateShortcut(object sender, RoutedEventArgs e)
    {
        var rows = Selected();
        if (rows.Length == 0) return;
        var made = new List<string>(); var failures = new List<string>();
        foreach (var row in rows)
            try { Backend.CreateBrowserShortcut(row.Profile); made.Add(row.Name); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { failures.Add($"{row.Name}：{ex.Message}"); }
        ProgressText.Text = (made.Count > 0 ? $"已在桌面建立 {made.Count} 個捷徑：{string.Join("、", made)}。" : "") + (failures.Count > 0 ? "\n無法建立：" + string.Join("；", failures) : "");
    }
    private async void RemoveSelected(object sender, RoutedEventArgs e)
    {
        var rows = Selected().Where(r => !r.Running && !r.Preparing).ToArray();
        int skipped = Selected().Length - rows.Length;
        if (rows.Length == 0) return;
        string names = string.Join("、", rows.Take(6).Select(r => "「" + r.Name + "」")) + (rows.Length > 6 ? $" 等 {rows.Length} 個" : "");
        var answer = MessageBox.Show(this, $"移除{names}？" + (skipped > 0 ? $"（{skipped} 個執行中的實例會略過）" : "") + "\n\n按「是」：一併刪除這些實例的登入資料、Cookie 與擴充功能。\n按「否」：只移除實例，保留這些資料在本機。\n\n移除後這些節點即可分配給其他窗口。",
            "移除瀏覽器實例", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
        if (answer == MessageBoxResult.Cancel) return;
        bool deleteData = answer == MessageBoxResult.Yes;
        await Work(async ct => {
            var failures = new List<string>(); int removed = 0;
            foreach (var row in rows)
                try { ProgressText.Text = $"正在移除「{row.Name}」…"; await backend.RemoveBrowser(row.Profile.Id, deleteData, ct); removed++; }
                catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException) { failures.Add($"{row.Name}：{ex.Message}"); }
            string done = $"已移除 {removed} 個實例" + (deleteData ? "及其登入資料。" : "；登入資料保留在本機。");
            return failures.Count == 0 ? done : done + "\n未完成：\n" + string.Join("\n", failures);
        });
    }
    private async void ApplyNode(object sender, RoutedEventArgs e)
    {
        if (Selected() is not [var row] || ChangeNode.SelectedValue is not Guid node) return;
        if (node == row.Profile.ProxyId) { ProgressText.Text = "節點沒有變更。"; return; }
        await Work(async ct => {
            await backend.SaveBrowser(new(row.Profile.Id, row.Profile.Name, row.Profile.Browser, node), ct);
            return row.Running ? $"「{row.Name}」已改用新節點；已開啟的網頁請重新整理。" : $"「{row.Name}」的節點已更新。";
        });
    }
    private void CloseWindow(object sender, RoutedEventArgs e) => Close();
}
