using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace WindowSocks.Core;

// One browser instance = its own browser folder (distinct path, so the persistent WFP block and
// the engine's "@dir:" guard apply only to it), its own user-data directory and a fixed node.
// Folders live in the desktop user's own profile and are built by the desktop as that user; the
// LocalSystem service never reads, links, copies or re-permissions browser files.
public sealed record BrowserInstanceProfile
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "";
    public string Browser { get; init; } = "Chrome";
    public Guid ProxyId { get; init; }
    public bool Enabled { get; init; } = true;
    public string SourceDirectory { get; init; } = "";
    public string MirrorDirectory { get; init; } = "";
    public string MirroredVersion { get; init; } = "";
    // Window identification colour (InstanceColors.Palette index); -1 = not assigned yet.
    public int ColorIndex { get; init; } = -1;
    [JsonIgnore] public string TargetKey => BrowserInstances.KeyPrefix + Id.ToString("N");
    [JsonIgnore] public string ExecutablePath => Path.Combine(MirrorDirectory, BrowserCatalog.ExecutableName(Browser));
}
public sealed record BrowserInstall(string Browser, string Directory, string Executable, string Version)
{
    public string Label => $"{BrowserCatalog.DisplayName(Browser)} {Version}";
}
public sealed record BrowserInstanceStatus(Guid Id, bool Running, bool Preparing, bool MirrorReady, string SourceVersion, string State, string Detail)
{
    // The service has bound the running browser to the instance's node rule (traffic is proxied or blocked, never direct).
    public bool Bound { get; init; }
}
public sealed record BrowserSaveRequest(Guid? Id, string Name, string Browser, Guid ProxyId);
public sealed record BrowserRequest(Guid Id);
public sealed record BrowserMirrorReport(Guid Id, string Version, string SourceDirectory);
public sealed record BrowserProcessInfo(ProcessIdentity Identity, int ParentPid, string ImagePath);

public static class BrowserCatalog
{
    public static readonly string[] Kinds = ["Chrome", "Edge"];
    public static string ExecutableName(string browser) => browser switch { "Chrome" => "chrome.exe", "Edge" => "msedge.exe", _ => throw new InvalidOperationException("不支援的瀏覽器。") };
    public static string LibraryName(string browser) => browser == "Edge" ? "msedge.dll" : "chrome.dll";
    public static string DisplayName(string browser) => browser == "Edge" ? "Microsoft Edge" : "Google Chrome";
    public static string ShortName(string browser) => browser == "Edge" ? "Edge" : "Chrome";
    private static readonly Regex VersionFolder = new(@"^\d+\.\d+\.\d+\.\d+$", RegexOptions.CultureInvariant);
    public static bool IsVersionFolder(string name) => VersionFolder.IsMatch(name);

    // The version folder the installed executable runs. During an update Chrome keeps the old and
    // the new folder side by side; the executable's own file version decides.
    public static string CurrentVersion(string directory, string browser)
    {
        if (!Directory.Exists(directory)) return "";
        var versions = Directory.EnumerateDirectories(directory).Select(Path.GetFileName).OfType<string>()
            .Where(name => IsVersionFolder(name) && File.Exists(Path.Combine(directory, name, LibraryName(browser)))).ToArray();
        if (versions.Length == 0) return "";
        string? fileVersion = null;
        try { fileVersion = FileVersionInfo.GetVersionInfo(Path.Combine(directory, ExecutableName(browser))).FileVersion?.Trim(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (fileVersion is not null && versions.Contains(fileVersion)) return fileVersion;
        return versions.OrderByDescending(Version.Parse).First();
    }

    // Installed browsers visible to the current (desktop) user.
    public static BrowserInstall[] Detect(string? localAppData = null)
    {
        var candidates = new List<(string Browser, string Executable)>();
        foreach (var browser in Kinds) {
            string exe = ExecutableName(browser);
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
                foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
                    try {
                        using var root = RegistryKey.OpenBaseKey(hive, view);
                        using var key = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + exe);
                        if (key?.GetValue(null) is string path && path.Trim('"').Length > 0) candidates.Add((browser, path.Trim('"')));
                    } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
            string vendor = browser == "Edge" ? Path.Combine("Microsoft", "Edge") : Path.Combine("Google", "Chrome");
            foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), localAppData ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) })
                if (root.Length > 0) candidates.Add((browser, Path.Combine(root, vendor, "Application", exe)));
        }
        var found = new List<BrowserInstall>();
        foreach (var (browser, executable) in candidates) {
            try {
                if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable)) continue;
                if (!Path.GetFileName(executable).Equals(ExecutableName(browser), StringComparison.OrdinalIgnoreCase)) continue;
                string directory = Path.GetDirectoryName(Path.GetFullPath(executable))!;
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) continue;
                string version = CurrentVersion(directory, browser);
                if (version.Length > 0 && !found.Any(f => f.Directory.Equals(directory, StringComparison.OrdinalIgnoreCase)))
                    found.Add(new(browser, directory, Path.Combine(directory, ExecutableName(browser)), version));
            } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        return found.ToArray();
    }
}

