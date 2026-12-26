using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Windows;
using Microsoft.Win32;
using WindowSocks.Core;

namespace WindowSocks.Desktop;

public partial class GlobalProxyWindow : Window
{
    private readonly ObservableCollection<RemoteProgram> remotePrograms = new();
    public GlobalProxySettings? Settings { get; private set; }
    // serviceVersion / remoteBypassSupported are optional: when the caller passes them, the
    // tooltips name the exact background service needed instead of a generic hint.
    public GlobalProxyWindow(ProxyProfile[] profiles, GlobalProxySettings settings, ProbeResult[]? probes = null,
        string? serviceVersion = null, bool? remoteBypassSupported = null, Snapshot? state = null)
    {
        InitializeComponent(); EnableGlobalButton.Content = settings.Enabled ? "套用全局設定" : "啟用全局代理";
        WindowFit.Attach(this);
        HighContrastFallback.Note(ImpactNote, ImpactText); HighContrastFallback.Text(Error);
        var holders = state is null ? [] : NodeUse.Holders(state); var own = new System.Collections.Generic.HashSet<string> { "global" };
        var nodes = profiles.Select(p => new ProxyNodeDisplay(p, probes?.FirstOrDefault(result => result.ProxyId == p.Id)) { Use = NodeUse.For(holders, p.Id, "Global", own) }).ToArray();
        Proxy.ItemsSource = nodes;
        Proxy.SelectedItem = nodes.FirstOrDefault(p => p.Id == settings.ProxyId && (p.Usable || settings.Enabled)) ?? nodes.FirstOrDefault(p => p.Usable);
        VpnMode.IsChecked = settings.VpnMode; VpnMode.IsEnabled = settings.VpnMode || state?.SupportsVpnMode != false;
        if (!VpnMode.IsEnabled) VpnMode.ToolTip = "目前的背景服務沒有 VPN 模式，請更新或重新安裝。";
        if (state?.VpnBlocker is { Length: > 0 } blocker) VpnNote.Text = $"{blocker}，目前暫時使用原本的方式；不再需要時會自動回到 VPN 模式。";
        BypassLan.IsChecked = settings.BypassLan;
        BypassRemoteControl.IsChecked = settings.BypassRemoteControl;
        BypassRdHost.IsChecked = settings.RdHostDirect;
        string remote = "預設讓常用遠端程式及 Windows RDP 的 TCP／UDP 直接連線，避免代理繞路。指定程序代理或封鎖規則仍優先。";
        BypassRemoteControl.ToolTip = remoteBypassSupported == false ? remote + "\n" + UiText.ServiceVersionRequired("遠端控制直連", new Version(0, 1, 11), serviceVersion) : remote;
        foreach (var path in settings.RemoteControlExecutables) remotePrograms.Add(new(path));
        RemotePrograms.ItemsSource = remotePrograms;
    }
    private void AddRemoteProgram(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "遠端控制程式|*.exe", Multiselect = true };
        if (dialog.ShowDialog(this) != true) return;
        try {
            var paths = RemoteControlBypass.NormalizeCustom(remotePrograms.Select(p => p.Path).Concat(dialog.FileNames));
            remotePrograms.Clear(); foreach (var path in paths) remotePrograms.Add(new(path)); Error.Text = "";
        } catch (InvalidOperationException ex) { Error.Text = ex.Message; }
    }
    private void RemoveRemoteProgram(object sender, RoutedEventArgs e) { if (RemotePrograms.SelectedItem is RemoteProgram program) remotePrograms.Remove(program); }
    private void Confirm(object sender, RoutedEventArgs e)
    {
        if (Proxy.SelectedItem is not ProxyNodeDisplay p) { Error.Text = "請先選擇節點。"; return; }
        if (!p.Usable) { Error.Text = $"此節點已被{p.Use!.BlockedBy}使用，請選擇其他節點。"; return; }
        if (p.Profile.ExpiresOn is { } day && day <= DateOnly.FromDateTime(DateTime.Today)) {
            Error.Text = $"此節點已於 {day:yyyy-MM-dd} 到期，請選擇有效節點。"; return;
        }
        Settings = new() { Enabled = true, ProxyId = p.Id, VpnMode = VpnMode.IsChecked == true, BypassLan = BypassLan.IsChecked == true, BypassRemoteControl = BypassRemoteControl.IsChecked == true,
            BypassRdHost = BypassRdHost.IsChecked == true, RemoteControlExecutables = RemoteControlBypass.NormalizeCustom(remotePrograms.Select(program => program.Path)) };
        DialogResult = true;
    }
    public sealed record RemoteProgram(string Path) { public string Name => System.IO.Path.GetFileName(Path); }
}
