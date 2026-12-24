using System.Text.Json;

namespace WindowSocks.Core;

public sealed record UpdateReminderState(string? SkippedVersion);
public sealed record UpdateSourcePreference(string ManifestUrl);

// Asks about a newer release whenever the user opens xa sk5: at a start by hand, after a start with
// Windows (the --autostart launch) and when its window comes back from the tray. It only checks and
// asks; downloading and installing stay in the update window, after the user agrees.
public static class UpdateReminder
{
    public const string AutostartArgument = "--autostart";
    public const int NotesLimit = 1200;
    public static string StateFile => Path.Combine(UpdatePaths.UserData, "update-reminder.json");
    // Right after sign-in the network is often not up yet. A failed check is retried quietly;
    // after the last attempt the reminder waits until xa sk5 is opened again.
    public static readonly TimeSpan[] CheckDelays = [TimeSpan.FromSeconds(45), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5)];
    // Opened by hand: the user is there, so ask soon.
    public static readonly TimeSpan[] OpenedDelays = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(20), TimeSpan.FromMinutes(2)];
    // The window of a running copy may be opened many times a day: the source is asked again after ten
    // minutes, and the user about the same version again after four hours. A new start always asks.
    public static readonly TimeSpan LookAgain = TimeSpan.FromMinutes(10), AskAgain = TimeSpan.FromHours(4);

    public static bool IsAutostart(IEnumerable<string> arguments) => arguments.Contains(AutostartArgument, StringComparer.OrdinalIgnoreCase);

    // The release source the update window uses: the user's saved choice, the copy's bundled
    // update-source.json, or the official GitHub release.
    public static string ReadSource(string preferencesFile, string baseDirectory)
    {
        string file = File.Exists(preferencesFile) ? preferencesFile : Path.Combine(baseDirectory, "update-source.json");
        string source = File.Exists(file) ? JsonSerializer.Deserialize<UpdateSourcePreference>(File.ReadAllText(file), Json.Options)?.ManifestUrl ?? "" : ReleaseClient.DefaultSource;
        return source.Equals(ReleaseClient.LegacyDefaultSource, StringComparison.OrdinalIgnoreCase) ? ReleaseClient.DefaultSource : source;
    }

    // An unreadable state file never blocks a reminder.
    public static UpdateReminderState Read(string path)
    {
        try {
            if (!File.Exists(path) || new FileInfo(path).Length > 4096) return new(null);
            return JsonSerializer.Deserialize<UpdateReminderState>(File.ReadAllText(path), Json.Options) ?? new(null);
        } catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return new(null); }
    }

    public static void Skip(string path, string version)
    {
        _ = AppReleasePackage.ParseVersion(version);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(new UpdateReminderState(version), Json.Options));
    }

    // A skipped version stays quiet; any later release is recommended again.
    public static bool ShouldRecommend(AppRelease release, string current, UpdateReminderState state) =>
        AppReleasePackage.IsNewer(release.Version, current) && !release.Version.Equals(state.SkippedVersion, StringComparison.Ordinal);

    public static string Notes(string notes)
    {
        string text = (notes ?? "").Trim();
        return text.Length == 0 ? "（此版本沒有附更新說明）" : text.Length <= NotesLimit ? text : text[..NotesLimit].TrimEnd() + "…";
    }

    public static async Task<AppRelease?> CheckAsync(ReleaseClient client, Uri source, Func<TimeSpan, CancellationToken, Task> delay, CancellationToken ct, TimeSpan[]? delays = null)
    {
        foreach (var wait in delays ?? CheckDelays) {
            await delay(wait, ct);
            try { return await client.CheckAsync(source, ct); }
            // Offline, a timeout or a release still uploading: try again later.
            catch (Exception ex) when ((ex is HttpRequestException or IOException or InvalidDataException or TaskCanceledException) && !ct.IsCancellationRequested) { }
        }
        return null;
    }
}
