using System;
using System.Security.Principal;
using System.Threading;
using System.Windows;
using WindowSocks.Core;
namespace WindowSocks.Desktop;
public partial class App : Application
{
    private Mutex? instance;
    private EventWaitHandle? activation;
    private RegisteredWaitHandle? activationWait;
    private EventWaitHandle? exitRequest;
    private RegisteredWaitHandle? exitWait;
    private bool ownsInstance;
    protected override void OnStartup(StartupEventArgs e)
    {
        // Desktop shortcut of a browser instance: launch it without opening the main window.
        int browserLaunch = Array.FindIndex(e.Args, a => a.Equals(Backend.LaunchBrowserArgument, StringComparison.OrdinalIgnoreCase));
        if (browserLaunch >= 0) {
            StartupUri = null; ShutdownMode = ShutdownMode.OnExplicitShutdown; base.OnStartup(e);
            _ = LaunchBrowserFromShortcut(browserLaunch + 1 < e.Args.Length ? e.Args[browserLaunch + 1] : "");
            return;
        }
        string name = @"Local\WindowSocks.Desktop." + WindowsIdentity.GetCurrent().User!.Value;
        instance = new Mutex(false, name);
        try { ownsInstance = instance.WaitOne(0); } catch (AbandonedMutexException) { ownsInstance = true; }
        var intent = DesktopLaunch.Resolve(e.Args, ownsInstance);
        if (intent is DesktopLaunchIntent.Activate or DesktopLaunchIntent.ExitExisting) {
            try { using var existing = EventWaitHandle.OpenExisting(name + (intent == DesktopLaunchIntent.ExitExisting ? ".Exit" : ".Activate")); existing.Set(); }
            catch (WaitHandleCannotBeOpenedException) { }
            instance.Dispose(); instance = null; Shutdown(); return;
        }
        // A pinned taskbar Exit task must not start the service when no UI is running.
        if (intent == DesktopLaunchIntent.NothingToExit) { Shutdown(); return; }
        activation = new EventWaitHandle(false, EventResetMode.AutoReset, name + ".Activate");
        activationWait = ThreadPool.RegisterWaitForSingleObject(activation, (_, _) => Dispatcher.BeginInvoke(new Action(() => {
            if (MainWindow is { } window) { window.Show(); if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal; window.Activate(); }
        })), null, Timeout.Infinite, false);
        exitRequest = new EventWaitHandle(false, EventResetMode.AutoReset, name + ".Exit");
        exitWait = ThreadPool.RegisterWaitForSingleObject(exitRequest, (_, _) => Dispatcher.BeginInvoke(new Action(() => {
            if (MainWindow is MainWindow window) window.RequestExit();
        })), null, Timeout.Infinite, false);
        // A control panel has no GPU-intensive content; software rendering also works over remote desktops.
        System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
        DispatcherUnhandledException += (_, args) => {
            try {
                System.IO.Directory.CreateDirectory(UpdatePaths.UserData);
                System.IO.File.AppendAllText(System.IO.Path.Combine(UpdatePaths.UserData, "ui-error.log"), $"{DateTimeOffset.Now:O} {args.Exception}{Environment.NewLine}");
            } catch (Exception) { }
            if (args.Exception is OutOfMemoryException) return;
            args.Handled = true;
            MessageBox.Show(MainWindow, "操作未完成：" + args.Exception.Message + "\n\n代理服務不受影響；詳細資訊已記錄在 ui-error.log。", "xa sk5", MessageBoxButton.OK, MessageBoxImage.Warning);
        };
        WindowsShortcuts.SetCurrentAppId();
        base.OnStartup(e);
    }
    private async System.Threading.Tasks.Task LaunchBrowserFromShortcut(string value)
    {
        try {
            if (!Guid.TryParseExact(value, "N", out var id)) throw new InvalidOperationException("捷徑參數無效，請在 xa sk5 的「瀏覽器多開」重新建立捷徑。");
            var backend = new Backend();
            if (!await backend.ConnectService()) throw new InvalidOperationException("背景服務未連線。請先開啟 xa sk5 並啟動背景服務，再開啟此捷徑。");
            await backend.LaunchBrowser(id);
        } catch (Exception ex) when (ex is not OutOfMemoryException) {
            MessageBox.Show(ex.Message, "xa sk5 瀏覽器實例", MessageBoxButton.OK, MessageBoxImage.Warning);
        } finally { Shutdown(); }
    }
    protected override void OnExit(ExitEventArgs e)
    {
        activationWait?.Unregister(null); activation?.Dispose(); exitWait?.Unregister(null); exitRequest?.Dispose();
        if (ownsInstance) instance?.ReleaseMutex(); instance?.Dispose(); base.OnExit(e);
    }
}
