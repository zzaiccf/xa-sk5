namespace WindowSocks.Core;

public static class SandboxLauncherState
{
    public const string LocalRunning = "本地網路執行中", FollowGlobalRunning = "跟隨全局代理執行中";
    public static bool RunningState(string state, SandboxInstanceProfile profile) =>
        profile.UseLocalNetwork ? state is LocalRunning or FollowGlobalRunning : state == "代理執行中";
    public static bool IsStarted(SandboxInstanceStatus status, SandboxInstanceProfile profile,
        Func<int, string> imagePath, Func<int, ProcessIdentity?> identity)
    {
        if (!RunningState(status.State, profile)) return false;
        if (status.LauncherStarted.HasValue) return status.LauncherStarted.Value;
        if (profile.UseLocalNetwork) return false; // Old services cannot acknowledge explicit local mode.
        // Legacy service has no acknowledgement field. Its verified members plus
        // an actual launcher/game executable form the fallback, never UI prose.
        return status.Network is not null && status.Processes.Any(p => {
            if (identity(p.Pid) != p) return false;
            string path = imagePath(p.Pid);
            return path.Length > 0 && (SandboxInstances.Within(path, profile.WorkingDirectory) || SandboxInstances.Within(path, profile.FileRoot));
        });
    }
}
