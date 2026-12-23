using WindowSocks.Core;
using Xunit;

namespace WindowSocks.Tests;

public sealed class ProcessLineageTests
{
    private const int Shell = 500, Broker = 600;
    private static ProcessIdentity P(int pid, long seconds) => new(pid, TimeSpan.FromSeconds(seconds).Ticks);
    private readonly Dictionary<int, string> images = new() { [Shell] = @"C:\Windows\explorer.exe", [Broker] = @"C:\Windows\System32\svchost.exe" };
    private readonly ProcessLineage lineage;
    public ProcessLineageTests() => lineage = new(pid => pid is Shell or Broker ? P(pid, 1) : null, pid => images.GetValueOrDefault(pid, @"C:\Game\Login.exe"));

    private void Record(ProcessIdentity child, params int[] by) => lineage.Record(child, "", by);

    [Fact] public void StarterIsFollowedThroughAProgramThatAlreadyExited()
    {
        images[20] = @"C:\Windows\System32\cmd.exe"; images[40] = @"C:\Game\Game.exe";
        Record(P(10, 100), Shell); Record(P(20, 101), 10, 10); Record(P(30, 102), 20, 20); Record(P(40, 103), 30, 30);
        Assert.True(lineage.StartedBy(P(30, 102), new HashSet<ProcessIdentity> { P(10, 100) }));
        Assert.Equal([P(20, 101), P(30, 102), P(40, 103)], lineage.StartedFrom(new HashSet<ProcessIdentity> { P(10, 100) }).OrderBy(p => p.Pid));
    }
    [Fact] public void RealStarterCountsWhenTheProcessNamesTheDesktopAsItsParent()
    {
        Record(P(10, 100), Shell); Record(P(30, 102), 10, Shell);
        Assert.True(lineage.StartedBy(P(30, 102), new HashSet<ProcessIdentity> { P(10, 100) }));
    }
    [Fact] public void OpeningTheSameLauncherTwiceStaysTwoGames()
    {
        Record(P(10, 100), Shell); Record(P(30, 101), Shell); Record(P(50, 102), Broker, Shell);
        foreach (var other in new[] { P(30, 101), P(50, 102) }) Assert.False(lineage.StartedBy(other, new HashSet<ProcessIdentity> { P(10, 100) }));
    }
    [Fact] public void LauncherThatAsksExplorerToReopenItselfIsOneGame()
    {
        images[25] = "";   // Explorer's helper has exited by the time its start is read; only the event still names it.
        Record(P(10, 100), Shell); Record(P(12, 100), Shell);
        lineage.Record(P(25, 101), @"\Device\HarddiskVolume3\Windows\explorer.exe", 10); Record(P(30, 102), Shell);
        Assert.True(lineage.StartedBy(P(30, 102), new HashSet<ProcessIdentity> { P(10, 100) }));
        // The request is used once; the next copy the user opens is separate.
        Record(P(35, 103), Shell); Assert.False(lineage.StartedBy(P(35, 103), new HashSet<ProcessIdentity> { P(10, 100), P(12, 100) }));
        // Asking for a folder does not claim a different program, or one opened much later.
        images[26] = @"C:\Windows\explorer.exe"; images[60] = @"C:\Other\App.exe";
        Record(P(26, 110), 10); Record(P(60, 111), Shell); Record(P(61, 120), Shell);
        Assert.False(lineage.StartedBy(P(60, 111), new HashSet<ProcessIdentity> { P(10, 100) })); Assert.False(lineage.StartedBy(P(61, 120), new HashSet<ProcessIdentity> { P(10, 100) }));
    }
    [Fact] public void ReusedPidDoesNotJoinAnOlderGroup()
    {
        Record(P(10, 100), Shell); Record(P(10, 200), Shell); Record(P(30, 201), 10);
        Assert.False(lineage.StartedBy(P(30, 201), new HashSet<ProcessIdentity> { P(10, 100) }));
        Assert.True(lineage.StartedBy(P(30, 201), new HashSet<ProcessIdentity> { P(10, 200) }));
        // A starter created after the process cannot have started it.
        Record(P(70, 50), 10); Assert.False(lineage.StartedBy(P(70, 50), new HashSet<ProcessIdentity> { P(10, 200) }));
    }
    [Fact] public void UndeliveredStartIsPendingOnlyBrieflyAndOnlyWhileRecording()
    {
        var now = DateTimeOffset.UtcNow; var fresh = new ProcessIdentity(30, now.AddSeconds(-1).UtcDateTime.ToFileTimeUtc());
        Assert.False(lineage.Pending(fresh, now));
        lineage.RecordingSince = now.AddMinutes(-1).UtcDateTime.ToFileTimeUtc();
        Assert.True(lineage.Pending(fresh, now)); Assert.False(lineage.Pending(fresh, now.AddSeconds(3)));
        Assert.False(lineage.Pending(new(31, now.AddMinutes(-2).UtcDateTime.ToFileTimeUtc()), now));
        Record(fresh, Shell); Assert.False(lineage.Pending(fresh, now));
        lineage.RecordingSince = null; Assert.Null(lineage.RecordingSince);
    }
    [Fact] public void HistoryIsBounded()
    {
        for (int i = 0; i <= ProcessLineage.Limit; i++) Record(P(1000 + i, 100 + i), Shell);
        Assert.False(lineage.Knows(P(1000, 100))); Assert.True(lineage.Knows(P(1000 + ProcessLineage.Limit, 100 + ProcessLineage.Limit)));
    }
    [Fact] public void FollowingSandboxesDoNotBlockOtherAssignments()
    {
        var node = new ProxyProfile(); var root = new ProcessIdentity(10, 100);
        InstanceBinding[] boxes = [new() { TargetKey = "sandbox:a", Kind = "Sandbox" }, new() { TargetKey = "sandbox:b", Kind = "Sandbox" }];
        var target = new TargetInstance("pid:10:100", "Login", "Process", @"C:\Game\Login.exe", -1, true, [root]);
        Assert.Equal(3, AssignmentPlanner.Prepare(boxes, [node], new([new(target, node.Id)])).Count);
        boxes[0].ProxyId = node.Id;
        Assert.Throws<InvalidOperationException>(() => AssignmentPlanner.Prepare(boxes, [node], new([new(target, node.Id)])));
    }
}
