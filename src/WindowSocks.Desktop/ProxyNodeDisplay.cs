using System;
using WindowSocks.Core;

namespace WindowSocks.Desktop;

public sealed record ProxyNodeDisplay(ProxyProfile Profile, ProbeResult? Probe = null)
{
    public Guid Id => Profile.Id;
    public string Name => Profile.Name;
    public bool Verified => !string.IsNullOrWhiteSpace(Probe?.TcpExit);
    public string ExitIp => Verified ? Probe!.TcpExit! : "未驗證";
    public string Account => string.IsNullOrEmpty(Profile.Username) ? "免帳號" : Profile.Username;
    public string AccountPort => $"{Account}／{Profile.Port}";
    public string EntryIp => Profile.Host;
    public string Label => $"實際 IP：{ExitIp} · 連接帳號／連接端口：{AccountPort} · 連入 IP：{EntryIp}";
    // One label for every node picker. Unverified nodes show their entry address so
    // several unprobed nodes on the same account and port remain distinguishable.
    public string PickerLabel
    {
        get {
            string address = Verified ? Probe!.TcpExit! : Profile.Endpoint;
            return string.IsNullOrWhiteSpace(Name) ? address : $"{Name} · {address}";
        }
    }
    public static string PickerLabelFor(ProxyProfile profile, ProbeResult[]? probes)
    {
        ProbeResult? probe = null;
        if (probes is not null) foreach (var result in probes) if (result.ProxyId == profile.Id) { probe = result; break; }
        return new ProxyNodeDisplay(profile, probe).PickerLabel;
    }
    // Who else uses the node, where a picker says so.
    public NodeUse? Use { get; init; }
    public bool Usable => Use?.Usable != false;
    public string UseNote => Use?.Note ?? "";
    public override string ToString() => Label;
}
