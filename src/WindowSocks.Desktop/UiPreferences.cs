using System;
using System.IO;
using System.Text.Json;
using WindowSocks.Core;
namespace WindowSocks.Desktop;

// Per-user desktop preferences. Kept apart from the DPAPI proxy settings so a
// corrupt or missing file only resets layout, never proxies or rules.
public sealed class UiPreferences
{
    public double? Left { get; set; }
    public double? Top { get; set; }
    public double? Width { get; set; }
    public double? Height { get; set; }
    public bool Maximized { get; set; }
    public int LastPage { get; set; }
    public bool CloseToTray { get; set; }
    public bool CompactRows { get; set; }
    public bool NotifyProblems { get; set; } = true;
    public bool ColorInstanceWindows { get; set; } = true;
    // Pages a browser instance opens when started from xa sk5 (ticked ones, in order).
    public System.Collections.Generic.List<BrowserStartPage> BrowserStartPages { get; set; } = StartPages.Defaults();
    // Which defaults the saved list knows; 0 in files written up to 0.1.49.
    public int StartPagesRevision { get; set; }
    public int SandboxLaunchIntervalSeconds { get; set; } = 10;

    public const int MinLaunchInterval = 1, MaxLaunchInterval = 300;
    public static int ClampInterval(int seconds) => Math.Clamp(seconds, MinLaunchInterval, MaxLaunchInterval);

    private static readonly object Gate = new();
    private static UiPreferences? current;
    public static string FilePath { get; set; } = Path.Combine(UpdatePaths.UserData, "ui-preferences.json");
    public static UiPreferences Current { get { lock (Gate) return current ??= Load(); } }

    private static UiPreferences Load()
    {
        try {
            if (File.Exists(FilePath) && new FileInfo(FilePath).Length < 65536) {
                var loaded = JsonSerializer.Deserialize<UiPreferences>(File.ReadAllText(FilePath), Json.Options);
                if (loaded is not null) {
                    if (loaded.StartPagesRevision < StartPages.Revision) { loaded.BrowserStartPages = StartPages.Upgrade(loaded.BrowserStartPages); loaded.StartPagesRevision = StartPages.Revision; }
                    loaded.SandboxLaunchIntervalSeconds = ClampInterval(loaded.SandboxLaunchIntervalSeconds); return loaded;
                }
            }
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return new UiPreferences { StartPagesRevision = StartPages.Revision };
    }

    public void Save()
    {
        lock (Gate) {
            try {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                string temp = FilePath + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(this, Json.Options));
                File.Move(temp, FilePath, true);
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    // Test hook: forget the cached instance so the next read loads FilePath again.
    public static void Reset() { lock (Gate) current = null; }
}
