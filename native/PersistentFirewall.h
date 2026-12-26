// Exact-image ALE safety policy. Production and explicit integration tests have
// different providers; the integration build can never select the production GUID.
#include <fwpmu.h>
#include <memory>
#include <stdexcept>
#pragma comment(lib,"fwpuclnt.lib")
#pragma comment(lib,"rpcrt4.lib")
#pragma comment(lib,"uuid.lib")
namespace sandboxFirewall {
#ifdef XA_WFP_INTEGRATION
static GUID provider={0xeb758a61,0x7b8d,0x46d7,{0xa4,0xef,0x91,0x87,0x59,0x81,0x81,0x71}};
static GUID sublayer={0xeb758a62,0x7b8d,0x46d7,{0xa4,0xef,0x91,0x87,0x59,0x81,0x81,0x71}};
static GUID guardProvider={0xeb758a63,0x7b8d,0x46d7,{0xa4,0xef,0x91,0x87,0x59,0x81,0x81,0x71}};
static GUID guardSublayer={0xeb758a64,0x7b8d,0x46d7,{0xa4,0xef,0x91,0x87,0x59,0x81,0x81,0x71}};
#else
static GUID provider={0x783a5e91,0x5835,0x43ad,{0x86,0x9e,0x6f,0xcd,0x5a,0x31,0x02,0x01}};
static GUID sublayer={0x783a5e92,0x5835,0x43ad,{0x86,0x9e,0x6f,0xcd,0x5a,0x31,0x02,0x01}};
static GUID guardProvider={0x783a5e93,0x5835,0x43ad,{0x86,0x9e,0x6f,0xcd,0x5a,0x31,0x02,0x01}};
static GUID guardSublayer={0x783a5e94,0x5835,0x43ad,{0x86,0x9e,0x6f,0xcd,0x5a,0x31,0x02,0x01}};
#endif
static std::mutex mutex;
static HANDLE permitSession=nullptr;
static std::vector<std::wstring> images;
// Images whose permit does not depend on Sandboxie identity (browser instances identified by
// directory). They are still blocked whenever capture is unhealthy or the service is gone.
static std::vector<std::wstring> independentImages;
static std::vector<std::wstring> permitImages;
static std::vector<HANDLE> retiredPermitSessions;
// The global guard (see guardSet): installed by this process, its lease, and what it was installed with.
static bool guardInstalled=false,guardLanDirect=false;
static HANDLE guardLease=nullptr;
static UINT64 guardLeaseAdapter=0; // VPN mode: the lease covers this adapter only; 0 everything
static std::vector<std::wstring> guardExempt;
// Listener ports of the relay. Windows goes on with the last packets of a connection for a while after its relay ended, so a
// port stays listed until those connections are gone, and no longer: then Windows may give its number to another program.
struct RelayPort{UINT16 port;ULONGLONG until;}; // until 0: in use
static std::vector<RelayPort> relayPorts;
static constexpr ULONGLONG relayLeftoverMs=240000;
static const GUID* layers[]={&FWPM_LAYER_ALE_AUTH_CONNECT_V4,&FWPM_LAYER_ALE_AUTH_CONNECT_V6,&FWPM_LAYER_ALE_AUTH_RECV_ACCEPT_V4,&FWPM_LAYER_ALE_AUTH_RECV_ACCEPT_V6};
struct Error{DWORD code;};
static void check(DWORD result){if(result!=ERROR_SUCCESS)throw Error{result};}
struct Session {
    HANDLE handle=nullptr;
    explicit Session(bool dynamic=false){FWPM_SESSION0 session{};session.flags=dynamic?FWPM_SESSION_FLAG_DYNAMIC:0;session.txnWaitTimeoutInMSec=5000;check(FwpmEngineOpen0(nullptr,RPC_C_AUTHN_WINNT,nullptr,&session,&handle));}
    ~Session(){if(handle)FwpmEngineClose0(handle);}
};
struct Transaction {
    HANDLE handle;bool committed=false;
    explicit Transaction(HANDLE h):handle(h){check(FwpmTransactionBegin0(handle,0));}
    void commit(){check(FwpmTransactionCommit0(handle));committed=true;}
    ~Transaction(){if(!committed)FwpmTransactionAbort0(handle);}
};
// The ALE app ID is the lowercase NT device path of the image. It is built from the path string
// alone: FwpmGetAppIdFromFileName0 opens the file, so a folder swapped for a junction after the
// image list was verified would redirect a persistent block onto another program's executable.
// A string-built ID can only ever match a process whose image really lives at this exact path.
// Callers pass each image twice when its folder resolves elsewhere: the Win32 path as written and the
// NT device path resolved once when the list was verified (junctions, mounted folders). Both are kept
// as strings, so a later swap of a folder can never redirect a block.
static bool parentSegment(const std::wstring& path){
    for(size_t at=path.find(L"\\..");at!=std::wstring::npos;at=path.find(L"\\..",at+1))
        if(at+3==path.size()||path[at+3]==L'\\')return true;
    return false;
}
static std::wstring appIdPath(const std::wstring& path){
    if(parentSegment(path)||path.find(L'/')!=std::wstring::npos)throw Error{ERROR_INVALID_NAME};
    std::wstring result;
    if(path.size()>8&&_wcsnicmp(path.c_str(),L"\\device\\",8)==0)result=path;
    else {
        if(path.size()<4||!iswalpha(path[0])||path[1]!=L':'||path[2]!=L'\\')throw Error{ERROR_INVALID_NAME};
        wchar_t drive[3]={path[0],L':',0},device[MAX_PATH]{};
        if(!QueryDosDeviceW(drive,device,MAX_PATH))throw Error{GetLastError()};
        result=std::wstring(device)+path.substr(2);
    }
    // Invariant Unicode lowercase (kernel32 only); the system conversion also downcases.
    if(!result.empty()&&!LCMapStringEx(LOCALE_NAME_INVARIANT,LCMAP_LOWERCASE,result.c_str(),(int)result.size(),result.data(),(int)result.size(),nullptr,nullptr,0))throw Error{GetLastError()};
    return result;
}
struct Blob {
    std::vector<UINT8> bytes;FWP_BYTE_BLOB blob{};FWP_BYTE_BLOB* value=&blob;
    explicit Blob(const std::wstring& path){
        auto id=appIdPath(path);
        bytes.resize((id.size()+1)*sizeof(wchar_t));memcpy(bytes.data(),id.c_str(),bytes.size());
        blob.size=(UINT32)bytes.size();blob.data=bytes.data();
    }
};
static void closeRetiredLocked(){
    DWORD error=0;
    for(auto it=retiredPermitSessions.begin();it!=retiredPermitSessions.end();){
        DWORD result=FwpmEngineClose0(*it);if(!result)it=retiredPermitSessions.erase(it);else{error=result;++it;}
    }
    check(error);
}
static void revokeImagesLocked(){
    if(permitSession){retiredPermitSessions.push_back(permitSession);permitSession=nullptr;permitImages.clear();}
    closeRetiredLocked();
}
static DWORD withdraw() noexcept {
    try {std::lock_guard lk(mutex);revokeImagesLocked();return 0;}catch(const Error& e){return e.code;}catch(...){return ERROR_UNHANDLED_EXCEPTION;}
}
static void ensureProvider(HANDLE handle){
    FWPM_PROVIDER0 p{};p.providerKey=provider;p.flags=FWPM_PROVIDER_FLAG_PERSISTENT;p.displayData.name=const_cast<wchar_t*>(L"xa sk5 sandbox protection");
    // No serviceName: persistent blocks must survive service disable/removal.
    DWORD error=FwpmProviderAdd0(handle,&p,nullptr);if(error!=FWP_E_ALREADY_EXISTS)check(error);
    FWPM_SUBLAYER0 s{};s.subLayerKey=sublayer;s.flags=FWPM_SUBLAYER_FLAG_PERSISTENT;s.providerKey=&provider;s.weight=0x7000;s.displayData.name=p.displayData.name;
    error=FwpmSubLayerAdd0(handle,&s,nullptr);if(error!=FWP_E_ALREADY_EXISTS)check(error);
}
struct OwnedFilter{UINT64 id;bool persistent;FWP_ACTION_TYPE action;bool lease;std::vector<UINT16> localPorts;};
static constexpr UINT64 leaseWeight=8; // only a lease of the global guard has it
static std::vector<UINT16> localPorts(const FWPM_FILTER0& f){
    std::vector<UINT16> ports;for(UINT32 i=0;f.filterCondition&&i<f.numFilterConditions;i++){const auto& c=f.filterCondition[i];if(IsEqualGUID(c.fieldKey,FWPM_CONDITION_IP_LOCAL_PORT)&&c.conditionValue.type==FWP_UINT16)ports.push_back(c.conditionValue.uint16);}
    return ports;
}
static std::vector<OwnedFilter> owned(HANDLE handle,GUID& owner=provider,const GUID& place=sublayer,const std::vector<const GUID*>& where={layers,layers+4}){
    std::vector<OwnedFilter> result;
    for(auto layer:where){
    FWPM_FILTER_ENUM_TEMPLATE0 scope{};scope.providerKey=&owner;scope.layerKey=*layer;
    scope.enumType=FWP_FILTER_ENUM_FULLY_CONTAINED;scope.actionMask=0xFFFFFFFF;
    scope.flags=FWP_FILTER_ENUM_FLAG_INCLUDE_DISABLED;
    HANDLE enumeration=nullptr;check(FwpmFilterCreateEnumHandle0(handle,&scope,&enumeration));
    try {for(;;){FWPM_FILTER0** page=nullptr;UINT32 count=0;check(FwpmFilterEnum0(handle,enumeration,256,&page,&count));
        try {for(UINT32 i=0;i<count;i++){auto f=page[i];if(f->providerKey&&IsEqualGUID(*f->providerKey,owner)&&IsEqualGUID(f->subLayerKey,place))result.push_back({f->filterId,(f->flags&FWPM_FILTER_FLAG_PERSISTENT)!=0,f->action.type,f->weight.type==FWP_UINT64&&f->weight.uint64&&*f->weight.uint64==leaseWeight,localPorts(*f)});}}
        catch(...){FwpmFreeMemory0((void**)&page);throw;}
        FwpmFreeMemory0((void**)&page);if(count<256)break;
    }}catch(...){FwpmFilterDestroyEnumHandle0(handle,enumeration);throw;}
    check(FwpmFilterDestroyEnumHandle0(handle,enumeration));
    }return result;
}
static void add(HANDLE handle,const std::wstring& path,bool permit){
    Blob app(path);FWPM_FILTER_CONDITION0 conditions[2]{};
    conditions[0].fieldKey=FWPM_CONDITION_ALE_APP_ID;conditions[0].matchType=FWP_MATCH_EQUAL;conditions[0].conditionValue.type=FWP_BYTE_BLOB_TYPE;conditions[0].conditionValue.byteBlob=app.value;
    conditions[1].fieldKey=FWPM_CONDITION_FLAGS;conditions[1].matchType=FWP_MATCH_FLAGS_NONE_SET;conditions[1].conditionValue.type=FWP_UINT32;conditions[1].conditionValue.uint32=FWP_CONDITION_FLAG_IS_LOOPBACK;
    UINT64 weight=permit?2:1;
    for(auto layer:layers){FWPM_FILTER0 filter{};filter.displayData.name=const_cast<wchar_t*>(permit?L"xa sk5 healthy capture permit":L"xa sk5 persistent sandbox block");filter.displayData.description=const_cast<wchar_t*>(path.c_str());
        filter.flags=permit?0:FWPM_FILTER_FLAG_PERSISTENT;filter.providerKey=&provider;filter.layerKey=*layer;filter.subLayerKey=sublayer;
        filter.weight.type=FWP_UINT64;filter.weight.uint64=&weight;filter.action.type=permit?FWP_ACTION_PERMIT:FWP_ACTION_BLOCK;
        // Soft permit does not override another provider's security policy.
        filter.numFilterConditions=2;filter.filterCondition=conditions;check(FwpmFilterAdd0(handle,&filter,nullptr,nullptr));
    }
}
// ---- Global guard ----
// While the global proxy is on, Windows refuses every TCP/UDP connection that would leave this computer directly.
// One lease permits everything; it belongs to this process, so when the service dies the programs lose the network
// instead of showing the real address. A failed capture does not end the lease: the driver holds every packet until
// its handle closes, and Windows aborts the TCP connections it refuses, which would cut off games for nothing.
// Exempt without the lease: loopback, the local network (when the user lets it connect directly), DHCP, the service
// itself and the remote-control programs the user excluded. DNS is refused even to a local router, as it would tell
// the outside which servers are used. The filters are not persistent: a restart of the computer always removes them.
struct Conditions {
    std::vector<FWPM_FILTER_CONDITION0> list;std::vector<FWP_V4_ADDR_AND_MASK> v4;std::vector<FWP_V6_ADDR_AND_MASK> v6;UINT64 luid=0;
    Conditions(){v4.reserve(8);v6.reserve(8);} // conditions point into these
    Conditions(const Conditions&)=delete;
    FWPM_FILTER_CONDITION0& next(const GUID& field,FWP_MATCH_TYPE match,FWP_DATA_TYPE type){list.push_back({});auto& c=list.back();c.fieldKey=field;c.matchType=match;c.conditionValue.type=type;return c;}
    Conditions& outside(){next(FWPM_CONDITION_FLAGS,FWP_MATCH_FLAGS_NONE_SET,FWP_UINT32).conditionValue.uint32=FWP_CONDITION_FLAG_IS_LOOPBACK;return *this;}
    Conditions& protocol(UINT8 value){next(FWPM_CONDITION_IP_PROTOCOL,FWP_MATCH_EQUAL,FWP_UINT8).conditionValue.uint8=value;return *this;}
    Conditions& port(UINT16 value){next(FWPM_CONDITION_IP_REMOTE_PORT,FWP_MATCH_EQUAL,FWP_UINT16).conditionValue.uint16=value;return *this;}
    Conditions& localPort(UINT16 value){next(FWPM_CONDITION_IP_LOCAL_PORT,FWP_MATCH_EQUAL,FWP_UINT16).conditionValue.uint16=value;return *this;}
    Conditions& throughAdapter(UINT64 value){luid=value;next(FWPM_CONDITION_IP_LOCAL_INTERFACE,FWP_MATCH_EQUAL,FWP_UINT64).conditionValue.uint64=&luid;return *this;}
    Conditions& app(Blob& value){next(FWPM_CONDITION_ALE_APP_ID,FWP_MATCH_EQUAL,FWP_BYTE_BLOB_TYPE).conditionValue.byteBlob=value.value;return *this;}
    Conditions& net4(UINT32 address,UINT32 mask){v4.push_back({address,mask});next(FWPM_CONDITION_IP_REMOTE_ADDRESS,FWP_MATCH_EQUAL,FWP_V4_ADDR_MASK).conditionValue.v4AddrMask=&v4.back();return *this;}
    Conditions& net6(UINT8 first,UINT8 second,UINT8 prefix){FWP_V6_ADDR_AND_MASK net{};net.addr[0]=first;net.addr[1]=second;net.prefixLength=prefix;v6.push_back(net);next(FWPM_CONDITION_IP_REMOTE_ADDRESS,FWP_MATCH_EQUAL,FWP_V6_ADDR_MASK).conditionValue.v6AddrMask=&v6.back();return *this;}
    // The same ranges the core lets through as local network (lan4); IPv6 only on the link itself.
    Conditions& local(bool six){if(six)return net6(0xfe,0x80,10).net6(0xff,0,8);
        return net4(0x0a000000,0xff000000).net4(0xac100000,0xfff00000).net4(0xc0a80000,0xffff0000).net4(0xa9fe0000,0xffff0000).net4(0xe0000000,0xf0000000).net4(0xffffffff,0xffffffff);}
};
static const std::vector<const GUID*> guardLayers{&FWPM_LAYER_ALE_AUTH_CONNECT_V4,&FWPM_LAYER_ALE_AUTH_CONNECT_V6,&FWPM_LAYER_OUTBOUND_TRANSPORT_V4};
static void addGuard(HANDLE handle,const GUID& layer,FWP_ACTION_TYPE action,UINT64 weight,Conditions& conditions,const wchar_t* name){
    FWPM_FILTER0 filter{};filter.displayData.name=const_cast<wchar_t*>(name);filter.providerKey=&guardProvider;
    filter.layerKey=layer;filter.subLayerKey=guardSublayer;
    filter.weight.type=FWP_UINT64;filter.weight.uint64=&weight;filter.action.type=action;
    filter.numFilterConditions=(UINT32)conditions.list.size();filter.filterCondition=conditions.list.empty()?nullptr:conditions.list.data();
    check(FwpmFilterAdd0(handle,&filter,nullptr,nullptr));
}
// With WinDivert the driver sees every packet, so all may pass. In VPN mode it is the adapter that leads to the node:
// whatever a program sends through a real interface instead, also names asked there, stays blocked.
static void leaseGuardLocked(){
    const UINT64 adapter=vpn::running?vpn::adapterLuid.load():0;
    if(!guardInstalled||(vpn::running&&!adapter)||(guardLease&&guardLeaseAdapter==adapter))return;
    Session session(true);Transaction transaction(session.handle);
    if(adapter)for(auto layer:{&FWPM_LAYER_ALE_AUTH_CONNECT_V4,&FWPM_LAYER_OUTBOUND_TRANSPORT_V4}){Conditions tunnel;tunnel.throughAdapter(adapter);addGuard(session.handle,*layer,FWP_ACTION_PERMIT,leaseWeight,tunnel,L"xa sk5 global proxy running: VPN adapter");}
    else for(auto layer:guardLayers){Conditions all;addGuard(session.handle,*layer,FWP_ACTION_PERMIT,leaseWeight,all,L"xa sk5 global proxy running");}
    transaction.commit();
    if(guardLease)retiredPermitSessions.push_back(guardLease);
    guardLease=session.handle;session.handle=nullptr;guardLeaseAdapter=adapter;
}
static void allowLocked(bool identityAllowed=true){
    if(!active||captureFailed){revokeImagesLocked();throw Error{ERROR_INVALID_STATE};}
    leaseGuardLocked();
    const bool identity=identityAllowed&&sandboxIdentityState==1;
    const std::vector<std::wstring>& wanted=identity?images:independentImages;
    closeRetiredLocked();
    if(permitSession&&wanted==permitImages)return;
    if(wanted.empty()){revokeImagesLocked();return;}
    const auto lease=wanted;
    Session session(true);Transaction transaction(session.handle);
    for(const auto& path:lease)add(session.handle,path,true);
    transaction.commit();
    if(!active||captureFailed||(identity&&sandboxIdentityState!=1)){revokeImagesLocked();throw Error{ERROR_INVALID_STATE};}
    // Commit the complete replacement lease before retiring the old one. Keep
    // failed close handles so later allow/withdraw can retry without leaking them.
    if(permitSession)retiredPermitSessions.push_back(permitSession);
    permitSession=session.handle;session.handle=nullptr;permitImages=lease;
    closeRetiredLocked();
}
static std::vector<std::wstring> parseImages(const wchar_t* paths){
    std::vector<std::wstring> next;
    if(paths)for(auto p=paths;*p;p+=wcslen(p)+1){if(next.size()>=8192)throw Error{ERROR_BUFFER_OVERFLOW};next.emplace_back(p);}
    std::sort(next.begin(),next.end());next.erase(std::unique(next.begin(),next.end()),next.end());
    return next;
}
static DWORD replace(const wchar_t* paths,const wchar_t* independentPaths=nullptr) noexcept {
    try {std::lock_guard lk(mutex);std::vector<std::wstring> next=parseImages(paths),independent=parseImages(independentPaths);
        next.insert(next.end(),independent.begin(),independent.end());
        std::sort(next.begin(),next.end());next.erase(std::unique(next.begin(),next.end()),next.end());
        if(next.size()>8192)throw Error{ERROR_BUFFER_OVERFLOW};
        Session session;Transaction transaction(session.handle);ensureProvider(session.handle);
        for(const auto& f:owned(session.handle))if(f.persistent)check(FwpmFilterDeleteById0(session.handle,f.id));
        for(const auto& path:next)add(session.handle,path,false);
        transaction.commit();images=std::move(next);independentImages=std::move(independent);
        if(active&&!captureFailed)allowLocked();
        else revokeImagesLocked();
        return 0;
    }catch(const Error& e){return e.code;}catch(...){return ERROR_UNHANDLED_EXCEPTION;}
}
static DWORD allow(bool identityAllowed=true) noexcept {
    try {std::lock_guard lk(mutex);allowLocked(identityAllowed);return 0;
    }catch(const Error& e){return e.code;}catch(...){return ERROR_UNHANDLED_EXCEPTION;}
}
// Under the mutex. The lease is committed first, so running connections never meet the block.
static void installGuardLocked(bool lanDirect,const std::vector<std::wstring>& exempt){
        {Session session;Transaction transaction(session.handle);
            FWPM_PROVIDER0 p{};p.providerKey=guardProvider;p.displayData.name=const_cast<wchar_t*>(L"xa sk5 global proxy protection");
            DWORD error=FwpmProviderAdd0(session.handle,&p,nullptr);if(error!=FWP_E_ALREADY_EXISTS)check(error);
            FWPM_SUBLAYER0 s{};s.subLayerKey=guardSublayer;s.providerKey=&guardProvider;s.weight=0x7001;s.displayData.name=p.displayData.name;
            error=FwpmSubLayerAdd0(session.handle,&s,nullptr);if(error!=FWP_E_ALREADY_EXISTS)check(error);
            transaction.commit();}
        const bool before=guardInstalled;guardInstalled=true;
        try {
            // A new relay port is announced before the driver is open. Passing packets then would let them leave directly.
            if(active&&!captureFailed)leaseGuardLocked();
            Session session;Transaction transaction(session.handle);
            for(const auto& f:owned(session.handle,guardProvider,guardSublayer,guardLayers))if(!f.lease){
                // A run that was killed left its relay ports in the filter that is replaced here.
                if(!before)for(auto port:f.localPorts)if(relayPorts.size()<16&&std::none_of(relayPorts.begin(),relayPorts.end(),[&](const auto& r){return r.port==port;}))relayPorts.push_back({port,GetTickCount64()+relayLeftoverMs});
                check(FwpmFilterDeleteById0(session.handle,f.id));
            }
            // The relay answers programs under the address of the server they talk to. When it dies, Windows still sends
            // the last packets of those connections, which no program owns any more.
            if(!relayPorts.empty()){Conditions relay;relay.outside().protocol(IPPROTO_TCP);for(const auto& r:relayPorts)relay.localPort(r.port);addGuard(session.handle,FWPM_LAYER_OUTBOUND_TRANSPORT_V4,FWP_ACTION_BLOCK,1,relay,L"xa sk5 global proxy not running: relay leftovers");}
            for(bool v6:{false,true}){
                const GUID& six=v6?FWPM_LAYER_ALE_AUTH_CONNECT_V6:FWPM_LAYER_ALE_AUTH_CONNECT_V4;
                Conditions all;all.outside().protocol(IPPROTO_TCP).protocol(IPPROTO_UDP);addGuard(session.handle,six,FWP_ACTION_BLOCK,1,all,L"xa sk5 global proxy not running: no direct connection");
                if(lanDirect){Conditions lan;lan.outside().local(v6);addGuard(session.handle,six,FWP_ACTION_PERMIT,3,lan,L"xa sk5 local network");}
                Conditions dns;dns.outside().protocol(IPPROTO_TCP).protocol(IPPROTO_UDP).port(53);addGuard(session.handle,six,FWP_ACTION_BLOCK,4,dns,L"xa sk5 global proxy not running: no direct DNS");
                Conditions dhcp;dhcp.outside().protocol(IPPROTO_UDP).port(v6?547:67).local(v6);addGuard(session.handle,six,FWP_ACTION_PERMIT,5,dhcp,L"xa sk5 DHCP");
            }
            for(const auto& path:exempt){
                std::unique_ptr<Blob> app;try{app=std::make_unique<Blob>(path);}catch(const Error&){continue;} // not a local path: it simply stays blocked
                for(auto layer:{&FWPM_LAYER_ALE_AUTH_CONNECT_V4,&FWPM_LAYER_ALE_AUTH_CONNECT_V6}){Conditions own;own.app(*app);addGuard(session.handle,*layer,FWP_ACTION_PERMIT,6,own,L"xa sk5 direct program");}
            }
            transaction.commit();
        }catch(...){guardInstalled=before;if(!before&&guardLease){retiredPermitSessions.push_back(guardLease);guardLease=nullptr;closeRetiredLocked();}throw;}
}
// Only with running capture: a guard without a lease would cut the network of a proxy that never started.
static DWORD guardSet(bool lanDirect,const wchar_t* exemptPaths) noexcept {
    try {std::lock_guard lk(mutex);
        if(!active||captureFailed)throw Error{ERROR_INVALID_STATE};
        auto exempt=parseImages(exemptPaths);installGuardLocked(lanDirect,exempt);
        guardLanDirect=lanDirect;guardExempt=std::move(exempt);return 0;
    }catch(const Error& e){return e.code;}catch(...){return ERROR_UNHANDLED_EXCEPTION;}
}
// A new listener port of the relay; connections through earlier ones may still be open.
[[maybe_unused]] static DWORD guardRelay(UINT16 port) noexcept {
    try {std::lock_guard lk(mutex);
        auto known=std::find_if(relayPorts.begin(),relayPorts.end(),[&](const auto& r){return r.port==port;});if(known!=relayPorts.end()){known->until=0;return 0;}
        if(relayPorts.size()>=16)relayPorts.erase(relayPorts.begin());
        relayPorts.push_back({port,0});
        if(guardInstalled)installGuardLocked(guardLanDirect,guardExempt);
        return 0;
    }catch(const Error& e){return e.code;}catch(...){return ERROR_UNHANDLED_EXCEPTION;}
}
// Capture is about to end while the guard is still wanted (it was not cleared first). To be called before the driver stops
// taking packets: what Windows still lets through after that leaves directly.
[[maybe_unused]] static DWORD guardWithdraw() noexcept {
    try {std::lock_guard lk(mutex);for(auto& r:relayPorts)if(!r.until)r.until=GetTickCount64()+relayLeftoverMs;
        if(guardLease){retiredPermitSessions.push_back(guardLease);guardLease=nullptr;}closeRetiredLocked();return 0;
    }catch(const Error& e){return e.code;}catch(...){return ERROR_UNHANDLED_EXCEPTION;}
}
// Forgets the ports whose last connections have ended. Asked every second; `connected` only for a port of an earlier relay.
[[maybe_unused]] static DWORD guardPrune(const std::function<bool(UINT16)>& connected) noexcept {
    try {std::lock_guard lk(mutex);const ULONGLONG now=GetTickCount64();
        if(!std::erase_if(relayPorts,[&](const auto& r){return r.until&&(now>=r.until||!connected(r.port));}))return 0;
        if(guardInstalled)installGuardLocked(guardLanDirect,guardExempt);
        return 0;
    }catch(const Error& e){return e.code;}catch(...){return ERROR_UNHANDLED_EXCEPTION;}
}
// The user's own decision (global proxy off, program closed, uninstall): the block goes first, then the lease.
static DWORD guardClear() noexcept {
    try {std::lock_guard lk(mutex);
        {Session session;Transaction transaction(session.handle);
            for(const auto& f:owned(session.handle,guardProvider,guardSublayer,guardLayers))if(!f.lease)check(FwpmFilterDeleteById0(session.handle,f.id));
            transaction.commit();}
        guardInstalled=false;
        if(guardLease){retiredPermitSessions.push_back(guardLease);guardLease=nullptr;}
        closeRetiredLocked();
        Session session;FwpmSubLayerDeleteByKey0(session.handle,&guardSublayer);FwpmProviderDeleteByKey0(session.handle,&guardProvider); // empty shells; harmless if they stay
        return 0;
    }catch(const Error& e){return e.code;}catch(...){return ERROR_UNHANDLED_EXCEPTION;}
}
static DWORD guardInspect(UINT32* rules,UINT32* leases) noexcept {
    try {std::lock_guard lk(mutex);Session session;UINT32 r=0,l=0;for(const auto& f:owned(session.handle,guardProvider,guardSublayer,guardLayers))(f.lease?l:r)++;if(rules)*rules=r;if(leases)*leases=l;return 0;}
    catch(const Error& e){return e.code;}catch(...){return ERROR_UNHANDLED_EXCEPTION;}
}
static DWORD inspect(UINT32* blocks,UINT32* permits) noexcept {
    try {std::lock_guard lk(mutex);Session session;UINT32 b=0,p=0;for(const auto& f:owned(session.handle)){if(f.action==FWP_ACTION_BLOCK)b++;if(f.action==FWP_ACTION_PERMIT)p++;}if(blocks)*blocks=b;if(permits)*permits=p;return 0;}
    catch(const Error& e){return e.code;}catch(...){return ERROR_UNHANDLED_EXCEPTION;}
}
static DWORD clear() noexcept {
    try {std::lock_guard lk(mutex);revokeImagesLocked();Session session;Transaction transaction(session.handle);
        for(const auto& f:owned(session.handle))check(FwpmFilterDeleteById0(session.handle,f.id));
        DWORD error=FwpmSubLayerDeleteByKey0(session.handle,&sublayer);if(error!=FWP_E_SUBLAYER_NOT_FOUND)check(error);
        error=FwpmProviderDeleteByKey0(session.handle,&provider);if(error!=FWP_E_PROVIDER_NOT_FOUND)check(error);
        transaction.commit();images.clear();independentImages.clear();return 0;
    }catch(const Error& e){return e.code;}catch(...){return ERROR_UNHANDLED_EXCEPTION;}
}
}
API DWORD Core_FirewallReplace(const wchar_t* paths){return sandboxFirewall::replace(paths);}
// Sandbox images (permitted only with verified Sandboxie identity) plus identity-independent images.
API DWORD Core_FirewallReplace2(const wchar_t* identityPaths,const wchar_t* independentPaths){return sandboxFirewall::replace(identityPaths,independentPaths);}
// Permit only the identity-independent images (the service could not verify Sandboxie identity).
API DWORD Core_FirewallAllowIndependent(){return sandboxFirewall::allow(false);}
API DWORD Core_FirewallWithdraw(){return sandboxFirewall::withdraw();}
API DWORD Core_FirewallAllow(){return sandboxFirewall::allow();}
API DWORD Core_FirewallInspect(UINT32* blocks,UINT32* permits){return sandboxFirewall::inspect(blocks,permits);}
API DWORD Core_FirewallClear(){return sandboxFirewall::clear();}
// Global proxy: no direct connection while capture is not running (exempt paths separated by NUL, ended by two).
API DWORD Core_GlobalGuardSet(int lanDirect,const wchar_t* exemptPaths){return sandboxFirewall::guardSet(lanDirect!=0,exemptPaths);}
API DWORD Core_GlobalGuardClear(){return sandboxFirewall::guardClear();}
API DWORD Core_GlobalGuardInspect(UINT32* rules,UINT32* leases){return sandboxFirewall::guardInspect(rules,leases);}