public static class BrowserInstances
{
    public const string KeyPrefix = "browser:";
    public const int MaximumInstances = 10;
    public const string ManifestName = "xa-sk5-mirror.json";
    // <user LocalAppData>\WindowSocks\Browsers\<id>\{Application, Profile}
    public static string MirrorRoot(string localAppData) => Path.Combine(localAppData, "WindowSocks", "Browsers");
    public static string MirrorFor(string localAppData, Guid id) => Path.Combine(MirrorRoot(localAppData), id.ToString("N"), "Application");
    public static string CurrentUserRoot => MirrorRoot(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
    // Per-user browser data (cookies, logins, extensions).
    public static string ProfileDirectory(Guid id) => Path.Combine(CurrentUserRoot, id.ToString("N"), "Profile");
    // Start pages are appended as tabs in order; only canonical http(s) URLs (StartPages.Normalize) are passed.
    public static string LaunchArguments(Guid id, IEnumerable<string>? startPages = null) => $"--user-data-dir=\"{ProfileDirectory(id)}\" --no-first-run --no-default-browser-check" +
        string.Concat((startPages ?? []).Select(StartPages.Normalize).Select(url => " \"" + url + "\""));
    public static bool Within(string path, string root) => SandboxInstances.Within(path, root);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern uint GetFinalPathNameByHandleW(Microsoft.Win32.SafeHandles.SafeFileHandle file, System.Text.StringBuilder path, uint length, uint flags);
    // The path Windows reports for processes started inside this folder (junctions and moved
    // profiles resolved), or null if the folder does not exist.
    public static string? FinalDirectory(string path)
    {
        using var handle = CreateFileW(path, 0, 7, 0, 3, 0x02000000, 0); // any share, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS
        if (handle.IsInvalid) return null;
        var buffer = new System.Text.StringBuilder(32768);
        uint length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        if (length == 0 || length >= buffer.Capacity) return null;
        string final = buffer.ToString();
        return final.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ? @"\\" + final[8..] : final.StartsWith(@"\\?\", StringComparison.Ordinal) ? final[4..] : final;
    }
    // NT device path ("\Device\HarddiskVolumeN\...") of a folder after resolving junctions, symlinks and
    // mount points, or null. Used once when an image list is verified; never re-resolved later.
    public static string? FinalNtDirectory(string path)
    {
        using var handle = CreateFileW(path, 0, 7, 0, 3, 0x02000000, 0);
        if (handle.IsInvalid) return null;
        var buffer = new System.Text.StringBuilder(32768);
        uint length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 2); // VOLUME_NAME_NT
        return length == 0 || length >= buffer.Capacity ? null : buffer.ToString();
    }
    // Each image as written plus, when its folder resolves elsewhere, the resolved NT form: Windows keys
    // a process's network identity on the resolved path, so both strings go to the firewall.
    public static IEnumerable<string> WithResolvedForms(IEnumerable<string> images, string root)
    {
        string? resolved = FinalNtDirectory(root);
        foreach (var image in images) {
            yield return image;
            if (resolved is not null && Within(image, root)) yield return Path.Combine(resolved, Path.GetRelativePath(root, image));
        }
    }
    // Process images under the final (resolved) folder are reported under the configured folder.
    public static BrowserProcessInfo[] UnderMirror(IEnumerable<BrowserProcessInfo> processes, string mirror, string? finalMirror) =>
        finalMirror is null || finalMirror.Equals(mirror, StringComparison.OrdinalIgnoreCase) ? processes.ToArray()
            : processes.Select(p => Within(p.ImagePath, finalMirror) ? p with { ImagePath = Path.Combine(mirror, Path.GetRelativePath(finalMirror, p.ImagePath)) } : p).ToArray();

    public static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 40 || name.Any(char.IsControl) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidOperationException("實例名稱請輸入 1–40 個字，不可包含 \\ / : * ? \" < > | 等符號。");
    }
    public static void Validate(BrowserInstanceProfile profile, string localAppData)
    {
        if (!BrowserCatalog.Kinds.Contains(profile.Browser)) throw new InvalidOperationException("不支援的瀏覽器。");
        ValidateName(profile.Name);
        if (!Path.GetFullPath(profile.MirrorDirectory).Equals(MirrorFor(localAppData, profile.Id), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("瀏覽器實例資料夾不在 xa sk5 管理範圍內。");
    }
    public static string NextName(string browser, IEnumerable<string> used)
    {
        var taken = used.ToHashSet(StringComparer.OrdinalIgnoreCase);
        string prefix = BrowserCatalog.ShortName(browser);
        return Enumerable.Range(0, 26).Select(i => $"{prefix} {(char)('A' + i)}").FirstOrDefault(n => !taken.Contains(n)) ?? $"{prefix} {Guid.NewGuid().ToString("N")[..4]}";
    }

    public static BrowserProcessInfo[] Members(IEnumerable<BrowserProcessInfo> processes, string mirror) =>
        processes.Where(p => p.ImagePath.Length > 0 && Within(p.ImagePath, mirror)).ToArray();
    // Roots are members whose parent is not itself a member of the same instance (the browser
    // process). Children inherit the route from a root through the engine's process-tree rule.
    public static ProcessIdentity[] Roots(IEnumerable<BrowserProcessInfo> processes, string mirror)
    {
        var members = Members(processes, mirror);
        var byPid = members.ToDictionary(p => p.Identity.Pid);
        return members.Where(p => !(byPid.TryGetValue(p.ParentPid, out var parent) && parent.Identity.CreatedFileTime <= p.Identity.CreatedFileTime && parent.Identity.Pid != p.Identity.Pid))
            .Select(p => p.Identity).OrderBy(p => p.Pid).ToArray();
    }

    // Executables protected by the persistent WFP block. Reparse points anywhere from the instance
    // folder down are refused, so a link cannot pull another program's path into the list.
    public static string[] Images(string mirror)
    {
        if (!Directory.Exists(mirror)) return [];
        foreach (var dir in new[] { mirror, Path.GetDirectoryName(mirror)!, Path.GetDirectoryName(Path.GetDirectoryName(mirror)!)! })
            if (Directory.Exists(dir) && (File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) throw new IOException("瀏覽器實例資料夾不可使用重新解析點。");
        var images = new List<string>();
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var image in Directory.EnumerateFiles(mirror, "*.exe", options)) {
            images.Add(Path.GetFullPath(image));
            if (images.Count > 1024) throw new IOException("瀏覽器執行檔超過 WFP 防護上限。");
        }
        return images.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }
    // Firewall form of Images(): adds the resolved NT path of each image when the folder resolves elsewhere.
    public static string[] FirewallImages(string mirror) =>
        WithResolvedForms(Images(mirror), mirror).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();

    // Chromium keeps the secure-DNS choice in "Local State". New instances default to DNS over HTTPS,
    // so lookups travel inside the node's connection instead of through the system resolver.
    // An existing choice (the user changed it in settings) is never overwritten.
    public const string SecureDnsTemplate = "https://cloudflare-dns.com/dns-query";
    public static bool EnsureSecureDns(string profileDirectory)
    {
        Directory.CreateDirectory(profileDirectory);
        string path = Path.Combine(profileDirectory, "Local State");
        JsonObject root;
        try {
            if (!File.Exists(path)) root = new();
            else if (new FileInfo(path).Length > 16 * 1024 * 1024 || JsonNode.Parse(File.ReadAllText(path)) is not JsonObject parsed) return false;
            else root = parsed;
            if (root["dns_over_https"] is JsonObject existing && existing["mode"] is not null) return false;
        } catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException) { return false; } // never replace a file that cannot be read back
        JsonObject dns;
        try { dns = root["dns_over_https"] as JsonObject ?? new JsonObject(); } catch (InvalidOperationException) { return false; }
        dns["mode"] = "secure"; dns["templates"] = SecureDnsTemplate;
        root["dns_over_https"] = dns;
        string temp = path + ".xa-sk5.tmp";
        File.WriteAllText(temp, root.ToJsonString());
        File.Move(temp, path, true);
        return true;
    }
}

public static class BrowserMirror
{
    private sealed record Manifest(string Browser, string Source, string Version, DateTimeOffset Built, int Linked, int Copied);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool CreateHardLinkW(string fileName, string existingFileName, nint securityAttributes);

