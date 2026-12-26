using System;
using System.IO;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using WindowSocks.Core;

namespace WindowSocks.Desktop;

public partial class SandboxWindow : Window
{
    private readonly Backend backend;
    private Snapshot state;
    private bool busy, refreshing;
    private bool ready, compatibilityChoiceMade, applyingSource;
    private CancellationTokenSource? sourceInspection;
    private string completionText = "操作完成。", cancelledText = "";
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource? operation;
    // Starts clicked while another instance is launching run next, in click order.
    private readonly List<Guid> queuedStarts = new();
    private bool launching;
    private Guid? launchingId;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(3) };
    public sealed record LineOption(Guid Id, string Label, bool Usable = true, bool Free = true) { public override string ToString() => Label; }
    // "跟隨全局代理" is the empty id: no node of its own, so the instance follows the global proxy.
    public const string FollowGlobalLabel = "跟隨全局代理（不指定節點）";
    public sealed class LineAssignment(string name, Guid proxyId, LineOption[] options, Guid? instanceId = null) : INotifyPropertyChanged
    {
        public string Name { get; } = name;
        public Guid? InstanceId { get; } = instanceId;
        private Guid proxy = proxyId;
        public Guid ProxyId { get => proxy; set { if (proxy == value) return; proxy = value; PropertyChanged?.Invoke(this, new(nameof(ProxyId))); } }
        public LineOption[] Options { get; } = options;
        public bool UseLocalNetwork => ProxyId == Guid.Empty;
        private string problem = "";
        public string Problem { get => problem; set { if (problem == value) return; problem = value; PropertyChanged?.Invoke(this, new(nameof(Problem))); } }
        public SandboxNetworkChoice Choice => new(ProxyId, UseLocalNetwork);
        // A running instance keeps its network; the service refuses a change until it is stopped.
        private bool running;
        public bool Running { get => running; set { if (running == value) return; running = value; PropertyChanged?.Invoke(this, new(nameof(Running))); PropertyChanged?.Invoke(this, new(nameof(Editable))); PropertyChanged?.Invoke(this, new(nameof(Note))); } }
        public bool Editable => !running;
        public string Note => running ? "執行中：先停止才能換節點" : "";
        public event PropertyChangedEventHandler? PropertyChanged;
    }
    private readonly ObservableCollection<LineAssignment> assignments = new();
    private string assignmentSource = "";
    public sealed record InstanceRow(SandboxInstanceProfile Profile, string Line, string State, int Members, string Detail)
    {
        public string? Color { get; init; }
        public bool Running => Members > 0;
        public string StateTip => string.IsNullOrWhiteSpace(Detail) ? State : State + "\n" + Detail;
        public bool CanStart { get; init; }
        public bool CanStop { get; init; }
    }
    public SandboxWindow(Backend backend, Snapshot state, string initialPath = "")
    {
        this.backend = backend; this.state = state; InitializeComponent();
        WindowFit.Attach(this); HighContrastFallback.Text(IntervalError);
        LaunchInterval.Text = UiPreferences.Current.SandboxLaunchIntervalSeconds.ToString();
        LineAssignments.ItemsSource = assignments;
        SourcePath.Text = Path.IsPathFullyQualified(initialPath) ? initialPath : state.SandboxInstances.FirstOrDefault()?.SourceLauncherPath ?? "";
        var pair = CurrentProfiles(); LoadAssignments();
        SimulateAdmin.IsChecked = pair.Any(p => p.SimulateAdmin);
        YongCompatibility.IsChecked = pair.Any(p => p.IsolateDeviceIdentity == true);
        Render(); timer.Tick += async (_, _) => { if (!busy) await RefreshState(); }; timer.Start();
        ready = true;
        Loaded += async (_, _) => {
            // Returning users come here to start or stop instances; setup stays one scroll up.
            if (CurrentProfiles().Length > 0) InstancesCard.BringIntoView();
            await CheckEnvironmentState(); await RefreshState(); await InspectSource(); await InspectGameUpdates();
        };
        Closing += (_, e) => {
            string? lost = busy ? "還有工作在進行，關閉視窗會取消它；已完成的副本與已啟動的實例會保留。"
                : NetworkChanges().Length is > 0 and var count ? $"有 {count} 個實例換了節點但還沒保存，關閉會放棄這些變更。" : null;
            if (lost is not null && MessageBox.Show(this, lost + "\n\n確定關閉？", "沙盒多開", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) e.Cancel = true;
        };
        Closed += (_, _) => { lifetime.Cancel(); sourceInspection?.Cancel(); gameInspection?.Cancel(); operation?.Cancel(); timer.Stop(); };
    }
    private SandboxInstanceProfile[] CurrentProfiles() => state.SandboxInstances.Where(p => p.SourceLauncherPath.Equals(ProgramRuleInput.Normalize(SourcePath.Text), StringComparison.OrdinalIgnoreCase)).OrderBy(p => p.Name, StringComparer.Ordinal).ThenBy(p => p.Id).ToArray();
    private LineOption[] Lines()
    {
        var holders = NodeUse.Holders(state); var mine = Mine();
        return [new(Guid.Empty, FollowGlobalLabel), .. state.Proxies.Select(p => {
            var use = NodeUse.For(holders, p.Id, "Sandbox", mine);
            return new LineOption(p.Id, ProxyNodeDisplay.PickerLabelFor(p, state.Probes) + use.Note, use.Usable, use.Usable && use.SharedWith.Length == 0);
        })];
    }
    private static string NodeLabel(ProxyProfile p) => string.IsNullOrWhiteSpace(p.Name) || p.Name.Trim() == p.Endpoint ? p.Endpoint : p.Name + " · " + p.Endpoint;
    // This game's instances: they are edited here, so they are compared with each other row by row instead.
    private HashSet<string> Mine() => CurrentProfiles().Select(p => p.TargetKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
    // Problems shown under each row and checked before saving; null when every row is usable.
    private string? Validate()
    {
        var holders = NodeUse.Holders(state); var mine = Mine(); string? first = null;
        foreach (var row in assignments) {
            string problem = "";
            if (row.ProxyId != Guid.Empty && !state.Proxies.Any(p => p.Id == row.ProxyId)) problem = "這個節點已被刪除，請重新選擇。";
            else if (row.ProxyId != Guid.Empty && NodeUse.For(holders, row.ProxyId, "Sandbox", mine) is { Usable: false } use) problem = $"這個節點已被{use.BlockedBy}使用；請改選其他節點，或選「跟隨全局代理」。";
            else if (row.ProxyId != Guid.Empty && assignments.Any(other => other != row && other.ProxyId == row.ProxyId))
                problem = "和" + string.Join("、", assignments.Where(other => other != row && other.ProxyId == row.ProxyId).Select(other => other.Name)) + "選了同一個節點；每個實例要用不同節點。";
            row.Problem = problem;
            if (problem.Length > 0) first ??= row.Name + "：" + problem;
        }
        return first;
    }
    // Browser instances have their own ten places.
    private int SlotCount() => state.Bindings.Where(b => b.Kind != "Browser").Select(b => b.TargetKey).Concat(state.SandboxInstances.Select(p => p.TargetKey)).Distinct(StringComparer.OrdinalIgnoreCase).Count() + Math.Max(0, assignments.Count - CurrentProfiles().Length);
    private void UpdateAssignmentButtons()
    {
        InstanceCountText.Text = $"此遊戲 {assignments.Count} 個 · 已用名額 {SlotCount()}/10";
        AddInstanceButton.IsEnabled = !busy && assignments.Count < SandboxPreparation.MaximumInstances && SlotCount() < SandboxPreparation.MaximumInstances;
        RemoveDraftButton.IsEnabled = !busy && assignments.Count > Math.Max(1, CurrentProfiles().Length);
    }
    private void AppendAssignment()
    {
        var lines = Lines();
        var used = assignments.Select(p => p.ProxyId).ToHashSet();
        Guid proxy = lines.FirstOrDefault(p => p.Id != Guid.Empty && p.Free && !used.Contains(p.Id))?.Id ?? Guid.Empty;
        string source = Path.IsPathFullyQualified(assignmentSource) ? assignmentSource : @"C:\遊戲\Launcher.exe";
        var row = new LineAssignment(SandboxPreparation.NextName(source, assignments.Select(p => p.Name)), proxy, lines);
        row.PropertyChanged += AssignmentChanged; assignments.Add(row);
        UpdateAssignmentButtons(); Validate();
    }
    private void LoadAssignments()
    {
        assignmentSource = ProgramRuleInput.Normalize(SourcePath.Text);
        assignments.Clear(); var lines = Lines();
        foreach (var profile in CurrentProfiles()) {
            var row = new LineAssignment(profile.Name, profile.UseLocalNetwork ? Guid.Empty : profile.ProxyId, lines, profile.Id);
            row.PropertyChanged += AssignmentChanged; assignments.Add(row);
        }
        if (assignments.Count == 0) { AppendAssignment(); if (SlotCount() < SandboxPreparation.MaximumInstances) AppendAssignment(); }
        LockRunningRows(); UpdateAssignmentButtons(); Validate();
    }
    private void AssignmentChanged(object? sender, PropertyChangedEventArgs e) { if (e.PropertyName == nameof(LineAssignment.ProxyId)) Validate(); }
    private void LockRunningRows()
    {
        var saved = CurrentProfiles();
        foreach (var row in assignments) {
            bool running = row.InstanceId is { } id && state.SandboxStatuses.Any(s => s.Id == id && s.Processes.Length > 0);
            if (running && saved.FirstOrDefault(p => p.Id == row.InstanceId) is { } profile) row.ProxyId = profile.UseLocalNetwork ? Guid.Empty : profile.ProxyId;
            row.Running = running;
        }
    }
    private void ShowStatus(string text, bool error = false)
    {
        ProgressText.Text = text; StatusBar.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        StatusBar.Background = error ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0xF0, 0xEF)) : (System.Windows.Media.Brush)FindResource("SoftBlue");
        ProgressText.Foreground = error ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xC7, 0x53, 0x53)) : (System.Windows.Media.Brush)FindResource("Ink");
    }
    private void AddInstance(object sender, RoutedEventArgs e)
    {
        if (!busy && AddInstanceButton.IsEnabled) AppendAssignment();
    }
    private void RemoveDraft(object sender, RoutedEventArgs e)
    {
        if (!busy && RemoveDraftButton.IsEnabled) { assignments.RemoveAt(assignments.Count - 1); UpdateAssignmentButtons(); }
    }
    private void ArrangeClick(object sender, RoutedEventArgs e)
    {
        var menu = ArrangeButton.ContextMenu;
        InstanceWindows.FillArrangeMenu(menu, () => InstanceWindows.Groups(state, CurrentProfiles().Select(p => p.TargetKey)), text => ShowStatus(text));
        menu.PlacementTarget = ArrangeButton; menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom; menu.IsOpen = true;
    }
    private void Render()
    {
        Guid? selected = (Instances.SelectedItem as InstanceRow)?.Profile.Id;
        var colors = InstanceColors.For(state.SandboxInstances, state.BrowserInstances);
        var rows = CurrentProfiles().Select(p => {
            var status = state.SandboxStatuses.FirstOrDefault(s => s.Id == p.Id); var line = state.Proxies.FirstOrDefault(n => n.Id == p.ProxyId);
            string exit = status?.Network?.TcpExit ?? "待沙盒內驗證";
            int members = status?.Processes.Length ?? 0;
            string mode = !p.UseLocalNetwork ? $"{(line is null ? "節點已刪除" : NodeLabel(line))} · {exit}" : state.GlobalProxy.Enabled ? "跟隨全局代理 · 目前走全局節點" : "跟隨全局代理 · 全局未開，使用本機網路";
            bool queued = queuedStarts.Contains(p.Id), starting = launchingId == p.Id && members == 0;
            return new InstanceRow(p, mode, starting ? "啟動中…" : queued ? "排隊等候啟動" : status?.State ?? "未啟動", members,
                status?.Detail + (status?.Network is { } network ? $"\n沙盒 TCP：{network.TcpExit} · UDP：{network.UdpExit} · 直接 DNS：{(network.DirectDns ? "通過" : "未通過")}" : "")) {
                Color = InstanceColors.Hex(colors[p.Id]), CanStart = (!busy || launching) && members == 0 && !queued && !starting, CanStop = !busy && members > 0 };
        }).ToArray();
        // Rebuilding unchanged rows every refresh would drop a click that lands mid-rebuild and reset keyboard focus.
        if (Instances.ItemsSource is not InstanceRow[] shown || !shown.SequenceEqual(rows)) { Instances.ItemsSource = rows; Instances.SelectedItem = rows.FirstOrDefault(r => r.Profile.Id == selected); }
        EmptyInstances.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Instances.Visibility = rows.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        StartAllButton.IsEnabled = !busy && rows.Length > 0;
        UpdateAssignmentButtons(); RenderGameUpdates();
    }
    private async Task RefreshState()
    {
        if (refreshing || lifetime.IsCancellationRequested) return; refreshing = true;
        try {
            var fresh = await backend.SandboxSnapshot(lifetime.Token);
            if (lifetime.IsCancellationRequested) return;
            state = fresh;
            var lines = Lines();
            if (assignments.Any(row => !row.Options.SequenceEqual(lines))) {
                var choices = assignments.Select(row => new LineAssignment(row.Name, row.ProxyId, lines, row.InstanceId)).ToArray();
                assignments.Clear(); foreach (var row in choices) { row.PropertyChanged += AssignmentChanged; assignments.Add(row); }
                Validate();
            }
            LockRunningRows();
            Render();
        }
        // A restarting service answers late; that is not a fault the user has to act on.
        catch (Exception ex) when (ex is TimeoutException or IOException && !lifetime.IsCancellationRequested) { ShowStatus("背景服務暫時沒有回應（可能正在重新啟動），稍後會自動重新整理。"); }
        catch (Exception ex) { if (!lifetime.IsCancellationRequested) ShowStatus(ex.Message, true); }
        finally { refreshing = false; }
    }
    // After the game's own updater has run in the original, the copies are still the old version and can be refused by the server.
    private Dictionary<Guid, SandboxGameUpdate> gameUpdates = [];
    private CancellationTokenSource? gameInspection;
    private async Task InspectGameUpdates()
    {
        gameInspection?.Cancel(); using var check = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token); gameInspection = check;
        try {
            var found = new Dictionary<Guid, SandboxGameUpdate>();
            foreach (var profile in CurrentProfiles()) {
                // An original that cannot be read (moved, removed, in use) is nothing to act on here.
                try { if (await backend.SandboxGameUpdate(profile, check.Token) is { NewVersion: true } update) found[profile.Id] = update; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { }
            }
            if (check.IsCancellationRequested) return;
            gameUpdates = found; RenderGameUpdates();
        } catch (OperationCanceledException) { }
        finally { if (ReferenceEquals(gameInspection, check)) gameInspection = null; }
    }
    private bool Stopped(Guid id) => !state.SandboxStatuses.Any(s => s.Id == id && s.Processes.Length > 0);
    private void RenderGameUpdates()
    {
        var behind = CurrentProfiles().Where(p => gameUpdates.ContainsKey(p.Id)).ToArray(); var running = behind.Where(p => !Stopped(p.Id)).ToArray();
        string text = behind.Length == 0 ? "" : "原版遊戲比副本新：" + string.Join("、", behind.Select(p => $"{p.Name}（{gameUpdates[p.Id].Files.Length} 個檔案，{gameUpdates[p.Id].Size}）")) +
            "。副本版本太舊時，遊戲可能連不上或登不進去。" + (running.Length > 0 ? "要先停止 " + string.Join("、", running.Select(p => p.Name)) + " 才能同步。" : "");
        if (GameUpdateText.Text != text) GameUpdateText.Text = text;
        GameUpdateBar.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        GameUpdateButton.IsEnabled = !busy && behind.Length > running.Length;
    }
    private async void UpdateGameClick(object sender, RoutedEventArgs e) => await Work(async ct => {
        var ready = CurrentProfiles().Where(p => gameUpdates.ContainsKey(p.Id) && Stopped(p.Id)).ToArray(); if (ready.Length == 0) return;
        var progress = new Progress<string>(text => { if (!lifetime.IsCancellationRequested) ShowStatus(text); }); var done = new List<string>(); var kept = new List<string>();
        cancelledText = "同步已取消，還沒完成的副本請先不要啟動；再按一次「同步到副本」會接著補完。"; ShowStatus("正在比對檔案…");
        foreach (var profile in ready) {
            SandboxGameUpdate update;
            try { update = await backend.UpdateSandboxGame(profile, progress, ct); }
            catch (IOException ex) { throw new IOException($"{profile.Name} 還沒同步完，請先不要啟動。請關閉原版遊戲後再按一次「同步到副本」。{ex.Message}", ex); }
            gameUpdates.Remove(profile.Id); done.Add($"{profile.Name}：已同步 {update.Files.Length} 個檔案");
            if (update.Kept.Length > 0) kept.Add($"{profile.Name} 在沙盒內有自己的 {string.Join("、", update.Kept.Take(3))}{(update.Kept.Length > 3 ? $" 等 {update.Kept.Length} 個檔案" : "")}，啟動時仍會用那個版本。");
        }
        completionText = string.Join("\n", done.Concat(kept));
    });
    private async Task Work(Func<CancellationToken, Task> action)
    {
        if (busy) return; busy = true; operation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        completionText = "操作完成。"; cancelledText = "已取消未完成的工作；已完成的副本與先前啟動的實例保留。"; sourceInspection?.Cancel(); gameInspection?.Cancel();
        PrepareButton.IsEnabled = StartAllButton.IsEnabled = false; Render();
        InstallSandboxButton.IsEnabled = false;
        SourcePath.IsEnabled = LineAssignments.IsEnabled = SimulateAdmin.IsEnabled = YongCompatibility.IsEnabled = LaunchInterval.IsEnabled = false;
        UpdateAssignmentButtons();
        CancelWork.IsEnabled = true;
        try { await Dispatcher.Yield(DispatcherPriority.Background); await action(operation.Token); if (!lifetime.IsCancellationRequested) ShowStatus(completionText); }
        catch (OperationCanceledException) { if (!lifetime.IsCancellationRequested) ShowStatus(cancelledText); }
        catch (Exception ex) { if (!lifetime.IsCancellationRequested) ShowStatus(ex.Message, true); }
        finally { operation.Dispose(); operation = null; busy = false; if (!lifetime.IsCancellationRequested) {
            PrepareButton.IsEnabled = true; CancelWork.IsEnabled = false;
            SourcePath.IsEnabled = LineAssignments.IsEnabled = SimulateAdmin.IsEnabled = YongCompatibility.IsEnabled = LaunchInterval.IsEnabled = true;
            await RefreshState(); _ = InspectGameUpdates();
            await CheckEnvironmentState();
        } }
    }
    private async void Prepare(object sender, RoutedEventArgs e) => await Work(async ct => {
        string input = SourcePath.Text;
        string source = await Task.Run(() => SandboxCompatibility.PreferLauncher(ProgramFileImport.Resolve([input])), ct); SourcePath.Text = source;
        // A shortcut/client path can resolve to another game; never carry the previous game's rows across.
        if (!source.Equals(assignmentSource, StringComparison.OrdinalIgnoreCase)) LoadAssignments();
        if (Validate() is { } problem) throw new InvalidOperationException(problem);
        var existing = CurrentProfiles();
        if (existing.Length == 0 && SandboxCompatibility.OwnBrowser(source) is { } browser) throw new InvalidOperationException(BrowserHint(browser));
        bool compatibilityNow = YongCompatibility.IsChecked == true, adminNow = compatibilityNow || SimulateAdmin.IsChecked == true;
        if (existing.Length > 0 && assignments.Count == existing.Length && assignments.All(row => row.InstanceId.HasValue) &&
            existing.All(p => p.SimulateAdmin == adminNow && (p.IsolateDeviceIdentity == true) == compatibilityNow)) {
            var changes = NetworkChanges();
            if (changes.Length == 0) { completionText = "設定沒有變更；可以在下方「實例」按「啟動」。"; return; }
            await backend.SaveSandboxNetworks(changes, new Progress<string>(text => ShowStatus(text)), ct);
            await RefreshState(); LoadAssignments();
            completionText = $"已保存 {changes.Length} 個實例的網路；啟動後使用新設定。"; return;
        }
        var selectedLines = assignments.Select(row => row.Choice).ToArray();
        var pair = await backend.ResumeSandboxNetworkPreparation(source, selectedLines, existing, ct);
        if (!compatibilityChoiceMade && existing.All(p => p.IsolateDeviceIdentity is null) && await backend.DetectYongOrigin(source, ct)) {
            applyingSource = true; YongCompatibility.IsChecked = true; applyingSource = false;
        }
        var progress = new Progress<string>(text => { if (!lifetime.IsCancellationRequested) ShowStatus(text); });
        bool compatibility = YongCompatibility.IsChecked == true, admin = compatibility || SimulateAdmin.IsChecked == true;
        await EnsureEnvironment(ct);
        ShowStatus("正在檢查節點與環境…");
        await backend.PrepareSandboxes(pair.Select(p => p with { SimulateAdmin = admin, IsolateDeviceIdentity = compatibility }).ToArray(), progress, ct);
        await RefreshState(); LoadAssignments();
        completionText = $"{pair.Length} 個實例已準備好。請在下方「實例」清單按「啟動」，或按「依序啟動全部」。";
    });
    private static string BrowserHint(string browser) => $"{browser} 請改用「瀏覽器多開」：放進沙盒後，平常用的 {browser} 也會被擋住連線。";
    private SandboxInstanceProfile[] NetworkChanges()
    {
        var saved = CurrentProfiles();
        return assignments.Where(row => row.InstanceId.HasValue).Select(row => {
                var p = saved.FirstOrDefault(old => old.Id == row.InstanceId);
                return p is null ? null : p with { UseLocalNetwork = row.UseLocalNetwork, ProxyId = row.Choice.ProxyId };
            })
            .OfType<SandboxInstanceProfile>().Where(p => saved.Any(old => old.Id == p.Id && (old.UseLocalNetwork != p.UseLocalNetwork || old.ProxyId != p.ProxyId))).ToArray();
    }
    private async Task LaunchProfiles(SandboxInstanceProfile[] profiles, CancellationToken ct) {
        if (ReadInterval() is not { } seconds) throw new InvalidOperationException("批量啟動間隔請輸入 1–300 秒。");
        var progress = new Progress<string>(text => { if (!lifetime.IsCancellationRequested) ShowStatus(text); });
        var outcomes = await backend.StartSandboxes(profiles.Select(p => p.Id).ToArray(), seconds, progress, ct);
        completionText = string.Join("\n", outcomes.Select(r => profiles.Single(p => p.Id == r.Id).Name + "：" + r.Detail)) + "\n遊戲帳密請在遊戲窗口操作。";
    }
    private async void StartRow(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not InstanceRow row) return;
        Instances.SelectedItem = row;
        if (busy) {
            if (!launching) { ShowStatus("請等目前的工作完成後再啟動。"); return; }
            if (!queuedStarts.Contains(row.Profile.Id)) queuedStarts.Add(row.Profile.Id);
            ShowStatus($"已排入啟動：{row.Profile.Name}。前一個實例開好後會接著啟動。"); Render(); return;
        }
        queuedStarts.Add(row.Profile.Id);
        while (queuedStarts.Count > 0 && !lifetime.IsCancellationRequested) {
            Guid id = queuedStarts[0]; queuedStarts.RemoveAt(0);
            if (CurrentProfiles().FirstOrDefault(p => p.Id == id) is not { } profile) continue;
            launching = true; launchingId = profile.Id;
            // Cleared before Work's closing refresh so the row does not keep showing "啟動中…".
            try { await Work(async ct => { try { await LaunchProfiles([profile], ct); } finally { launchingId = null; } }); } finally { launching = false; launchingId = null; }
        }
    }
    private async void StartAll(object sender, RoutedEventArgs e) => await Work(ct => LaunchProfiles(CurrentProfiles(), ct));
    private async void StopRow(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not InstanceRow row) return;
        if (MessageBox.Show(this, $"將結束「{row.Profile.Name}」內所有遊戲程序，未存檔進度會遺失。確定停止？", "停止實例",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await Work(_ => backend.StopSandbox(row.Profile.Id));
    }
    // The interval is shared by every batch launch (this window, the rules toolbar, right-click) and remembered.
    private int? ReadInterval()
    {
        if (!int.TryParse(LaunchInterval.Text.Trim(), out int seconds) || seconds < UiPreferences.MinLaunchInterval || seconds > UiPreferences.MaxLaunchInterval) {
            IntervalError.Text = "批量啟動間隔請輸入 1–300 秒。"; IntervalError.Visibility = Visibility.Visible; return null;
        }
        IntervalError.Visibility = Visibility.Collapsed;
        if (UiPreferences.Current.SandboxLaunchIntervalSeconds != seconds) { UiPreferences.Current.SandboxLaunchIntervalSeconds = seconds; UiPreferences.Current.Save(); }
        return seconds;
    }
    private void IntervalLostFocus(object sender, RoutedEventArgs e) => ReadInterval();
    private void IntervalKeyDown(object sender, System.Windows.Input.KeyEventArgs e) { if (e.Key == System.Windows.Input.Key.Enter) { ReadInterval(); e.Handled = true; } }
    private async void RefreshClick(object sender, RoutedEventArgs e) { await RefreshState(); if (!busy) await InspectGameUpdates(); }
    private async void ManageStorage(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        var before = CurrentProfiles().Select(p => p.Id).ToArray();
        var dialog = new SandboxStorageWindow(backend, (Instances.SelectedItem as InstanceRow)?.Profile.Id) { Owner = this };
        dialog.ShowDialog(); await RefreshState();
        if (!before.SequenceEqual(CurrentProfiles().Select(p => p.Id))) LoadAssignments();
    }
    private void CancelPreparation(object sender, RoutedEventArgs e) { queuedStarts.Clear(); operation?.Cancel(); }
    private void CloseWindow(object sender, RoutedEventArgs e) => Close();
    private async void Browse(object sender, RoutedEventArgs e) {
        if (busy) return; var dialog = new OpenFileDialog { Filter = "遊戲或捷徑|*.exe;*.bin;*.lnk", DereferenceLinks = false };
        if (dialog.ShowDialog(this) == true) await ImportFile([dialog.FileName]);
    }
    private async Task ImportFile(string[] paths) { try { string path = await Task.Run(() => SandboxCompatibility.PreferLauncher(ProgramFileImport.Resolve(paths)), lifetime.Token); if (!lifetime.IsCancellationRequested) SourcePath.Text = path; } catch (Exception ex) { if (!lifetime.IsCancellationRequested) ShowStatus(ex.Message, true); } }
    private async void SourceChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) { if (ready && !busy) { compatibilityChoiceMade = false; LoadAssignments(); Render(); await InspectSource(); await InspectGameUpdates(); } }
    private async Task InspectSource() {
        sourceInspection?.Cancel();
        using var check = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token); sourceInspection = check;
        string path = ProgramRuleInput.Normalize(SourcePath.Text);
        try {
            await Task.Delay(250, check.Token);
            bool yong = await backend.DetectYongOrigin(path, check.Token);
            if (check.IsCancellationRequested || busy) return;
            var pair = CurrentProfiles();
            if (!compatibilityChoiceMade) {
                applyingSource = true;
                YongCompatibility.IsChecked = pair.Any(p => p.IsolateDeviceIdentity == true) || yong && pair.All(p => p.IsolateDeviceIdentity is null);
                SimulateAdmin.IsChecked = YongCompatibility.IsChecked == true || pair.Any(p => p.SimulateAdmin);
                applyingSource = false;
            }
            CompatibilityHint.Text = pair.Length == 0 && SandboxCompatibility.OwnBrowser(path) is { } browser ? BrowserHint(browser) : yong ? "已辨識 YongOrigin：建議套用相容設定，請使用原始 Launcher.exe。" : "一般遊戲可保留預設；YongOrigin 請選原始 Launcher.exe 並套用相容設定。";
            Render();
        } catch (OperationCanceledException) { }
        catch (Exception ex) { if (!lifetime.IsCancellationRequested) CompatibilityHint.Text = "遊戲辨識未完成：" + ex.Message; }
        finally { if (ReferenceEquals(sourceInspection, check)) sourceInspection = null; }
    }
    private void CompatibilityChanged(object sender, RoutedEventArgs e) {
        if (ready && !applyingSource) compatibilityChoiceMade = true;
        if (SimulateAdmin is not null && YongCompatibility.IsChecked == true) SimulateAdmin.IsChecked = true;
    }
    private async Task CheckEnvironmentState() {
        try { var environment = await backend.SandboxEnvironment(lifetime.Token); if (!lifetime.IsCancellationRequested) { EnvironmentText.Text = environment.Detail; InstallSandboxButton.IsEnabled = !busy && environment.CanInstall; } }
        catch (Exception ex) { if (!lifetime.IsCancellationRequested) EnvironmentText.Text = "環境檢查未完成：" + ex.Message; }
    }
    private Task EnsureEnvironment(CancellationToken ct) => backend.EnsureSandboxInstalled(new Progress<UpdateProgress>(p => {
        if (!lifetime.IsCancellationRequested) { ShowStatus(p.Message); CancelWork.IsEnabled = p.CanCancel; }
    }), ct);
    private async void InstallEnvironment(object sender, RoutedEventArgs e) => await Work(async ct => {
        await EnsureEnvironment(ct); completionText = "Sandboxie 已安裝。接著完成 ② 遊戲登入器與 ③ 網路，再按「準備環境並保存」。";
    });
    private async void CheckEnvironment(object sender, RoutedEventArgs e) => await CheckEnvironmentState();
    private void OpenSandboxDownload(object sender, RoutedEventArgs e) {
        try { Process.Start(new ProcessStartInfo(SandboxieInstaller.OfficialPage) { UseShellExecute = true }); }
        catch (Exception ex) { ShowStatus("無法開啟官方安裝頁：" + ex.Message, true); }
    }
    private void DragOverFile(object sender, DragEventArgs e) { if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return; e.Handled = true; e.Effects = !busy && ProgramFileImport.CanImport(e.Data.GetData(DataFormats.FileDrop) as string[]) ? DragDropEffects.Copy : DragDropEffects.None; }
    private async void DropFile(object sender, DragEventArgs e) { if (busy || e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return; e.Handled = true; await ImportFile(paths); }
}
