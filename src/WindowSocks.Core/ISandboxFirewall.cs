namespace WindowSocks.Core;

public sealed record SandboxFirewallStatus(uint Blocks, uint Permits, string Detail);
public interface ISandboxFirewall : IDisposable
{
    void ReplaceImages(string[] images);
    // identityImages are permitted only with verified Sandboxie identity; independentImages (browser
    // instances) whenever capture is healthy. Older firewalls treat both as one identity-gated set.
    void ReplaceImages(string[] identityImages, string[] independentImages) => ReplaceImages(identityImages.Concat(independentImages).ToArray());
    // Sandboxie identity could not be verified: keep only identity-independent permits.
    void AllowIndependentOnly() => WithdrawPermit();
    void WithdrawPermit();
    void AllowWhileHealthy();
    SandboxFirewallStatus Inspect();
    void Clear();
}
