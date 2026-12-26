// The global proxy as an ordinary VPN: one visible network adapter and the routes that lead to it. Programs are neither
// captured nor opened. This part knows the computer's networks; VpnCapture.h carries the packets.
#include <netioapi.h>
#include <iptypes.h>
namespace vpn {
static std::atomic<bool> running{false};         // the adapter, not WinDivert, is where packets come from
static std::atomic<uint64_t> adapterLuid{0};     // NET_LUID while the adapter exists
static std::atomic<uint32_t> address{0},peer{0}; // the adapter's own address; what relay and DNS answer under
static std::atomic<bool> lanDirect{true},routed{false};
static std::atomic<uint64_t> dnsOverTcpAnswers{0};
constexpr uint32_t adapterPrefix=30;
// Recognises the routes this program added on a real interface, also those of a run that was killed.
constexpr ULONG lanRouteMetric=4091;

// ---- The networks outside the adapter ----
struct OutsideRoute { uint32_t network=0,mask=0,gateway=0,index=0,metric=0;uint8_t length=0;uint64_t luid=0; };
static std::shared_mutex networkMutex;
static std::vector<OutsideRoute> outsideRoutes; // longest prefix first, then the metric Windows would use
static std::vector<uint32_t> outsideDns;        // of the interface that leads to the internet
static uint32_t prefixMask(uint8_t length){return length?htonl(0xffffffffu<<(32-length)):0;}
static const OutsideRoute* bestRouteLocked(uint32_t destination) {
    for(const auto& r:outsideRoutes)if((destination&r.mask)==r.network)return &r;
    return nullptr;
}
static void readNetworks() {
    MIB_IPFORWARD_TABLE2* table=nullptr;if(GetIpForwardTable2(AF_INET,&table)!=NO_ERROR||!table)return;
    std::vector<OutsideRoute> next;std::map<uint64_t,std::pair<bool,uint32_t>> interfaces;
    for(ULONG i=0;i<table->NumEntries;i++) {
        const auto& row=table->Table[i];const uint64_t luid=row.InterfaceLuid.Value;
        if(luid==adapterLuid.load()||row.InterfaceLuid.Info.IfType==IF_TYPE_SOFTWARE_LOOPBACK||row.DestinationPrefix.PrefixLength>32)continue;
        auto known=interfaces.find(luid);
        if(known==interfaces.end()) {
            MIB_IPINTERFACE_ROW entry;InitializeIpInterfaceEntry(&entry);entry.Family=AF_INET;entry.InterfaceLuid.Value=luid;
            const bool ok=GetIpInterfaceEntry(&entry)==NO_ERROR&&entry.Connected;
            known=interfaces.emplace(luid,std::make_pair(ok,ok?(uint32_t)entry.Metric:0u)).first;
        }
        if(!known->second.first)continue;
        const uint8_t length=row.DestinationPrefix.PrefixLength;const uint32_t mask=prefixMask(length);
        next.push_back({row.DestinationPrefix.Prefix.Ipv4.sin_addr.s_addr&mask,mask,row.NextHop.Ipv4.sin_addr.s_addr,row.InterfaceIndex,row.Metric+known->second.second,length,luid});
    }
    FreeMibTable(table);
    std::stable_sort(next.begin(),next.end(),[](const auto& a,const auto& b){return a.length!=b.length?a.length>b.length:a.metric<b.metric;});
    // Name servers of the interface to the internet, for the few names that must not depend on the node.
    std::vector<uint32_t> servers;uint32_t internet=0;for(const auto& r:next)if(!r.length){internet=r.index;break;}
    if(internet) {
        ULONG size=32768;std::vector<uint8_t> buffer;ULONG rc=ERROR_BUFFER_OVERFLOW;
        for(int i=0;i<3&&rc==ERROR_BUFFER_OVERFLOW;i++){buffer.resize(size);rc=GetAdaptersAddresses(AF_INET,GAA_FLAG_SKIP_ANYCAST|GAA_FLAG_SKIP_MULTICAST|GAA_FLAG_SKIP_FRIENDLY_NAME,nullptr,(IP_ADAPTER_ADDRESSES*)buffer.data(),&size);}
        if(rc==NO_ERROR)for(auto* a=(IP_ADAPTER_ADDRESSES*)buffer.data();a;a=a->Next)if(a->IfIndex==internet)
            for(auto* d=a->FirstDnsServerAddress;d;d=d->Next)if(d->Address.lpSockaddr->sa_family==AF_INET){
                const uint32_t ip=((sockaddr_in*)d->Address.lpSockaddr)->sin_addr.s_addr;if(ip&&(ntohl(ip)>>24)!=127&&ip!=peer.load())servers.push_back(ip);}
    }
    std::unique_lock lk(networkMutex);outsideRoutes.swap(next);outsideDns.swap(servers);
}
// Which interface reaches a destination without the adapter; 0 while there is none.
static uint32_t outsideInterface(uint32_t destination){std::shared_lock lk(networkMutex);const auto* r=bestRouteLocked(destination);return r?r->index:0;}
static uint32_t outsideResolver(){std::shared_lock lk(networkMutex);return outsideDns.empty()?0:outsideDns.front();}
// This service's own connections must not end in its own adapter. Everything it opens to the outside passes here.
static bool bindOutside(SOCKET s,uint32_t destination) {
    if(!running||(ntohl(destination)>>24)==127)return true;
    const uint32_t index=outsideInterface(destination);if(!index){WSASetLastError(WSAENETUNREACH);return false;}
    const DWORD value=htonl(index);return setsockopt(s,IPPROTO_IP,IP_UNICAST_IF,(const char*)&value,sizeof(value))==0;
}

// ---- Routes ----
static MIB_IPFORWARD_ROW2 routeRow(uint64_t luid,uint32_t network,uint8_t length,uint32_t gateway,ULONG metric) {
    MIB_IPFORWARD_ROW2 row;InitializeIpForwardEntry(&row);row.InterfaceLuid.Value=luid;
    row.DestinationPrefix.Prefix.Ipv4.sin_family=AF_INET;row.DestinationPrefix.Prefix.Ipv4.sin_addr.s_addr=network;row.DestinationPrefix.PrefixLength=length;
    row.NextHop.Ipv4.sin_family=AF_INET;row.NextHop.Ipv4.sin_addr.s_addr=gateway;row.Metric=metric;row.Protocol=(NL_ROUTE_PROTOCOL)MIB_IPPROTO_NETMGMT;return row;
}
struct Prefix { uint32_t network;uint8_t length; };
// 0/0 lets Windows see that this network leads to the internet; the halves win against any other default route,
// which stays as it is.
static const std::array<Prefix,3> tunnelPrefixes{{{0,0},{0,1},{inet_addr("128.0.0.0"),1}}};
static const std::array<Prefix,3> lanPrefixes{{{inet_addr("10.0.0.0"),8},{inet_addr("172.16.0.0"),12},{inet_addr("192.168.0.0"),16}}};
static std::mutex routeMutex;
static OutsideRoute lanBase; // the default route the private networks were tied to
static void removeLanRoutesLocked() {
    MIB_IPFORWARD_TABLE2* table=nullptr;if(GetIpForwardTable2(AF_INET,&table)!=NO_ERROR||!table)return;
    for(ULONG i=0;i<table->NumEntries;i++){const auto& row=table->Table[i];
        if(row.Metric==lanRouteMetric&&row.Protocol==(NL_ROUTE_PROTOCOL)MIB_IPPROTO_NETMGMT&&std::any_of(lanPrefixes.begin(),lanPrefixes.end(),[&](const Prefix& p){
            return row.DestinationPrefix.PrefixLength==p.length&&row.DestinationPrefix.Prefix.Ipv4.sin_addr.s_addr==p.network;}))DeleteIpForwardEntry2(&row);}
    FreeMibTable(table);lanBase={};
}
// Private networks behind the router stay where they were. The directly connected one already has its own route.
static void updateLanRoutesLocked() {
    OutsideRoute base;{std::shared_lock lk(networkMutex);for(const auto& r:outsideRoutes)if(!r.length){base=r;break;}}
    if(!routed||!lanDirect||!base.gateway){if(lanBase.index)removeLanRoutesLocked();return;}
    if(lanBase.index==base.index&&lanBase.gateway==base.gateway&&lanBase.luid==base.luid)return;
    if(lanBase.index)removeLanRoutesLocked();
    for(const auto& p:lanPrefixes){auto row=routeRow(base.luid,p.network,p.length,base.gateway,lanRouteMetric);CreateIpForwardEntry2(&row);}
    lanBase=base;
}
static DWORD setRoutes(bool on) {
    std::lock_guard lk(routeMutex);const uint64_t luid=adapterLuid;DWORD result=NO_ERROR;
    if(on&&!luid)return ERROR_INVALID_STATE;
    if(on) {
        readNetworks();routed=true;updateLanRoutesLocked(); // the exceptions exist before the rule
        for(const auto& p:tunnelPrefixes){auto row=routeRow(luid,p.network,p.length,0,0);const DWORD rc=CreateIpForwardEntry2(&row);if(rc!=NO_ERROR&&rc!=ERROR_OBJECT_ALREADY_EXISTS)result=rc;}
        // Discovery on the local network uses multicast and broadcast; Windows would send both into the adapter with the best
        // metric. The last one is what it takes for the broadcast address of 0/1, but belongs to connections inside the computer.
        for(const auto& p:{Prefix{inet_addr("224.0.0.0"),4},Prefix{0xffffffffu,32},Prefix{inet_addr("127.255.255.255"),32}}){auto row=routeRow(luid,p.network,p.length,0,0);if(GetIpForwardEntry2(&row)==NO_ERROR)DeleteIpForwardEntry2(&row);}
        if(result==NO_ERROR)return result;
    }
    routed=false;
    if(luid)for(const auto& p:tunnelPrefixes){auto row=routeRow(luid,p.network,p.length,0,0);DeleteIpForwardEntry2(&row);}
    removeLanRoutesLocked();return result;
}

// ---- The adapter's settings ----
static bool addressFree(uint32_t candidate) {
    const uint32_t mask=prefixMask(adapterPrefix);MIB_IPFORWARD_TABLE2* table=nullptr;if(GetIpForwardTable2(AF_INET,&table)!=NO_ERROR||!table)return true;
    bool free=true;for(ULONG i=0;i<table->NumEntries&&free;i++){const auto& row=table->Table[i];const uint8_t length=row.DestinationPrefix.PrefixLength;
        if(row.InterfaceLuid.Value==adapterLuid.load()||length<8||row.Metric==lanRouteMetric)continue;
        const uint32_t common=mask&prefixMask(length);if((row.DestinationPrefix.Prefix.Ipv4.sin_addr.s_addr&common)==(candidate&common))free=false;}
    FreeMibTable(table);return free;
}
static uint32_t chooseAddress() {
    for(const char* text:{"172.19.0.1","172.31.249.1","10.249.213.1","192.168.249.1","198.18.249.1"}){const uint32_t candidate=inet_addr(text);if(addressFree(candidate))return candidate;}
    return inet_addr("172.19.0.1");
}
static bool runHidden(std::wstring command) {
    wchar_t system[MAX_PATH]{};if(!GetSystemDirectoryW(system,MAX_PATH))return false;
    const std::wstring program=std::wstring(system)+L"\\netsh.exe";command=L"\""+program+L"\" "+command;
    STARTUPINFOW start{};start.cb=sizeof(start);PROCESS_INFORMATION process{};
    if(!CreateProcessW(program.c_str(),command.data(),nullptr,nullptr,FALSE,CREATE_NO_WINDOW,nullptr,system,&start,&process))return false;
    const bool ended=WaitForSingleObject(process.hProcess,15000)==WAIT_OBJECT_0;DWORD code=1;if(ended)GetExitCodeProcess(process.hProcess,&code);
    CloseHandle(process.hThread);CloseHandle(process.hProcess);return ended&&code==0;
}
static bool setResolver(uint64_t luid,uint32_t server) {
    wchar_t text[INET_ADDRSTRLEN]{};IN_ADDR ip{};ip.s_addr=server;InetNtopW(AF_INET,&ip,text,INET_ADDRSTRLEN);
    NET_LUID id{};id.Value=luid;GUID guid{};NET_IFINDEX index=0;if(ConvertInterfaceLuidToGuid(&id,&guid)!=NO_ERROR||ConvertInterfaceLuidToIndex(&id,&index)!=NO_ERROR)return false;
    using Set=DWORD(WINAPI*)(GUID,const DNS_INTERFACE_SETTINGS*);const auto set=(Set)GetProcAddress(GetModuleHandleW(L"iphlpapi.dll"),"SetInterfaceDnsSettings");
    if(set){ // Windows 10 2004 and later
        DNS_INTERFACE_SETTINGS settings{};settings.Version=DNS_INTERFACE_SETTINGS_VERSION1;settings.Flags=DNS_SETTING_NAMESERVER|DNS_SETTING_REGISTRATION_ENABLED;settings.NameServer=text;settings.RegistrationEnabled=0;
        if(set(guid,&settings)==NO_ERROR)return true;
    }
    return runHidden(L"interface ipv4 set dnsservers name="+std::to_wstring(index)+L" source=static address="+text+L" register=none validate=no");
}
static void flushResolverCache() {
    HMODULE library=LoadLibraryExW(L"dnsapi.dll",nullptr,LOAD_LIBRARY_SEARCH_SYSTEM32);if(!library)return;
    if(const auto flush=(BOOL(WINAPI*)())GetProcAddress(library,"DnsFlushResolverCache"))flush();
    FreeLibrary(library);
}
// Windows attaches IPv4 to a new adapter a moment after it was created.
static DWORD configureAdapter(uint64_t luid,uint32_t mtu) {
    MIB_UNICASTIPADDRESS_ROW own;InitializeUnicastIpAddressEntry(&own);own.InterfaceLuid.Value=luid;own.Address.Ipv4.sin_family=AF_INET;own.Address.Ipv4.sin_addr.s_addr=address;
    own.OnLinkPrefixLength=adapterPrefix;own.DadState=IpDadStatePreferred;DWORD rc=ERROR_NOT_FOUND;
    for(int i=0;i<100;i++){rc=CreateUnicastIpAddressEntry(&own);if(rc!=ERROR_NOT_FOUND)break;Sleep(50);}
    if(rc!=NO_ERROR&&rc!=ERROR_OBJECT_ALREADY_EXISTS)return rc;
    MIB_IPINTERFACE_ROW row;InitializeIpInterfaceEntry(&row);row.Family=AF_INET;row.InterfaceLuid.Value=luid;
    if((rc=GetIpInterfaceEntry(&row))!=NO_ERROR)return rc;
    row.NlMtu=mtu;row.UseAutomaticMetric=FALSE;row.Metric=0;row.SitePrefixLength=0;row.DadTransmits=0;row.RouterDiscoveryBehavior=RouterDiscoveryDisabled;
    row.ManagedAddressConfigurationSupported=FALSE;row.OtherStatefulConfigurationSupported=FALSE;
    if((rc=SetIpInterfaceEntry(&row))!=NO_ERROR)return rc;
    return setResolver(luid,peer)?NO_ERROR:ERROR_INVALID_FUNCTION;
}
}
