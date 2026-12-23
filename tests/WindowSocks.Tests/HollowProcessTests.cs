using System.Runtime.InteropServices;
using WindowSocks.Core;
using Xunit;

namespace WindowSocks.Tests;

public sealed class HollowProcessTests
{
    [DllImport("ntdll.dll")] private static extern int NtCreateProcessEx(out nint process, uint access, nint attributes, nint parent, uint flags, nint section, nint debugPort, nint token, uint reserved);
    [DllImport("kernel32.dll")] private static extern nint GetCurrentProcess();
    [DllImport("kernel32.dll")] private static extern int GetProcessId(nint process);
    [DllImport("kernel32.dll")] private static extern bool TerminateProcess(nint process, uint code);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);

    // The same shape as the copies the user's game leaves behind: listed by Windows, never ended, no thread.
    [Fact]
    public async Task CopyWithoutAnyThreadIsNotARunningProgram()
    {
        Assert.Equal(0, NtCreateProcessEx(out nint copy, 0x1FFFFF, 0, GetCurrentProcess(), 0, 0, 0, 0, 0));
        try {
            int pid = GetProcessId(copy);
            using (var listed = System.Diagnostics.Process.GetProcessById(pid)) Assert.False(listed.HasExited);
            await Task.Delay(ProcessCatalog.HollowAfter + TimeSpan.FromMilliseconds(400));
            Assert.Null(LdPlayer.Identity(pid));
            Assert.DoesNotContain(ProcessCatalog.List(), t => t.Processes.Any(p => p.Pid == pid));
        } finally { TerminateProcess(copy, 0); CloseHandle(copy); }
    }

    [Fact]
    public void RunningProgramsStayRecognised()
    {
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        Assert.NotNull(LdPlayer.Identity(self.Id));
        Assert.False(ProcessCatalog.IsHollow(self.Id, DateTime.UtcNow.AddMinutes(-1)));
        Assert.True(ProcessCatalog.Parents().ContainsKey(self.Id));
    }
}
