using System.Diagnostics;
using System.Security.Principal;
using WindowSocks.Core;
using WindowSocks.Service;
using Xunit;

namespace WindowSocks.Tests;

public sealed class BindingFirewallTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "WindowSocksTests", "binding-fw-" + Guid.NewGuid().ToString("N"));
    public BindingFirewallTests() => Directory.CreateDirectory(root);
    public void Dispose() { try { Directory.Delete(root, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }

    [Fact] public void KeepsOnlyFullyQualifiedProgramsOutsideWindowsAndXaSk5()
    {
        var images = BindingFirewall.Images([
            @"D:\Games\Game.exe", @"d:\games\GAME.EXE", @"D:\Games\..\Games\Launcher.exe",
            @"C:\Windows\System32\svchost.exe", @"C:\Windows\explorer.exe", @"C:\Program Files\WindowSocks\xa sk5.exe",
            @"Game.exe", @"\\server\share\game.exe", @"D:\Games\readme.txt", "", null
        ], @"C:\Windows", @"C:\Program Files\WindowSocks\");
        Assert.Equal([@"D:\Games\Game.exe", @"D:\Games\Launcher.exe"], images);
    }

    [Fact] public void BoundProgramStaysBlockedWhileTheServiceIsDownAndIsReleasedOnStop()
    {
        string directory = Path.Combine(root, "service"); Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "owner.sid"), WindowsIdentity.GetCurrent().User!.Value);
        string game = Path.Combine(root, "game", "game.exe"); Directory.CreateDirectory(Path.GetDirectoryName(game)!);
        File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), game);
        string system = Path.Combine(Environment.SystemDirectory, "ping.exe");
        using var process = Process.Start(new ProcessStartInfo(game) { Arguments = "-n 30 127.0.0.1", UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        try {
            var identity = LdPlayer.Identity(process.Id)!.Value;
            var proxy = new ProxyProfile { Host = "127.0.0.1", Port = 1080 };
            new ConfigStore(directory).Save(new SavedConfig { Proxies = [proxy], Bindings = [
                new() { TargetKey = $"pid:{identity.Pid}:{identity.CreatedFileTime}", ProxyId = proxy.Id, Kind = "Process", Path = game, Processes = [identity], Enabled = true },
                new() { TargetKey = "pid:4:1", ProxyId = proxy.Id, Kind = "Process", Path = system, Processes = [], Enabled = true }] });
            // A crashed run left another program in the persistent set.
            var firewall = new RecordingFirewall { Independent = [@"D:\Old\stale.exe"] };
            using (var controller = new Controller(directory, sandboxFirewall: firewall)) {
                Assert.Contains(game, firewall.Independent, StringComparer.OrdinalIgnoreCase);
                Assert.DoesNotContain(@"D:\Old\stale.exe", firewall.Independent);
                Assert.DoesNotContain(system, firewall.Independent, StringComparer.OrdinalIgnoreCase);
                Assert.Empty(firewall.Identity);
            }
            // Stopping the service is intentional: the program gets its normal network back.
            Assert.DoesNotContain(game, firewall.Independent, StringComparer.OrdinalIgnoreCase);
        } finally { if (!process.HasExited) process.Kill(); process.WaitForExit(); }
    }

    private sealed class RecordingFirewall : ISandboxFirewall
    {
        public string[] Identity = [], Independent = [];
        public void ReplaceImages(string[] images) { Identity = images; Independent = []; }
        public void ReplaceImages(string[] identityImages, string[] independentImages) { Identity = identityImages; Independent = independentImages; }
        public void AllowIndependentOnly() { }
        public void WithdrawPermit() { }
        public void AllowWhileHealthy() { }
        public SandboxFirewallStatus Inspect() => new(0, 0, "");
        public void Clear() { }
        public void Dispose() { }
    }
}
