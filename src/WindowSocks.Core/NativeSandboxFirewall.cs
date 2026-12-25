using System.ComponentModel;
using System.Runtime.InteropServices;

namespace WindowSocks.Core;

public sealed class NativeSandboxFirewall : ISandboxFirewall
{
    private const string Dll="WindowSocksNative.dll";
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl,CharSet=CharSet.Unicode)] private static extern uint Core_FirewallReplace(string paths);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl,CharSet=CharSet.Unicode)] private static extern uint Core_FirewallReplace2(string identityPaths,string independentPaths);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] private static extern uint Core_FirewallAllowIndependent();
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] private static extern uint Core_FirewallWithdraw();
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] private static extern uint Core_FirewallAllow();
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] private static extern uint Core_FirewallInspect(out uint blocks,out uint permits);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] private static extern uint Core_FirewallClear();
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl,CharSet=CharSet.Unicode)] private static extern uint Core_GlobalGuardSet(int lanDirect,string exemptPaths);
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] private static extern uint Core_GlobalGuardClear();
    [DllImport(Dll,CallingConvention=CallingConvention.Cdecl)] private static extern uint Core_GlobalGuardInspect(out uint rules,out uint leases);
    private static void Check(uint error){if(error!=0)throw new IOException($"WFP 防護操作失敗（0x{error:X8}）：{new Win32Exception(unchecked((int)error)).Message}");}
    public void ReplaceImages(string[] images)=>Check(Core_FirewallReplace(string.Join('\0',images)+"\0\0"));
    public void ReplaceImages(string[] identityImages,string[] independentImages)
    {
        try{Check(Core_FirewallReplace2(Pack(identityImages),Pack(independentImages)));}
        catch(EntryPointNotFoundException){ReplaceImages(identityImages.Concat(independentImages).ToArray());}
    }
    public void AllowIndependentOnly(){try{Check(Core_FirewallAllowIndependent());}catch(EntryPointNotFoundException){WithdrawPermit();}}
    private static string Pack(string[] images)=>string.Join('\0',images)+"\0\0";
    public void WithdrawPermit()=>Check(Core_FirewallWithdraw());
    public void AllowWhileHealthy()=>Check(Core_FirewallAllow());
    public SandboxFirewallStatus Inspect(){Check(Core_FirewallInspect(out uint blocks,out uint permits));return new(blocks,permits,"已知執行檔的 IPv4／IPv6 連入與連出；不涵蓋未列出的系統路徑程序與既有連線尾端封包。");}
    public void Clear()=>Check(Core_FirewallClear());
    public void GuardGlobal(bool lanDirect,string[] directImages)=>Check(Core_GlobalGuardSet(lanDirect?1:0,Pack(directImages)));
    public void ReleaseGlobal()=>Check(Core_GlobalGuardClear());
    public bool GlobalGuardPresent(){try{Check(Core_GlobalGuardInspect(out uint rules,out _));return rules>0;}catch(Exception ex) when(ex is IOException or EntryPointNotFoundException or DllNotFoundException){return false;}}
    public void Dispose()=>WithdrawPermit(); // Persistent blocks intentionally survive service exit.

    public static string[] DiscoverImages(IEnumerable<SandboxInstanceProfile> profiles)
    {
        var images=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var options=new EnumerationOptions{RecurseSubdirectories=true,IgnoreInaccessible=false,AttributesToSkip=FileAttributes.ReparsePoint};
        foreach(var profile in profiles){
            SandboxInstances.Validate(profile);
            foreach(var launcher in BrowserInstances.WithResolvedForms([Path.GetFullPath(profile.LauncherPath)],profile.WorkingDirectory))images.Add(launcher);
            foreach(var root in new[]{profile.WorkingDirectory,profile.FileRoot}.Distinct(StringComparer.OrdinalIgnoreCase)){
                if(!Directory.Exists(root))continue;
                if((File.GetAttributes(root)&FileAttributes.ReparsePoint)!=0)throw new IOException("WFP 保護目錄不可使用重新解析點。");
                // As written and, if the folder resolves elsewhere (moved with a junction), resolved: Windows
                // keys the process's network identity on the resolved path.
                foreach(var image in BrowserInstances.WithResolvedForms(Directory.EnumerateFiles(root,"*.exe",options).Select(Path.GetFullPath),root)){
                    images.Add(image);if(images.Count>8192)throw new IOException("沙盒執行檔超過 WFP 防護上限，未啟動遊戲。");
                }
            }
        }
        return images.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
