using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using WindowSocks.Core;

namespace WindowSocks.Desktop;

public partial class SandboxStorageWindow : Window
{
    private readonly Backend backend;
    private HashSet<Guid> preferred;
    private bool busy, ready;
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource? operation;
    public SandboxStorageWindow(Backend backend, Guid? selected = null, IEnumerable<Guid>? selectedMany = null)
    {
        this.backend = backend; preferred = (selectedMany ?? []).Concat(selected is { } one ? [one] : []).ToHashSet();
        InitializeComponent(); WindowFit.Attach(this); ready = true;
        Loaded += async (_, _) => await Scan();
        Closed += (_, _) => { lifetime.Cancel(); operation?.Cancel(); };
    }
    private void Controls()
    {
        if (!ready) return;
        RefreshStorageButton.IsEnabled = StorageRows.IsEnabled = KeepFiles.IsEnabled = DeleteFiles.IsEnabled = !busy;
        ConfirmPermanent.IsEnabled = !busy && DeleteFiles.IsChecked == true;
        int removable = Removable().Length;
        RemoveStorageButton.IsEnabled = !busy && removable > 0 && (DeleteFiles.IsChecked != true || ConfirmPermanent.IsChecked == true);
        string count = removable > 1 ? $"（{removable} 個）" : "";
        RemoveStorageButton.Content = (DeleteFiles.IsChecked == true ? "永久移除並清除資料" : "移除設定、保留資料") + count;
        CancelStorageButton.IsEnabled = busy;
    }
    private async Task Run(Func<CancellationToken, Task> action)
    {
        if (busy) return;
        busy = true; operation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token); Controls();
        try { await action(operation.Token); }
        catch (OperationCanceledException) { if (!lifetime.IsCancellationRequested) StorageProgress.Text = "已取消；尚未完成的清理紀錄保留，請重新掃描後重試。"; }
        catch (Exception ex) { if (!lifetime.IsCancellationRequested) StorageProgress.Text = "未完成：" + ex.Message + "\n請重新掃描；已保留的資料或清理紀錄不會隱藏。"; }
        finally { operation.Dispose(); operation = null; busy = false; if (!lifetime.IsCancellationRequested) Controls(); }
    }
    private SandboxStorageEntry[] Selected() => StorageRows.SelectedItems.OfType<SandboxStorageEntry>().ToArray();
    private SandboxStorageEntry[] Removable() => Selected().Where(r => r.CanRemove && r.Profile is not null).ToArray();
    private async Task LoadRows(CancellationToken ct)
    {
        var rows = await backend.SandboxStorageSnapshot(ct);
        if (lifetime.IsCancellationRequested) return;
        StorageRows.ItemsSource = rows;
        var keep = rows.Where(r => r.Profile is { } p && preferred.Contains(p.Id)).ToArray();
        if (keep.Length == 0 && rows.Length > 0) keep = [rows[0]];
        foreach (var row in keep) StorageRows.SelectedItems.Add(row);
        StorageSummary.Text = $"{rows.Length} 項 · 已計算 {rows.Where(r => r.Bytes.HasValue).Sum(r => r.Bytes!.Value) / 1073741824d:F2} GB · 無法完整確認 {rows.Count(r => !r.CanRemove)} 項";
    }
    private Task Scan() => Run(async ct => { StorageProgress.Text = "正在背景掃描，請稍候…"; await LoadRows(ct); StorageProgress.Text = "掃描完成。僅會處理你選取的實例。"; });
    private async void RefreshClick(object sender, RoutedEventArgs e) => await Scan();
    private void SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready) return;
        ConfirmPermanent.IsChecked = false; KeepFiles.IsChecked = true;
        if (!busy) StorageProgress.Text = "";
        var selected = Selected();
        preferred = selected.Where(r => r.Profile is not null).Select(r => r.Profile!.Id).ToHashSet();
        if (selected.Length == 1) {
            var row = selected[0];
            SelectedName.Text = row.Name + " · " + row.Size;
            SelectedPath.Text = row.Path + (row.Profile is { } p ? "\n原始遊戲（不會刪除）：" + p.SourceLauncherPath : "\n" + row.Error);
        } else if (selected.Length > 1) {
            long bytes = selected.Where(r => r.Bytes.HasValue).Sum(r => r.Bytes!.Value);
            int blocked = selected.Count(r => !r.CanRemove || r.Profile is null);
            SelectedName.Text = $"已選 {selected.Length} 個實例 · 約 {bytes / 1073741824d:F2} GB" + (blocked > 0 ? $"（{blocked} 個無法確認，不會處理）" : "");
            SelectedPath.Text = string.Join("\n", selected.Select(r => r.Name + "：" + r.Path));
        } else { SelectedName.Text = "請先選取實例（Ctrl／Shift 可多選）"; SelectedPath.Text = ""; }
        Controls();
    }
    private void ModeChanged(object sender, RoutedEventArgs e) => Controls();
    private async void RemoveClick(object sender, RoutedEventArgs e)
    {
        var entries = Removable();
        if (busy || entries.Length == 0 || DeleteFiles.IsChecked == true && ConfirmPermanent.IsChecked != true) return;
        bool delete = DeleteFiles.IsChecked == true;
        if (entries.Length > 1) {
            string names = string.Join("、", entries.Take(6).Select(r => "「" + r.Name + "」")) + (entries.Length > 6 ? $" 等 {entries.Length} 個" : "");
            string action = delete ? "移除設定並永久刪除副本與沙盒資料" : "移除設定（保留副本與沙盒資料）";
            if (MessageBox.Show(this, $"對 {names} {action}？\n\n執行中的實例會略過；其餘逐一處理，失敗的會保留紀錄。", "批量移除實例", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        }
        await Run(async ct => {
            var failures = new List<string>(); int done = 0;
            for (int i = 0; i < entries.Length; i++) {
                ct.ThrowIfCancellationRequested();
                var row = entries[i]; string prefix = entries.Length > 1 ? $"（{i + 1}/{entries.Length}）{row.Name}：" : "";
                var progress = new Progress<string>(text => { if (!lifetime.IsCancellationRequested) StorageProgress.Text = prefix + text; });
                try { await backend.RemoveSandboxData(row.Profile!, delete, progress, ct); done++; }
                catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException) { failures.Add($"{row.Name}：{ex.Message}"); }
            }
            await LoadRows(ct);
            string summary = delete ? $"已清除 {done} 個實例的設定及副本。" : $"已移除 {done} 個實例的設定，資料仍保留並列在清單中；選擇永久清除才能釋放空間。";
            StorageProgress.Text = failures.Count == 0 ? summary : summary + "\n未完成：\n" + string.Join("\n", failures);
        });
    }
    private void CancelClick(object sender, RoutedEventArgs e) => operation?.Cancel();
    private void CloseClick(object sender, RoutedEventArgs e) => Close();
}
