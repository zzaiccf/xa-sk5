using System.Text.Json;

namespace WindowSocks.Core;

// Kept: programs the instance still starts in its own, older version.
public sealed record SandboxGameUpdate(string[] Files, long Bytes)
{
    public string[] Kept { get; init; } = [];
    // Playing the original leaves newer logs, settings and pictures behind; those alone are no new version.
    public bool NewVersion => Files.Any(f => Path.GetExtension(f).ToLowerInvariant() is not (".log" or ".txt" or ".tmp" or ".dmp" or ".bak" or ".old" or ".ini" or ".cfg" or ".config" or ".xml" or ".json" or ".png" or ".jpg" or ".jpeg" or ".bmp" or ""));
    public string Size => Bytes >= 1L << 30 ? $"{Bytes / 1073741824d:0.0} GB" : $"{Math.Max(.1, Bytes / 1048576d):0.0} MB";
}

public static class SandboxPreparation
{
    public static void CheckCapacity(SandboxInstanceProfile[] profiles, CancellationToken ct)
    {
        var required = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var profile in profiles) {
            SandboxInstances.Validate(profile); ct.ThrowIfCancellationRequested();
            if (!File.Exists(profile.SourceLauncherPath)) throw new IOException("找不到原始遊戲啟動器。");
            if (File.Exists(Path.Combine(Path.GetDirectoryName(profile.WorkingDirectory)!, "prepared.json")) && File.Exists(profile.LauncherPath)) continue;
            string source = Path.GetDirectoryName(profile.SourceLauncherPath)!;
            if (SandboxInstances.Within(profile.WorkingDirectory, source) || SandboxInstances.Within(source, profile.WorkingDirectory)) throw new IOException("請選原始遊戲，不能選沙盒副本。");
            string drive = Path.GetPathRoot(profile.WorkingDirectory)!;
            required.TryAdd(drive, 2L * 1024 * 1024 * 1024);
            foreach (string file in SourceFiles(source)) {
                ct.ThrowIfCancellationRequested();
                string destination = Path.Combine(profile.WorkingDirectory, Path.GetRelativePath(source, file));
                var info = new FileInfo(file);
                if (!File.Exists(destination) || new FileInfo(destination).Length != info.Length || File.GetLastWriteTimeUtc(destination) != info.LastWriteTimeUtc)
                    required[drive] += info.Length;
            }
        }
        foreach (var (drive, bytes) in required) if (new DriveInfo(drive).AvailableFreeSpace < bytes)
            throw new IOException($"{drive} 空間不足，所選副本尚需約 {Math.Ceiling(bytes / 1073741824d)} GB（含預留空間）。");
    }
    public const int MaximumInstances = 10;
    public static void ForgetDraft(SandboxInstanceProfile profile, string? preparationDirectory = null)
    {
        string folder = preparationDirectory ?? Path.Combine(SandboxInstances.StorageRoot, "Preparation");
        string key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(profile.SourceLauncherPath).ToUpperInvariant())));
        string file = Path.Combine(folder, key + ".json");
        AppReleasePackage.RejectLinks(file);
        if (!File.Exists(file)) return;
        if (new FileInfo(file).Length > 128 * 1024) throw new IOException("準備紀錄過大，未修改。");
        var pending = JsonSerializer.Deserialize<SandboxInstanceProfile[]>(File.ReadAllText(file), Json.Options) ?? [];
        SandboxStorage.WriteJson(file, pending.Where(p => p.Id != profile.Id).ToArray());
    }
    public static void ValidateBatch(SandboxInstanceProfile[] profiles)
    {
        if (profiles.Length is < 1 or > MaximumInstances) throw new InvalidOperationException("請選擇 1–10 個沙盒實例。");
        var proxied = profiles.Where(p => !p.UseLocalNetwork).ToArray();
        if (profiles.Select(p => p.Id).Distinct().Count() != profiles.Length || proxied.Select(p => p.ProxyId).Distinct().Count() != proxied.Length)
            throw new InvalidOperationException("每個實例必須使用不同的身分與固定線路。");
        foreach (var profile in profiles) SandboxInstances.Validate(profile);
    }
    public static string NextName(string source, IEnumerable<string> names)
    {
        var used = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        string name = Path.GetFileName(Path.GetDirectoryName(source)) ?? "遊戲";
        if (name.Length > 78) name = name[..78];
        return Enumerable.Range(0, MaximumInstances).Select(i => name + " " + (char)('A' + i)).First(n => !used.Contains(n));
    }
    // Existing profiles stay first and retain identity; only additional draft slots are resumed.
    // The caller supplies lines in the displayed order, never in start/stop order.
    public static SandboxInstanceProfile[] Resume(string source, Guid[] proxies, SandboxInstanceProfile[] existing, string? preparationDirectory = null)
        => ResumeNetwork(source, proxies.Select(id => new SandboxNetworkChoice(id)).ToArray(), existing, preparationDirectory);
    public static SandboxInstanceProfile[] ResumeNetwork(string source, SandboxNetworkChoice[] choices, SandboxInstanceProfile[] existing, string? preparationDirectory = null, IEnumerable<SandboxInstanceProfile>? everyone = null, IEnumerable<BrowserInstanceProfile>? browsers = null)
    {
        source = Path.GetFullPath(source);
        var proxies = choices.Where(c => !c.UseLocalNetwork).Select(c => c.ProxyId).ToArray();
        if (choices.Length is < 1 or > MaximumInstances || choices.Any(c => c.UseLocalNetwork ? c.ProxyId != Guid.Empty : c.ProxyId == Guid.Empty) || proxies.Distinct().Count() != proxies.Length)
            throw new InvalidOperationException("請為 1–10 個實例選擇本地網路或不同的代理線路。");
        var saved = existing.Where(p => p.SourceLauncherPath.Equals(source, StringComparison.OrdinalIgnoreCase)).OrderBy(p => p.Name, StringComparer.Ordinal).ThenBy(p => p.Id).ToArray();
        if (saved.Length > choices.Length) throw new InvalidOperationException("已保存的實例不可在準備頁縮減，請到規則管理移除。");
        string folder = preparationDirectory ?? Path.Combine(SandboxInstances.StorageRoot, "Preparation"); Directory.CreateDirectory(folder);
        string key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(source).ToUpperInvariant())));
        string path = Path.Combine(folder, key + ".json");
        var pending = File.Exists(path) ? JsonSerializer.Deserialize<SandboxInstanceProfile[]>(File.ReadAllText(path), Json.Options) ?? [] : [];
        var combined = saved.ToList();
        foreach (var profile in pending) {
            if (combined.Count == choices.Length) break;
            if (profile.SourceLauncherPath.Equals(source, StringComparison.OrdinalIgnoreCase) && !combined.Any(p => p.Id == profile.Id || p.Name.Equals(profile.Name, StringComparison.OrdinalIgnoreCase)) &&
                !File.Exists(Path.Combine(Path.GetDirectoryName(profile.WorkingDirectory)!, "prepared.json"))) combined.Add(profile);
        }
        while (combined.Count < choices.Length) combined.Add(SandboxInstances.Create(NextName(source, combined.Select(p => p.Name)), source, choices[combined.Count].ProxyId));
        var result = combined.Select((p, i) => p with { ProxyId = choices[i].ProxyId, UseLocalNetwork = choices[i].UseLocalNetwork }).ToArray();
        // New instances get the first identification colour not used by any other sandbox or browser instance.
        var others = (everyone ?? existing).Where(p => result.All(r => r.Id != p.Id)).ToArray();
        var used = InstanceColors.For(others, browsers ?? []).Values.Concat(result.Where(p => p.ColorIndex >= 0).Select(p => p.ColorIndex)).ToList();
        for (int i = 0; i < result.Length; i++) if (result[i].ColorIndex < 0) { int color = InstanceColors.Next(used); used.Add(color); result[i] = result[i] with { ColorIndex = color }; }
        ValidateBatch(result);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(result, Json.Options)); File.Move(path + ".tmp", path, true);
        return result;
    }
    private static IEnumerable<string> SourceFiles(string source) =>
        Directory.EnumerateFiles(source, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false });
    // A cancelled copy leaves the old file in place; the time is set last, so a file without it is copied again.
    private static async Task CopyFile(FileInfo source, string destination, CancellationToken ct)
    {
        string temporary = destination + ".xa-copying";
        await using (var input = new FileStream(source.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, true))
        await using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 131072, true))
            await input.CopyToAsync(output, ct);
        File.Move(temporary, destination, true); File.SetLastWriteTimeUtc(destination, source.LastWriteTimeUtc);
    }
    private static bool Prepared(SandboxInstanceProfile profile) =>
        File.Exists(profile.SourceLauncherPath) && File.Exists(profile.LauncherPath) && File.Exists(Path.Combine(Path.GetDirectoryName(profile.WorkingDirectory)!, "prepared.json"));
    // Files the original game has newer than the copy, or has and the copy lacks. An instance keeps what it writes itself
    // in its Box folder, never in the copy, so replacing these files touches no settings or saved games of the instance.
    public static SandboxGameUpdate GameUpdate(SandboxInstanceProfile profile, CancellationToken ct)
    {
        SandboxInstances.Validate(profile);
        if (!Prepared(profile)) return new([], 0);
        string source = Path.GetDirectoryName(Path.GetFullPath(profile.SourceLauncherPath))!; var files = new List<string>(); long bytes = 0;
        foreach (string file in SourceFiles(source)) {
            ct.ThrowIfCancellationRequested();
            string relative = Path.GetRelativePath(source, file); var original = new FileInfo(file); var copy = new FileInfo(Path.Combine(profile.WorkingDirectory, relative));
            if (copy.Exists && original.LastWriteTimeUtc <= copy.LastWriteTimeUtc) continue;
            files.Add(relative); bytes += original.Length;
        }
        return new(files.ToArray(), bytes);
    }
    // Nothing is deleted. Cancelled halfway, the rest is still newer in the original and the next run continues there.
    public static async Task<SandboxGameUpdate> UpdateGame(SandboxInstanceProfile profile, IProgress<string>? progress, CancellationToken ct, string? storageRoot = null)
    {
        var update = GameUpdate(profile, ct); if (update.Files.Length == 0) return update;
        string source = Path.GetDirectoryName(Path.GetFullPath(profile.SourceLauncherPath))!;
        if (SandboxInstances.Within(profile.WorkingDirectory, source) || SandboxInstances.Within(source, profile.WorkingDirectory)) throw new InvalidOperationException("副本不可位於來源目錄內。");
        if (!SandboxInstances.Within(profile.WorkingDirectory, storageRoot ?? SandboxInstances.StorageRoot)) throw new InvalidOperationException("副本必須位於 xa sk5 專用沙盒目錄。");
        if (new DirectoryInfo(source).Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidOperationException("來源目錄不可使用重新解析點。");
        AppReleasePackage.RejectLinks(profile.WorkingDirectory);
        if (new DriveInfo(Path.GetPathRoot(profile.WorkingDirectory)!).AvailableFreeSpace < update.Bytes + 512L * 1024 * 1024)
            throw new IOException($"磁碟空間不足，同步需要約 {Math.Ceiling(update.Bytes / 1073741824d + .5)} GB。");
        long done = 0; int lastPercent = -1;
        foreach (string relative in update.Files) {
            ct.ThrowIfCancellationRequested(); var original = new FileInfo(Path.Combine(source, relative)); string destination = Path.Combine(profile.WorkingDirectory, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!); AppReleasePackage.RejectLinks(destination);
            await CopyFile(original, destination, ct).ConfigureAwait(false);
            done += original.Length; int percent = (int)(done * 100 / Math.Max(1, update.Bytes));
            if (percent != lastPercent) { lastPercent = percent; progress?.Report($"{profile.Name} · 同步 {percent}% · {Path.GetFileName(relative)}"); }
        }
        return update with { Kept = KeptByInstance(profile, update.Files) };
    }
    // A program the instance has changed itself lies in its Box folder and goes on hiding the new one in the copy.
    private static string[] KeptByInstance(SandboxInstanceProfile profile, string[] files)
    {
        string game = Path.GetFullPath(profile.WorkingDirectory), user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var layers = new List<string> { Path.Combine(profile.FileRoot, "drive", game[..1], game[3..]) };
        if (SandboxInstances.Within(game, user)) layers.Add(Path.Combine(profile.FileRoot, "user", "current", Path.GetRelativePath(user, game)));
        return files.Where(f => Path.GetExtension(f).ToLowerInvariant() is ".exe" or ".dll" && layers.Any(l => File.Exists(Path.Combine(l, f)))).ToArray();
    }
    public static Task Prepare(string sourceLauncher, SandboxInstanceProfile profile, IProgress<string>? progress, CancellationToken ct) =>
        SandboxConfiguration.Run(() => PrepareCore(sourceLauncher, profile, progress, ct), ct);
    private static async Task PrepareCore(string sourceLauncher, SandboxInstanceProfile profile, IProgress<string>? progress, CancellationToken ct)
    {
        SandboxInstances.Validate(profile);
        string source = Path.GetDirectoryName(Path.GetFullPath(sourceLauncher))!;
        if (!File.Exists(sourceLauncher) || SandboxInstances.Within(profile.WorkingDirectory, source) || SandboxInstances.Within(source, profile.WorkingDirectory))
            throw new InvalidOperationException("請選擇原始遊戲啟動器，副本不可位於來源目錄內。");
        if (!SandboxInstances.Within(profile.WorkingDirectory, SandboxInstances.StorageRoot) || !SandboxInstances.Within(profile.FileRoot, SandboxInstances.StorageRoot))
            throw new InvalidOperationException("副本必須位於 xa sk5 專用沙盒目錄。");
        if (new DirectoryInfo(source).Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidOperationException("來源目錄不可使用重新解析點。");
        AppReleasePackage.RejectLinks(profile.WorkingDirectory); AppReleasePackage.RejectLinks(profile.FileRoot);
        string instanceRoot = new SandboxStorage().InstanceRoot(profile);
        Directory.CreateDirectory(instanceRoot);
        SandboxStorage.WriteJson(Path.Combine(instanceRoot, "instance.json"), profile);
        string manifest = Path.Combine(Path.GetDirectoryName(profile.WorkingDirectory)!, "prepared.json");
        if (File.Exists(manifest) && File.Exists(profile.LauncherPath)) {
            progress?.Report(profile.Name + " · 保留已準備的副本與遊戲更新，套用設定…");
            await SandboxieRuntime.Configure(profile, ct, progress);
            await File.WriteAllTextAsync(manifest, JsonSerializer.Serialize(profile, Json.Options), ct);
            return;
        }
        var files = SourceFiles(source).ToArray();
        long total = files.Sum(f => new FileInfo(f).Length), done = 0; int lastPercent = -1;
        if (new DriveInfo(Path.GetPathRoot(profile.WorkingDirectory)!).AvailableFreeSpace < total + 2L * 1024 * 1024 * 1024 && !Directory.Exists(profile.WorkingDirectory))
            throw new IOException("磁碟空間不足，請至少預留遊戲大小加 2 GB。");
        foreach (string file in files) {
            ct.ThrowIfCancellationRequested(); var info = new FileInfo(file);
            string destination = Path.Combine(profile.WorkingDirectory, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            AppReleasePackage.RejectLinks(destination);
            if (!File.Exists(destination) || new FileInfo(destination).Length != info.Length || File.GetLastWriteTimeUtc(destination) != info.LastWriteTimeUtc)
                await CopyFile(info, destination, ct);
            done += info.Length; int percent = (int)(done * 100 / Math.Max(1, total));
            if (percent != lastPercent) { lastPercent = percent; progress?.Report($"{profile.Name} · 複製 {percent}% · {Path.GetFileName(file)}"); }
        }
        Directory.CreateDirectory(profile.FileRoot);
        if (File.Exists(manifest)) File.Copy(manifest, manifest + ".previous", true);
        await SandboxieRuntime.Configure(profile, ct, progress);
        await File.WriteAllTextAsync(manifest, JsonSerializer.Serialize(profile, Json.Options), ct);
    }
}