    public static string Version(string mirror)
    {
        try {
            string path = Path.Combine(mirror, BrowserInstances.ManifestName);
            if (!File.Exists(path) || new FileInfo(path).Length > 65536) return "";
            return JsonSerializer.Deserialize<Manifest>(File.ReadAllText(path), Json.Options)?.Version ?? "";
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return ""; }
    }
    public static bool IsCurrent(string mirror, string browser, string version) =>
        version.Length > 0 && Version(mirror) == version && File.Exists(Path.Combine(mirror, BrowserCatalog.ExecutableName(browser)));

    // Runs as the desktop user: it can only link or copy what that user can already read, and the
    // source files' permissions are never touched. Hard links when allowed (no extra disk space),
    // otherwise copies. Built beside the final folder, then swapped in.
    public static (int Linked, int Copied) Build(string browser, string source, string version, string mirror, string root, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (!BrowserInstances.Within(mirror, root)) throw new InvalidOperationException("瀏覽器實例資料夾不在 xa sk5 管理範圍內。");
        if (!File.Exists(Path.Combine(source, BrowserCatalog.ExecutableName(browser))) || !Directory.Exists(Path.Combine(source, version)))
            throw new IOException($"找不到 {BrowserCatalog.DisplayName(browser)} {version}，請重新開啟視窗再試。");
        string parent = Path.GetDirectoryName(mirror)!;
        Directory.CreateDirectory(parent);
        string staging = mirror + ".building-" + Guid.NewGuid().ToString("N")[..8];
        int linked = 0, copied = 0;
        try {
            Directory.CreateDirectory(staging);
            void CopyTree(string from, string to, bool top) {
                foreach (var dir in Directory.EnumerateDirectories(from)) {
                    ct.ThrowIfCancellationRequested();
                    var name = Path.GetFileName(dir);
                    if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;
                    // Only the version the executable runs; an update's leftover folder is skipped.
                    if (top && BrowserCatalog.IsVersionFolder(name) && name != version) continue;
                    var target = Path.Combine(to, name); Directory.CreateDirectory(target); CopyTree(dir, target, false);
                }
                foreach (var file in Directory.EnumerateFiles(from)) {
                    ct.ThrowIfCancellationRequested();
                    if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                    var target = Path.Combine(to, Path.GetFileName(file));
                    if (CreateHardLinkW(target, file, 0)) linked++;
                    else { File.Copy(file, target, true); copied++; }
                    if ((linked + copied) % 100 == 0) progress?.Report($"正在建立瀏覽器實例資料夾…（{linked + copied} 個檔案）");
                }
            }
            CopyTree(source, staging, true);
            File.WriteAllText(Path.Combine(staging, BrowserInstances.ManifestName), JsonSerializer.Serialize(new Manifest(browser, source, version, DateTimeOffset.UtcNow, linked, copied), Json.Options));
            if (Directory.Exists(mirror)) {
                string retired = mirror + ".old-" + Guid.NewGuid().ToString("N")[..8];
                Directory.Move(mirror, retired);
                TryDelete(retired);
            }
            Directory.Move(staging, mirror);
            return (linked, copied);
        } catch { TryDelete(staging); throw; }
    }
    // Leftovers from an interrupted build, or an old folder that was still in use. Never the live folder.
    public static void CleanLeftovers(string mirror)
    {
        string parent = Path.GetDirectoryName(mirror)!, name = Path.GetFileName(mirror);
        if (!Directory.Exists(parent)) return;
        foreach (var pattern in new[] { name + ".building-*", name + ".old-*" })
            foreach (var dir in Directory.EnumerateDirectories(parent, pattern))
                if (!Path.GetFileName(dir).Equals(name, StringComparison.OrdinalIgnoreCase)) TryDelete(dir);
    }
    // Deletes the instance's browser folder (and optionally its user data). Throws if anything remains,
    // so the instance keeps its guard and WFP block until the files are really gone.
    public static void DeleteInstance(string mirror, string root, bool deleteData)
    {
        if (!BrowserInstances.Within(mirror, root)) throw new InvalidOperationException("瀏覽器實例資料夾不在 xa sk5 管理範圍內。");
        string instance = Path.GetDirectoryName(mirror)!;
        if (Directory.Exists(mirror)) Directory.Delete(mirror, true);
        CleanLeftovers(mirror);
        if (deleteData && Directory.Exists(instance)) Directory.Delete(instance, true);
        if (Directory.Exists(mirror) || Directory.Exists(instance) && Directory.EnumerateDirectories(instance, Path.GetFileName(mirror) + "*").Any())
            throw new IOException("瀏覽器實例資料夾仍有檔案在使用中，請關閉相關程式後再移除。");
    }
    private static void TryDelete(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

public static class BrowserProcesses
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size, Usage, ProcessId; public nint DefaultHeapId; public uint ModuleId, Threads, ParentProcessId; public int PriorityClassBase; public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExeFile;
    }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint CreateToolhelp32Snapshot(uint flags, uint processId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool Process32FirstW(nint snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool Process32NextW(nint snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);

    // One process snapshot; only chrome.exe / msedge.exe are opened for their image path.
    public static BrowserProcessInfo[] Scan()
    {
        var matches = new List<(int Pid, int Parent)>();
        nint snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot == -1 || snapshot == 0) return [];
        try {
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
            for (bool more = Process32FirstW(snapshot, ref entry); more; more = Process32NextW(snapshot, ref entry))
                if (entry.ExeFile.Equals("chrome.exe", StringComparison.OrdinalIgnoreCase) || entry.ExeFile.Equals("msedge.exe", StringComparison.OrdinalIgnoreCase))
                    matches.Add(((int)entry.ProcessId, (int)entry.ParentProcessId));
        } finally { CloseHandle(snapshot); }
        var result = new List<BrowserProcessInfo>();
        foreach (var (pid, parent) in matches) {
            if (LdPlayer.Identity(pid) is not { } identity) continue;
            string path = ProcessCatalog.ImagePath(pid); if (path.Length == 0) continue;
            result.Add(new(identity, parent, path));
        }
        return result.ToArray();
    }
}
