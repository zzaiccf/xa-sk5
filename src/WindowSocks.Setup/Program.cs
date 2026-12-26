using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;
using WindowSocks.Core;

namespace WindowSocks.Setup;

internal static partial class Program
{
    private static readonly string InstallDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowSocks");
    private static readonly string DataDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "WindowSocks");
    private static string installOwnerSid = WindowsIdentity.GetCurrent().User!.Value;
    private static string ProductVersion => Assembly.GetExecutingAssembly().GetName().Version!.ToString(3);
    [STAThread] private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        try
        {
            if (args.Contains("--verify-payload")) { VerifyEmbeddedPayload(); return 0; }
            bool maintenance = Assembly.GetExecutingAssembly().GetName().Name == "WindowSocks.Maintenance";
            if (!maintenance && !args.Any(a => a is "--setup-worker" or "--uninstall" or "--set-startup" or "--start-service" or "--release-network" or "--install-components")) {
                using var wizard = new SetupWizardForm(args.Contains("--update"));
                wizard.Shown += (_, _) => { wizard.Refresh(); NotifyBootstrapReady(); };
                Application.Run(wizard); return wizard.Result;
            }
            if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator)) {
                var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };
                foreach (string argument in args) start.ArgumentList.Add(argument);
                if (!args.Contains("--owner-sid")) { start.ArgumentList.Add("--owner-sid"); start.ArgumentList.Add(WindowsIdentity.GetCurrent().User!.Value); }
                try { using var elevated = Process.Start(start) ?? throw new IOException("無法啟動安裝程式。"); elevated.WaitForExit(); return elevated.ExitCode; }
                catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223) { throw new IOException("你已取消 Windows 管理員授權，程式與背景服務未變更。"); }
            }
            int ownerIndex = Array.IndexOf(args, "--owner-sid");
            if (ownerIndex >= 0) { if (ownerIndex + 1 >= args.Length) throw new ArgumentException("缺少安裝使用者。"); var owner = new SecurityIdentifier(args[ownerIndex + 1]); if (!owner.IsAccountSid()) throw new ArgumentException("無效安裝使用者。"); _ = owner.Translate(typeof(NTAccount)); installOwnerSid = owner.Value; }
            if (args.Contains("--setup-worker")) return RunSetupWorker(args);
            if (args.Any(a => a is "--set-startup" or "--start-service" or "--release-network")) {
                RunStartupCommand(args); return 0;
            }
            if (args.Contains("--uninstall")) { Uninstall(); return 0; }
            if (args.Contains("--install-components") || Assembly.GetExecutingAssembly().GetName().Name == "WindowSocks.Maintenance") return RunComponentInstaller(args);
            throw new ArgumentException("無效的安裝指令。");
        }
        catch (Exception ex) {
            if (args.Any(a => a is "--set-startup" or "--start-service" or "--release-network")) { Console.Error.WriteLine(ex.Message); return ex is AggregateException ? 6 : 5; }
            if (args.Contains("--verify-payload") || args.Contains("--setup-worker")) Console.Error.WriteLine(ex.Message); else MessageBox.Show(ex.Message.Length > 0 ? ex.Message : ex.GetType().Name, args.Contains("--uninstall") ? "xa sk5 解除安裝未完成" : "xa sk5 安裝未完成", MessageBoxButtons.OK, MessageBoxIcon.Error); return 1;
        }
    }
    private static void NotifyBootstrapReady()
    {
        const string prefix = @"Local\WindowSocks.SetupReady.";
        string? name = Environment.GetEnvironmentVariable("XA_SK5_SETUP_READY_EVENT");
        if (name is null || !name.StartsWith(prefix, StringComparison.Ordinal) || !Guid.TryParseExact(name[prefix.Length..], "D", out _)) return;
        try { using var ready = EventWaitHandle.OpenExisting(name); ready.Set(); }
        catch (WaitHandleCannotBeOpenedException) { }
        catch (UnauthorizedAccessException) { }
    }
    private static void RunStartupCommand(string[] args)
    {
        string ownerFile = Path.Combine(DataDirectory, "owner.sid");
        if (File.Exists(ownerFile) && File.ReadAllText(ownerFile).Trim() != installOwnerSid) throw new IOException("請由安裝使用者變更開機設定。");
        // Lifts the block a dead service left behind (global proxy on). The next service start decides anew.
        if (args.Length == 3 && args[0] == "--release-network" && args[1] == "--owner-sid") { using var firewall = new NativeSandboxFirewall(); firewall.ReleaseGlobal(); NativeEngine.VpnCleanup(); return; }
        var service = new WindowsStartupService();
        if (args.Length == 3 && args[0] == "--start-service" && args[1] == "--owner-sid") { service.Start(); return; }
        if (args.Length != 4 || args[0] != "--set-startup" || args[2] != "--owner-sid" || !bool.TryParse(args[1], out bool enabled)) throw new ArgumentException("開機設定參數無效。");
        string exe = Path.Combine(AppContext.BaseDirectory, File.Exists(Path.Combine(AppContext.BaseDirectory, "xa sk5.exe")) ? "xa sk5.exe" : "WindowSocks.exe");
        if (!File.Exists(exe)) throw new IOException("找不到主程式，請保留完整程式資料夾。");
        using var user = Registry.Users.OpenSubKey(installOwnerSid, true) ?? throw new IOException("找不到安裝使用者的登入設定。");
        StartupConfiguration.Apply(new StartupRegistry(user), service, exe, enabled);
    }
    private static void RegisterServiceAndShell(string uninstall, Action<string>? report = null)
    {
            report?.Invoke("設定背景代理服務與開機啟動偏好…");
            string ownerFile = Path.Combine(DataDirectory, "owner.sid");
            string startupOwner = File.Exists(ownerFile) ? new SecurityIdentifier(File.ReadAllText(ownerFile).Trim()).Value : installOwnerSid;
            using var user = Registry.Users.OpenSubKey(startupOwner, true) ?? throw new IOException("找不到安裝使用者的登入設定，未改寫開機偏好。");
            var startup = new StartupRegistry(user); bool autoStart = startup.Read().Enabled ?? true;
            string startType = autoStart ? "delayed-auto" : "demand";
            Run("sc.exe", ["create", "WindowSocks", "binPath=", $"\"{Path.Combine(InstallDirectory, "WindowSocks.Service.exe")}\"", "start=", startType, "DisplayName=", "xa sk5 SOCKS5 背景服務"], false);
            Run("sc.exe", ["config", "WindowSocks", "binPath=", $"\"{Path.Combine(InstallDirectory, "WindowSocks.Service.exe")}\"", "start=", startType, "DisplayName=", "xa sk5 SOCKS5 背景服務"]);
            Run("sc.exe", ["description", "WindowSocks", "xa sk5：程序級 SOCKS5 TCP／UDP 代理。"]);
            WindowsProxyService.GrantOwnerControl(startupOwner);
            Run("sc.exe", ["failure", "WindowSocks", "reset=", "86400", "actions=", "restart/5000/restart/15000/restart/60000"]);
            // Without the flag SCM only restarts after a crash; a stop with an error exit code would leave every flow down.
            Run("sc.exe", ["failureflag", "WindowSocks", "1"]);
            Run("netsh.exe", ["advfirewall", "firewall", "delete", "rule", "name=WindowSocks relay"], false);
            foreach (var protocol in new[] { "TCP", "UDP" }) Run("netsh.exe", ["advfirewall", "firewall", "add", "rule", "name=WindowSocks relay", "dir=in", "action=allow", "program=" + Path.Combine(InstallDirectory, "WindowSocks.Service.exe"), "protocol=" + protocol, "profile=any"]);
            report?.Invoke("建立桌面與開始功能表捷徑…");
            string shortcuts = Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms);
            string oldShortcut = Path.Combine(shortcuts, "窗流 WindowSocks.lnk");
            string mainExecutable = Path.Combine(InstallDirectory, File.Exists(Path.Combine(InstallDirectory, "xa sk5.exe")) ? "xa sk5.exe" : "WindowSocks.exe");
            WindowsShortcuts.Initialize(user, mainExecutable, WindowsShortcuts.DesktopForUser(user), shortcuts);
            if (File.Exists(oldShortcut)) File.Delete(oldShortcut);
            using var key = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\WindowSocks");
            key.SetValue("DisplayName", "xa sk5"); key.SetValue("DisplayVersion", ProductVersion); key.SetValue("Publisher", "xa sk5 local build"); key.SetValue("InstallLocation", InstallDirectory); key.SetValue("UninstallString", $"\"{uninstall}\" --uninstall"); key.SetValue("NoModify", 1); key.SetValue("NoRepair", 1);
            StartupConfiguration.Initialize(startup, Path.Combine(InstallDirectory, File.Exists(Path.Combine(InstallDirectory, "xa sk5.exe")) ? "xa sk5.exe" : "WindowSocks.exe"));
    }
    private static Stream Payload() => Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip") ?? throw new InvalidDataException("安裝包缺少 payload.zip，請使用 scripts/Build.ps1 產生安裝包。");
    private static Process[] DesktopProcesses() => new[] { "WindowSocks", "xa sk5" }.SelectMany(Process.GetProcessesByName).ToArray();
    private static string SafePath(string entry)
    {
        string path = Path.GetFullPath(Path.Combine(InstallDirectory, entry));
        if (!path.StartsWith(InstallDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("套件路徑不合法。"); return path;
    }
    private static void Validate(ZipArchive zip)
    {
        foreach (var entry in zip.Entries) _ = SafePath(entry.FullName);
        foreach (var file in new[] { "WindowSocks.exe", "WindowSocks.Service.exe", "WindowSocksNative.dll", "操作說明.html" }) if (zip.GetEntry(file) is null) throw new InvalidDataException("套件缺少 " + file);
    }
    private static void Protect(string directory, bool userRead)
    {
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) throw new IOException("安裝目錄不可為重新解析點或符號連結。");
        var acl = new DirectorySecurity(); acl.SetAccessRuleProtection(true, false);
        var inheritance = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        foreach (var sid in new[] { "S-1-5-18", "S-1-5-32-544" }) acl.AddAccessRule(new(new SecurityIdentifier(sid), FileSystemRights.FullControl, inheritance, PropagationFlags.None, AccessControlType.Allow));
        if (userRead) acl.AddAccessRule(new(new SecurityIdentifier("S-1-5-32-545"), FileSystemRights.ReadAndExecute, inheritance, PropagationFlags.None, AccessControlType.Allow));
        // Configuration contains machine-DPAPI secrets: only its owner, SYSTEM and administrators may read it.
        if (directory == DataDirectory) {
            acl.RemoveAccessRuleAll(new(new SecurityIdentifier("S-1-5-32-545"), FileSystemRights.ReadAndExecute, AccessControlType.Allow));
            var ownerFile = Path.Combine(directory, "owner.sid");
            if (File.Exists(ownerFile) && (File.GetAttributes(ownerFile) & FileAttributes.ReparsePoint) != 0) throw new IOException("安裝使用者設定不可為符號連結。");
            var owner = File.Exists(ownerFile) ? new SecurityIdentifier(File.ReadAllText(ownerFile).Trim()) : new SecurityIdentifier(installOwnerSid);
            acl.AddAccessRule(new(owner, FileSystemRights.ReadAndExecute, inheritance, PropagationFlags.None, AccessControlType.Allow));
        }
        new DirectoryInfo(directory).SetAccessControl(acl);
    }
    private static void Run(string file, string[] args, bool required = true)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, file)) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!; var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(30000)) { process.Kill(); throw new IOException("系統服務操作逾時。"); }
        if (required && process.ExitCode != 0) throw new IOException($"{file} 執行失敗：{output.GetAwaiter().GetResult()} {error.GetAwaiter().GetResult()}");
    }
    // Windows starts the service by itself about two minutes after the computer was switched on (delayed start) and after a
    // crash, also while its files are being replaced: stop it again then.
    private static readonly object holdGate = new();
    private static void HoldService() { lock (holdGate) if (WindowsProxyService.Running()) { WindowSocks.Recovery.ForceStopDialog.Stop(); WaitForServiceStop(); } }
    private static void WaitForServiceStop()
    {
        for (int i = 0; i < 60; i++) {
            bool alive = false;
            foreach (var process in Process.GetProcessesByName("WindowSocks.Service")) using (process) {
                try { alive |= !process.HasExited && string.Equals(process.MainModule?.FileName, Path.Combine(InstallDirectory, "WindowSocks.Service.exe"), StringComparison.OrdinalIgnoreCase); }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { alive = true; } // Just starting or ending: look again.
            }
            if (!alive) return;
            if (WindowsProxyService.Running()) WindowSocks.Recovery.ForceStopDialog.Stop(); else Thread.Sleep(250); // Running: Windows has already started the next one.
        }
        throw new IOException("背景服務尚未停止，沒有覆寫執行中的檔案。");
    }
    private static void Uninstall()
    {
        // The uninstaller runs from the folder it removes; a working directory inside it would keep the folder.
        Environment.CurrentDirectory = Environment.SystemDirectory;
        if (MessageBox.Show("解除安裝將停止代理服務並恢復原有連線。\n請先關閉受管遊戲／模擬器。\n\n節點與規則設定會保留，重新安裝後可沿用。\n沙盒遊戲副本與瀏覽器資料不會刪除；如要一併清除，請先在「沙盒多開」按「移除實例／儲存空間」。", "解除安裝 xa sk5", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
        if (!CloseInstalledDesktop()) return;
        string vmwareBackup = Path.Combine(DataDirectory, "vmware-network-backup.json");
        if (File.Exists(vmwareBackup)) {
            using var record = System.Text.Json.JsonDocument.Parse(File.ReadAllText(vmwareBackup));
            if (record.RootElement.GetProperty("phase").GetString() != "restored") throw new InvalidOperationException("請先啟動 xa sk5，將 VMware 虛擬機關機後，在「VMware 虛擬機」按「回復原網路」，再解除安裝。");
        }
        string trash = Path.Combine(DataDirectory, "uninstall-" + Guid.NewGuid().ToString("N"));
        InstallationRemover.Result removed = null!;
        RunWithProgress("正在解除安裝 xa sk5", report => {
            string ownerFile = Path.Combine(DataDirectory, "owner.sid");
            string ownerSid = File.Exists(ownerFile) ? new SecurityIdentifier(File.ReadAllText(ownerFile).Trim()).Value : installOwnerSid;
            using (var user = Registry.Users.OpenSubKey(ownerSid, true)) { if (user is not null) { new StartupRegistry(user).RemoveForDirectory(InstallDirectory); WindowsShortcuts.RemoveDesktopForDirectory(user, InstallDirectory); } }
            report("正在停止背景代理服務…");
            WindowSocks.Recovery.ForceStopDialog.Stop(); WaitForServiceStop();
            ProcessStartTrace.StopSession();   // Only left behind when the service was killed.
            // The service normally unloads WinDivert when it stops; a stop after a crash or a forced
            // stop leaves the driver loaded and its .sys file in the folder locked until reboot.
            report("正在卸載 WinDivert 驅動…");
            if (WinDivertDriver.Release(Path.Combine(InstallDirectory, "WinDivert64.sys")) == WinDivertDriver.Released) WinDivertDriver.WaitUntilStopped(TimeSpan.FromSeconds(10));
            report("正在移除網路保護規則與背景服務…");
            using (var firewall = new NativeSandboxFirewall()) { firewall.Clear(); firewall.ReleaseGlobal(); }
            NativeEngine.VpnCleanup(); Registry.LocalMachine.DeleteSubKeyTree(@"SOFTWARE\xa sk5", false);
            Run("sc.exe", ["delete", "WindowSocks"], false);
            Run("netsh.exe", ["advfirewall", "firewall", "delete", "rule", "name=WindowSocks relay"], false);
            foreach (string name in new[] { "xa sk5.lnk", "窗流 WindowSocks.lnk" }) {
                string shortcut = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), name); if (File.Exists(shortcut)) File.Delete(shortcut);
            }
            report("正在刪除程式檔案…");
            LoadWhatIsStillNeeded();
            removed = InstallationRemover.Remove(InstallDirectory, trash);
            RemoveOwnFolders(trash, "setup-stage-", "update-stage-", "uninstall-");
            Registry.LocalMachine.DeleteSubKeyTree(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\WindowSocks", false);
        });
        if (removed.Moved > 0) EmptyTrashAfterExit(trash);
        string kept = $"節點與規則設定保留在 {DataDirectory}；不再使用時可刪除該資料夾。";
        if (removed.Left.Count == 0) { MessageBox.Show("xa sk5 已解除安裝。\n\n" + kept, "xa sk5", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
        MessageBox.Show($"xa sk5 已解除安裝，但有 {removed.Left.Count} 個項目正被其他程式使用，暫時無法刪除：\n" + string.Join("\n", removed.Left.Take(5)) + (removed.Left.Count > 5 ? "\n…" : "") +
            $"\n\n請關閉使用中的程式或重新開機後，手動刪除 {InstallDirectory}。\n" + kept, "xa sk5", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }
    // This process runs from the folder it removes. A library that is first needed afterwards would be missing, and a
    // finished removal would end in an error without a text.
    private static void LoadWhatIsStillNeeded()
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var open = new Queue<Assembly>([Assembly.GetExecutingAssembly()]);
        while (open.TryDequeue(out var assembly))
            foreach (var name in assembly.GetReferencedAssemblies())
                if (known.Add(name.FullName)) try { open.Enqueue(Assembly.Load(name)); } catch (Exception ex) when (ex is IOException or BadImageFormatException) { }
        NativeLibrary.TryLoad(Path.Combine(AppContext.BaseDirectory, "mscorrc.dll"), out _); // the runtime's own messages
    }
    // Returns false when the user declines to close the interface.
    private static bool CloseInstalledDesktop()
    {
        var all = DesktopProcesses();
        var installed = all.Where(process => {
            try { return string.Equals(Path.GetDirectoryName(process.MainModule?.FileName), InstallDirectory, StringComparison.OrdinalIgnoreCase); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
        }).ToArray();
        try {
            if (installed.Length == 0) return true;
            if (MessageBox.Show("xa sk5 介面仍在執行。\n要自動關閉介面並繼續解除安裝嗎？", "解除安裝 xa sk5", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return false;
            foreach (var process in installed) {
                try { if (!process.HasExited) { process.Kill(); process.WaitForExit(10000); } }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
            if (installed.Any(process => { try { return !process.HasExited; } catch (InvalidOperationException) { return false; } }))
                throw new InvalidOperationException("無法關閉 xa sk5 介面，請從系統匣結束後再解除安裝。");
            return true;
        }
        finally { foreach (var process in all) process.Dispose(); }
    }
    // Installer and updater staging folders hold program copies and settings backups for rollback;
    // without the program they are only used disk space. settings.dpapi itself stays. Up to 0.1.52 every uninstall
    // also left its folder of files that were in use at the time.
    private static void RemoveOwnFolders(string keep, params string[] prefixes)
    {
        string[] folders;
        try { folders = Directory.GetDirectories(DataDirectory); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
        foreach (string folder in folders) {
            string name = Path.GetFileName(folder);
            if (!prefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal) && Guid.TryParseExact(name[prefix.Length..], "N", out _)) || folder.Equals(keep, StringComparison.OrdinalIgnoreCase)) continue;
            // It may be removed at this moment by the command its uninstaller left running.
            try { if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) == 0) Directory.Delete(folder, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
    // Files this process (and a non-elevated parent waiting for it) still maps can only be deleted
    // after exit. A detached command retries for ten minutes; a reboot removes whatever is left.
    private static void EmptyTrashAfterExit(string trash)
    {
        foreach (string file in Directory.EnumerateFiles(trash)) MoveFileEx(file, null, MoveFileDelayUntilReboot);
        MoveFileEx(trash, null, MoveFileDelayUntilReboot);
        string ping = Path.Combine(Environment.SystemDirectory, "PING.EXE");
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe")) {
            Arguments = $"/d /q /s /c \"for /l %i in (1,1,300) do @(\"{ping}\" -n 3 127.0.0.1 >nul & rd /s /q \"{trash}\" 2>nul & if not exist \"{trash}\" exit /b 0)\"",
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Environment.SystemDirectory };
        try { Process.Start(start)?.Dispose(); } catch (System.ComponentModel.Win32Exception) { }
    }
    private static void RunWithProgress(string title, Action<Action<string>> work)
    {
        using var form = new Form { Text = title, FormBorderStyle = FormBorderStyle.FixedDialog, ControlBox = false, StartPosition = FormStartPosition.CenterScreen,
            ClientSize = new Size(440, 104), Font = new Font("Microsoft JhengHei UI", 10), Padding = new Padding(16), TopMost = true };
        var label = new Label { Dock = DockStyle.Top, Height = 40, Text = "準備中…" };
        var bar = new ProgressBar { Dock = DockStyle.Top, Height = 18, Style = ProgressBarStyle.Marquee };
        form.Controls.Add(bar); form.Controls.Add(label);
        Exception? failure = null;
        form.Shown += async (_, _) => {
            try { await Task.Run(() => work(text => { try { form.BeginInvoke(() => label.Text = text); } catch (InvalidOperationException) { } })); }
            catch (Exception ex) { failure = ex; }
            form.Close();
        };
        form.ShowDialog();
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
    }
    private const int MoveFileDelayUntilReboot = 4;
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool MoveFileEx(string existing, string? destination, int flags);
}
