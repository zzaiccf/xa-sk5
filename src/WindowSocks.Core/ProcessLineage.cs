namespace WindowSocks.Core;

/// <summary>Who really started a process, kept after the starter has exited.</summary>
/// <remarks>
/// A parent PID read later is not enough to group a launcher with its game: the program in between may
/// have exited, and a process may name another program as its parent. Entries use PID plus creation time,
/// so a reused PID never joins an unrelated group.
/// </remarks>
public sealed class ProcessLineage
{
    public const int Limit = 4096;
    // These start programs on behalf of others; what they start belongs to whoever the user opened.
    private static readonly string[] Brokers = ["explorer.exe", "svchost.exe", "services.exe", "sihost.exe", "RuntimeBroker.exe"];
    private readonly object gate = new();
    private readonly Dictionary<ProcessIdentity, ProcessIdentity[]> starters = [];
    private readonly Dictionary<int, ProcessIdentity> latest = [];
    private readonly Queue<ProcessIdentity> order = new();
    private readonly Func<int, ProcessIdentity?> live;
    private readonly Func<int, string> image;
    // Programs that just asked Explorer to open something for them, with the time they asked.
    private readonly Dictionary<ProcessIdentity, long> asked = [];
    private long recordingSince;
    /// <summary>File name of each program as it starts. Called while the record is locked; must return at once.</summary>
    public Action<string>? Started { get; set; }

    public ProcessLineage(Func<int, ProcessIdentity?>? live = null, Func<int, string>? image = null)
    { this.live = live ?? LdPlayer.Identity; this.image = image ?? ProcessCatalog.ImagePath; }

    /// <summary>Creation time from which every start is recorded; null while nothing is being recorded.</summary>
    public long? RecordingSince
    { get => Interlocked.Read(ref recordingSince) is > 0 and var since ? since : null; set => Interlocked.Exchange(ref recordingSince, value ?? 0); }

    private bool paused, resumeRecording;
    /// <summary>Recording a start asks the new program and its starter who they are. While nothing can need the answer (VPN
    /// mode) no program is asked; programs started meanwhile are then judged by their parent like those before the service.</summary>
    public bool Paused
    {
        get { lock (gate) return paused; }
        set {
            lock (gate) {
                if (paused == value) return;
                paused = value;
                if (value) { resumeRecording = RecordingSince is not null; RecordingSince = null; }
                else if (resumeRecording) RecordingSince = DateTime.UtcNow.ToFileTimeUtc();
            }
        }
    }

    /// <param name="recordedImage">File name from the start event; a short-lived program can no longer be asked.</param>
    public void Record(ProcessIdentity child, string recordedImage, params int[] starterPids)
    {
        lock (gate) {
            if (paused) return;
            var known = starterPids.Where(pid => pid > 4 && pid != child.Pid).Distinct().Select(pid => Starter(pid, child)).OfType<ProcessIdentity>().ToArray();
            string path = image(child.Pid);
            if (Path.GetFileName(recordedImage.Length > 0 ? recordedImage : path).Equals("explorer.exe", StringComparison.OrdinalIgnoreCase)) foreach (var by in known) asked[by] = child.CreatedFileTime;
            // "explorer.exe game.exe" hands the start over to the desktop. Only a program that asked for it moments
            // earlier and runs the same file counts; opening the program twice from the desktop leaves no such request.
            else if (known.Length == 0 && path.Length > 0) {
                foreach (var old in asked.Where(a => child.CreatedFileTime - a.Value > TimeSpan.FromSeconds(5).Ticks).Select(a => a.Key).ToArray()) asked.Remove(old);
                var requester = asked.Keys.Where(by => by.CreatedFileTime < child.CreatedFileTime && image(by.Pid).Equals(path, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (requester.Length == 1) { known = requester; asked.Remove(requester[0]); }
            }
            if (!starters.ContainsKey(child)) order.Enqueue(child);
            starters[child] = known; latest[child.Pid] = child;
            Started?.Invoke(Path.GetFileName(recordedImage.Length > 0 ? recordedImage : path));
            while (order.Count > Limit) {
                var old = order.Dequeue(); starters.Remove(old);
                if (latest.TryGetValue(old.Pid, out var current) && current == old) latest.Remove(old.Pid);
            }
        }
    }
    private ProcessIdentity? Starter(int pid, ProcessIdentity child)
    {
        ProcessIdentity? found = latest.TryGetValue(pid, out var recorded) && recorded.CreatedFileTime <= child.CreatedFileTime ? recorded : live(pid);
        if (found is not { } starter || starter.CreatedFileTime > child.CreatedFileTime) return null;
        return Brokers.Contains(Path.GetFileName(image(pid)), StringComparer.OrdinalIgnoreCase) ? null : starter;
    }
    public bool Knows(ProcessIdentity process) { lock (gate) return starters.ContainsKey(process); }

    /// <summary>True while a start that is certain to be recorded has not been delivered yet.</summary>
    public bool Pending(ProcessIdentity process, DateTimeOffset now) =>
        RecordingSince is { } since && process.CreatedFileTime > since && !Knows(process) &&
        now.UtcDateTime.ToFileTimeUtc() - process.CreatedFileTime < TimeSpan.FromSeconds(3).Ticks;

    public bool StartedBy(ProcessIdentity process, IReadOnlySet<ProcessIdentity> roots)
    {
        lock (gate) return Reaches(process, roots);
    }
    private bool Reaches(ProcessIdentity process, IReadOnlySet<ProcessIdentity> roots)
    {
        var visited = new HashSet<ProcessIdentity> { process }; var next = new Queue<ProcessIdentity>([process]);
        while (next.TryDequeue(out var current)) {
            if (!starters.TryGetValue(current, out var by)) continue;
            foreach (var starter in by) { if (roots.Contains(starter)) return true; if (visited.Add(starter)) next.Enqueue(starter); }
        }
        return false;
    }
    /// <summary>Everything recorded as started, directly or not, by one of the roots.</summary>
    public ProcessIdentity[] StartedFrom(IReadOnlySet<ProcessIdentity> roots)
    {
        lock (gate) return starters.Keys.Where(p => !roots.Contains(p) && Reaches(p, roots)).ToArray();
    }
}
