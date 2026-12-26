using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using WindowSocks.Core;

namespace WindowSocks.Desktop;

// Asks for the addresses of the banner once through every line and says what the difference means.
public partial class LineComparisonWindow : Window
{
    public sealed record Row(string Address, string Line, string Result, string Milliseconds);
    private readonly Backend backend;
    private readonly Snapshot state;
    private readonly LinePlan plan;
    private readonly CancellationTokenSource lifetime = new();
    private Guid? target;
    // The line the user wants the global proxy to use from now on; the caller asks before it changes anything.
    public Guid? SwitchTo { get; private set; }
    public Task Finished { get; private set; } = Task.CompletedTask;

    public LineComparisonWindow(Backend backend, Snapshot state, UnreachableDestination[] shown)
    {
        this.backend = backend; this.state = state; InitializeComponent(); WindowFit.Attach(this);
        plan = LineComparison.Plan(state, shown, DateOnly.FromDateTime(DateTime.Now));
        Intro.Text = "用每條線路各連一次，不送出遊戲資料，也不使用這台電腦的真實 IP。" +
            (plan.SkippedLines > 0 ? $"線路較多，另有 {plan.SkippedLines} 條沒有測。" : "") + (plan.SkippedAddresses > 0 ? $"另有 {plan.SkippedAddresses} 個位址沒有測。" : "");
        Loaded += (_, _) => Finished = Compare();
        Closed += (_, _) => lifetime.Cancel();
    }
    private static Row Show(LineAttempt check, string result, string milliseconds = "") => new(check.Address, check.LineName + (check.Current ? "（目前使用）" : ""), result, milliseconds);
    private async Task Compare()
    {
        var rows = new ObservableCollection<Row>(plan.Checks.Select(c => Show(c, "等待中…"))); Results.ItemsSource = rows;
        Verdict.Text = $"正在比對，最多約 {Math.Max(1, (plan.Checks.Length + LineComparison.AtOnce - 1) / LineComparison.AtOnce) * (LineComparison.LimitSeconds + 1)} 秒…";
        using var turns = new SemaphoreSlim(LineComparison.AtOnce);
        try {
            var results = await Task.WhenAll(plan.Checks.Select(async (check, index) => {
                await turns.WaitAsync(lifetime.Token);
                try {
                    rows[index] = Show(check, "連線中…"); LineAttemptResult result;
                    try { result = LineComparison.Result(check, await backend.ProbeTarget(new(check.Line.Id, check.Destination.Address, check.Destination.Port, 1, LineComparison.LimitSeconds), lifetime.Token)); }
                    // One line that cannot be asked must not hide what the others found.
                    catch (Exception ex) when (ex is not OutOfMemoryException && !lifetime.IsCancellationRequested) { result = new(check, LineOutcome.Unknown, ex.Message, 0); }
                    rows[index] = Show(check, result.Text, result.Outcome == LineOutcome.Unknown ? "" : result.Milliseconds.ToString());
                    return result;
                } finally { turns.Release(); }
            }));
            var verdict = LineComparison.Conclude(state, results); Verdict.Text = verdict.Text; target = verdict.SwitchTo;
            if (target is { } id) { SwitchLine.Content = $"全局代理換成「{results.First(r => r.Check.Line.Id == id).Check.LineName}」"; SwitchLine.Visibility = Visibility.Visible; }
        } catch (OperationCanceledException) { }
    }
    private void SwitchClick(object sender, RoutedEventArgs e) { SwitchTo = target; DialogResult = true; }
}
