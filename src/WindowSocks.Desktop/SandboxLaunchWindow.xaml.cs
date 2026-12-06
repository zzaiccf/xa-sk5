using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using WindowSocks.Core;

namespace WindowSocks.Desktop;

public partial class SandboxLaunchWindow : Window
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly Backend backend;
    private readonly int total;
    private bool finished, started, userClose;
    private int current; // 1-based position of the instance being verified or awaited
    public bool Finished => finished;
    public SandboxLaunchWindow(Backend backend, SandboxInstanceProfile[] profiles, int intervalSeconds)
    {
        this.backend = backend; total = profiles.Length;
        InitializeComponent();
        WindowFit.Attach(this);
        Title = HeadingText.Text = profiles.Length > 1 ? "批量啟動沙盒" : "啟動遊戲";
        DescriptionText.Text = (profiles.Length > 1 ? $"依序開啟 {profiles.Length} 個實例的遊戲啟動器，間隔 {intervalSeconds} 秒。已在執行的實例會略過。" : "核對固定節點與沙盒出口後開啟遊戲啟動器。已在執行時不會重複開啟。") + "請在啟動器按開始遊戲並登入。";
        LaunchResults.Text = string.Join("\n", profiles.Select(p => p.Name + " · 等候啟動"));
        Loaded += async (_, _) => {
            if (started) return; started = true;
            try {
                var progress = new Progress<string>(text => {
                    if (!IsVisible || finished) return;
                    LaunchProgress.Text = text;
                    var position = Regex.Match(text, @"(\d+)/(\d+)");
                    if (position.Success && int.TryParse(position.Groups[1].Value, out int index)) current = index;
                });
                var results = await backend.StartSandboxes(profiles.Select(p => p.Id).ToArray(), intervalSeconds, progress, lifetime.Token);
                if (!IsVisible) return;
                LaunchResults.Text = string.Join("\n\n", results.Select(r => profiles.Single(p => p.Id == r.Id).Name + "：" + r.Detail));
                LaunchProgress.Text = results.All(r => r.Success) ? "啟動工作完成。新開實例請在啟動器按開始遊戲並登入。" : "部分實例未完成，請依下方原因處理後重試。";
            } catch (OperationCanceledException) { if (IsVisible) LaunchProgress.Text = "已取消。先前已成功啟動的實例保持執行。"; }
            catch (Exception ex) { if (IsVisible) LaunchProgress.Text = ex.Message; }
            finally { finished = true; CancelLaunch.IsEnabled = false; lifetime.Dispose(); }
        };
        // Only a close the user asked for (Esc, 關閉, title bar, Alt+F4) is confirmed;
        // closing together with the main window cancels quietly as before.
        SourceInitialized += (_, _) => HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(WatchSystemClose);
        Closing += (_, e) => {
            bool asked = userClose; userClose = false;
            if (!asked || !LaunchPending) return;
            int pending = Math.Max(1, total - Math.Max(0, current - 1));
            if (MessageBox.Show(this, $"關閉會取消尚未啟動的 {pending} 個實例。確定關閉？", Title, MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                e.Cancel = true;
        };
        Closed += (_, _) => { if (!finished) lifetime.Cancel(); };
    }
    private bool LaunchPending => started && !finished && !lifetime.IsCancellationRequested && backend.SandboxLaunchBusy;
    private IntPtr WatchSystemClose(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int SystemCommand = 0x0112, ScClose = 0xF060;
        if (message == SystemCommand && (wParam.ToInt64() & 0xFFF0) == ScClose) userClose = true;
        return IntPtr.Zero;
    }
    private void Cancel(object sender, RoutedEventArgs e) { if (!finished) { CancelLaunch.IsEnabled = false; LaunchProgress.Text = "正在取消後續啟動；已交接的實例繼續由服務核驗…"; lifetime.Cancel(); } }
    private void CloseWindow(object sender, RoutedEventArgs e) { userClose = true; Close(); }
}
