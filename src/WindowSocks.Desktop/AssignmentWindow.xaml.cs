using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using WindowSocks.Core;

namespace WindowSocks.Desktop;

public partial class AssignmentWindow : Window
{
    private readonly ProxyProfile[] proxies;
    private readonly ProbeResult[] probes;
    private Choice[] choices;
    private readonly CancellationTokenSource lifetime = new();
    private readonly bool online;
    private bool ready;
    public BatchBindRequest? Request { get; private set; }
    public bool EnableImmediately => EnableAfter.IsChecked == true;
    public AssignmentWindow(ProxyProfile[] proxies, TargetInstance[] candidates, bool online, bool selectAll = false, int perProxy = 1, ProbeResult[]? probes = null,
        Func<CancellationToken, Task<TargetInstance[]>>? loadCandidates = null)
    {
        this.proxies = proxies; this.probes = probes ?? []; this.online = online; choices = candidates.DistinctBy(t => t.Key).Select(t => new Choice(t)).ToArray();
        InitializeComponent(); Candidates.ItemsSource = choices;
        WindowFit.Attach(this);
        Limit.Text = perProxy.ToString();
        if (selectAll) foreach (var c in choices) c.Selected = true;
        foreach (var c in choices) c.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(Choice.Selected)) Update(); };
        ProxySummary.Text = $"代理池 · {proxies.Length} 個節點，依序分配至勾選的窗口。";
        EnableAfter.IsEnabled = online; EnableAfter.IsChecked = online;
        ModeHint.Text = online ? "共用節點會使用相同出口；既有連線需重新連線。" : "離線模式：僅儲存分配，尚未啟用代理。";
        ModeHint.ToolTip = online ? "其他獨占綁定不會自動改成共用；同一程序的多個窗口只算一個，重開程序後須重新選取。" : "不會攔截或封鎖流量。安裝服務後到設定頁移交，再啟用。";
        ready = true; Update();
        Closed += (_, _) => lifetime.Cancel();
        if (loadCandidates is not null) Loaded += async (_, _) => {
            string hint = ModeHint.Text; ModeHint.Text = "正在背景載入其他程序，可先選取目前列表…";
            try {
                var loaded = await Task.Run(() => loadCandidates(lifetime.Token), lifetime.Token);
                if (lifetime.IsCancellationRequested) return;
                var added = loaded.Where(t => !choices.Any(c => c.Target.Key == t.Key)).DistinctBy(t => t.Key).Select(t => new Choice(t)).ToArray();
                foreach (var choice in added) choice.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(Choice.Selected)) Update(); };
                var sorts = CollectionViewSource.GetDefaultView(Candidates.ItemsSource).SortDescriptions.ToArray();
                var directions = Candidates.Columns.Select(column => column.SortDirection).ToArray();
                choices = choices.Concat(added).ToArray(); Candidates.ItemsSource = choices;
                // Keep the user's column sort when the full process list arrives.
                var view = CollectionViewSource.GetDefaultView(Candidates.ItemsSource);
                foreach (var sort in sorts) view.SortDescriptions.Add(sort);
                for (int i = 0; i < directions.Length; i++) Candidates.Columns[i].SortDirection = directions[i];
                FilterChanged(this, new RoutedEventArgs());
                ModeHint.Text = hint;
            } catch (OperationCanceledException) { }
            catch (Exception ex) { if (!lifetime.IsCancellationRequested) ModeHint.Text = "程序載入未完成：" + ex.Message; }
        };
    }
    private void Change(object sender, TextChangedEventArgs e) { if (ready) Update(); }
    // The list filters while typing; Enter in the search box must not confirm the assignment.
    private void SearchKeyDown(object sender, System.Windows.Input.KeyEventArgs e) { if (e.Key == System.Windows.Input.Key.Enter) e.Handled = true; }
    private void FilterChanged(object sender, RoutedEventArgs e)
    {
        if (!ready) return;
        CollectionViewSource.GetDefaultView(Candidates.ItemsSource).Filter = o => AssignmentPlanner.Matches(((Choice)o).Target, Search.Text, (TargetMatch)MatchMode.SelectedIndex);
        Update();
    }
    private void SelectFiltered(object sender, RoutedEventArgs e) { foreach (var c in choices.Where(c => AssignmentPlanner.Matches(c.Target, Search.Text, (TargetMatch)MatchMode.SelectedIndex))) c.Selected = true; }
    private void ClearSelection(object sender, RoutedEventArgs e) { foreach (var c in choices) c.Selected = false; }
    private void Update()
    {
        foreach (var c in choices) c.Node = null;
        Request = null; Apply.IsEnabled = false;
        try {
            if (!int.TryParse(Limit.Text, out int count)) throw new InvalidOperationException("請輸入每個節點的窗口數（1–10）。");
            var items = AssignmentPlanner.Distribute(choices.Where(c => c.Selected).Select(c => c.Target).ToArray(), proxies.Select(p => p.Id).ToArray(), count)
                .Select(i => i with { IncludeChildren = i.Target.Kind == "Process" && Children.IsChecked == true }).ToArray();
            foreach (var item in items) choices.First(c => c.Target.Key == item.Target.Key).Node = new(proxies.First(p => p.Id == item.ProxyId), probes.FirstOrDefault(p => p.ProxyId == item.ProxyId));
            Request = new(items); Apply.IsEnabled = true;
            Summary.Text = $"已選 {items.Length} 個窗口 · 使用 {items.Select(i => i.ProxyId).Distinct().Count()} 個節點";
        } catch (InvalidOperationException ex) { Summary.Text = choices.Any(c => c.Selected) ? ex.Message : "選取要分配的窗口"; }
    }
    private void Confirm(object sender, RoutedEventArgs e) { Update(); if (Request is not null) DialogResult = true; }
    public sealed class Choice(TargetInstance target) : INotifyPropertyChanged
    {
        public TargetInstance Target { get; } = target;
        public string Identity => EmulatorCatalog.IsEmulator(Target.Kind) ? $"{EmulatorCatalog.Name(Target.Kind)} #{Target.Index}" : System.IO.Path.GetFileName(Target.Path) + " · " + string.Join(", ", Target.Processes.Select(p => p.Pid));
        // The grid shows the program; PIDs and the full path stay in the tooltip.
        public string ProgramName => EmulatorCatalog.IsEmulator(Target.Kind) ? $"{EmulatorCatalog.Name(Target.Kind)} #{Target.Index}" : System.IO.Path.GetFileName(Target.Path);
        public string Detail => string.Join("\n", new[] { Target.Path, Target.Processes.Length == 0 ? "" : "PID：" + string.Join(", ", Target.Processes.Select(p => p.Pid)) }.Where(s => s.Length > 0));
        private bool selected; private ProxyNodeDisplay? node;
        public bool Selected { get => selected; set { selected = value; PropertyChanged?.Invoke(this, new(nameof(Selected))); } }
        public ProxyNodeDisplay? Node { get => node; set { node = value; PropertyChanged?.Invoke(this, new(nameof(Node))); PropertyChanged?.Invoke(this, new(nameof(Proxy))); } }
        public string Proxy => Node?.Label ?? "—";
        public event PropertyChangedEventHandler? PropertyChanged;
    }
}
