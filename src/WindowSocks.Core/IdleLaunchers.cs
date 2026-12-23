namespace WindowSocks.Core;

/// <summary>Recognises a launcher that stays in the background after its game was closed.</summary>
/// <remarks>
/// Some launchers never exit. Counting one as a window would show a second row for a single game and keep the
/// node's place, so the next game could not be assigned. The launcher itself stays bound to its node.
/// </remarks>
public static class IdleLaunchers
{
    public static readonly TimeSpan AfterGame = TimeSpan.FromSeconds(5), NeverStarted = TimeSpan.FromMinutes(3), ShortestGame = TimeSpan.FromSeconds(30);
    /// <summary>Only an automatic group whose launcher is alone can be idle; a manual assignment is always kept.</summary>
    public static bool Candidate(InstanceBinding b) => b is { AutoManaged: true, Kind: "Process", IncludeChildren: true } && (b.Descendants.Length == 0 || b.OnlyWebHelpers);
    /// <summary>
    /// The embedded page of a launcher. Launchers opened later share the one of the first launcher, which therefore
    /// keeps running after its own game was closed. It stays proxied with its launcher but is never a game.
    /// </summary>
    public static bool WebHelper(string image) => Path.GetFileName(image).Equals("msedgewebview2.exe", StringComparison.OrdinalIgnoreCase);

    /// <param name="gameEnded">When the last game of this launcher ended; null when none was seen.</param>
    /// <param name="windowless">Confirmed that the launcher shows no window. One that does may still start a game.</param>
    public static bool IsIdle(InstanceBinding b, bool windowless, DateTimeOffset? gameEnded, DateTimeOffset now)
    {
        if (!Candidate(b) || !windowless || b.Processes.Length == 0) return false;
        return gameEnded is { } ended ? now - ended >= AfterGame
            : now.UtcDateTime.ToFileTimeUtc() - b.Processes.Max(p => p.CreatedFileTime) >= NeverStarted.Ticks;
    }
    /// <summary>True when what just ended ran long enough to be the game, not a helper of the launcher.</summary>
    public static bool WasGame(IEnumerable<ProcessIdentity> ended, DateTimeOffset now) =>
        ended.Any(p => now.UtcDateTime.ToFileTimeUtc() - p.CreatedFileTime >= ShortestGame.Ticks);
}
