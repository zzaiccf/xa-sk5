// Runs the production WFP policy against an in-memory implementation of the
// Windows API boundary. No BFE handles, filters or network operations are used.
#include <windows.h>
#include <fwpmu.h>
#include <algorithm>
#include <atomic>
#include <map>
#include <mutex>
#include <string>
#include <vector>
#include <stdexcept>
#include <cstdio>
#include <functional>
static std::atomic<bool> active{false},captureFailed{false};
static std::atomic<int> sandboxIdentityState{1};
namespace vpn { static std::atomic<bool> running{false};static std::atomic<uint64_t> adapterLuid{0}; }
static unsigned assertions=0;
static void require(bool ok,const char* why){++assertions;if(!ok)throw std::runtime_error(why);}
struct FakeFilter {UINT64 id;HANDLE session;GUID provider,sublayer,layer;bool persistent;FWP_ACTION_TYPE action;std::wstring path;UINT64 weight;std::vector<FWPM_FILTER_CONDITION0> conditions;std::vector<FWP_V4_ADDR_AND_MASK> nets;UINT64 through=0;};
static std::map<UINT64,FakeFilter> filters,staged;
static std::map<HANDLE,bool> sessions;
static UINT64 serial=0;static HANDLE transaction=nullptr;
static bool track=false,gap=false,failPermit=false,failBlock=false,failClose=false,scoped=false;
// Filters carry the lowercase NT device path of the image; the checks name only the file.
static bool permitted(const std::wstring& file){return std::count_if(filters.begin(),filters.end(),[&](const auto& x){
    auto at=x.second.path.rfind(L'\\');return at!=std::wstring::npos&&!_wcsicmp(x.second.path.c_str()+at+1,file.c_str())&&x.second.action==FWP_ACTION_PERMIT;})>=4;}
static void observe(){if(track&&!permitted(L"A.exe"))gap=true;}
static DWORD fakeOpen(PCWSTR,UINT32,SEC_WINNT_AUTH_IDENTITY_W*,const FWPM_SESSION0* s,HANDLE* h){*h=(HANDLE)++serial;sessions[*h]=(s->flags&FWPM_SESSION_FLAG_DYNAMIC)!=0;observe();return 0;}
static DWORD fakeClose(HANDLE h){if(failClose&&sessions[h])return ERROR_BUSY;for(auto it=filters.begin();it!=filters.end();)if(sessions[h]&&it->second.session==h&&!it->second.persistent)it=filters.erase(it);else ++it;sessions.erase(h);observe();return 0;}
static DWORD fakeBegin(HANDLE h,UINT32){transaction=h;staged=filters;return 0;}
static DWORD fakeCommit(HANDLE){filters=staged;transaction=nullptr;observe();return 0;}
static DWORD fakeAbort(HANDLE){staged.clear();transaction=nullptr;return 0;}
static DWORD fakeProvider(HANDLE,const FWPM_PROVIDER0*,PSECURITY_DESCRIPTOR){return 0;}
static DWORD fakeSublayer(HANDLE,const FWPM_SUBLAYER0*,PSECURITY_DESCRIPTOR){return 0;}
static DWORD fakeDeleteKey(HANDLE,const GUID*){return 0;}
static GUID enumProvider{},enumLayer{};
static DWORD fakeEnumCreate(HANDLE,const FWPM_FILTER_ENUM_TEMPLATE0* t,HANDLE* h){scoped=t&&t->providerKey;if(scoped){enumProvider=*t->providerKey;enumLayer=t->layerKey;require(t->actionMask==0xFFFFFFFF,"N4 enumerate both BLOCK and PERMIT");}*h=(HANDLE)999;return 0;}
static DWORD fakeEnum(HANDLE,HANDLE,UINT32,FWPM_FILTER0*** page,UINT32* count){
    auto source=transaction?staged:filters;
    if(scoped)for(auto it=source.begin();it!=source.end();)if(!IsEqualGUID(it->second.provider,enumProvider)||!IsEqualGUID(it->second.layer,enumLayer))it=source.erase(it);else ++it;
    *count=(UINT32)source.size();
    auto bytes=(sizeof(FWPM_FILTER0*)+sizeof(FWPM_FILTER0)+sizeof(GUID)+sizeof(UINT64))*source.size();
    *page=(FWPM_FILTER0**)HeapAlloc(GetProcessHeap(),HEAP_ZERO_MEMORY,bytes?bytes:1);
    auto rows=(FWPM_FILTER0*)(*page+source.size());auto weights=(UINT64*)(rows+source.size());auto providers=(GUID*)(weights+source.size());size_t i=0;
    for(const auto& [id,f]:source){auto& row=rows[i];providers[i]=f.provider;row.filterId=id;row.providerKey=&providers[i];row.subLayerKey=f.sublayer;row.flags=f.persistent?FWPM_FILTER_FLAG_PERSISTENT:0;row.action.type=f.action;row.numFilterConditions=(UINT32)f.conditions.size();weights[i]=f.weight;row.weight.type=FWP_UINT64;row.weight.uint64=&weights[i];row.filterCondition=const_cast<FWPM_FILTER_CONDITION0*>((transaction?staged:filters).at(id).conditions.data());(*page)[i]=&row;++i;}return 0;
}
static DWORD fakeEnumDestroy(HANDLE,HANDLE){return 0;}
static void fakeFree(void** p){HeapFree(GetProcessHeap(),0,*p);*p=nullptr;}
static DWORD fakeApp(PCWSTR path,FWP_BYTE_BLOB** blob){size_t bytes=(wcslen(path)+1)*sizeof(wchar_t);*blob=(FWP_BYTE_BLOB*)HeapAlloc(GetProcessHeap(),HEAP_ZERO_MEMORY,sizeof(FWP_BYTE_BLOB)+bytes);(*blob)->size=(UINT32)bytes;(*blob)->data=(UINT8*)(*blob+1);memcpy((*blob)->data,path,bytes);return 0;}
static DWORD fakeAdd(HANDLE h,const FWPM_FILTER0* f,PSECURITY_DESCRIPTOR,UINT64*){
    if((failPermit&&f->action.type==FWP_ACTION_PERMIT)||(failBlock&&f->action.type==FWP_ACTION_BLOCK))return ERROR_ACCESS_DENIED;
    UINT64 id=++serial;auto& target=transaction?staged:filters;target[id]={id,h,*f->providerKey,f->subLayerKey,f->layerKey,(f->flags&FWPM_FILTER_FLAG_PERSISTENT)!=0,f->action.type,L"",*f->weight.uint64};
    auto& kept=target[id];for(UINT32 i=0;i<f->numFilterConditions;i++){const auto& c=f->filterCondition[i];kept.conditions.push_back(c);if(c.conditionValue.type==FWP_BYTE_BLOB_TYPE)kept.path=(wchar_t*)c.conditionValue.byteBlob->data;if(c.conditionValue.type==FWP_V4_ADDR_MASK)kept.nets.push_back(*c.conditionValue.v4AddrMask);if(c.conditionValue.type==FWP_UINT64)kept.through=*c.conditionValue.uint64;}
    observe();return 0;
}
static DWORD fakeDelete(HANDLE,UINT64 id){(transaction?staged:filters).erase(id);observe();return 0;}
#define FwpmEngineOpen0 fakeOpen
#define FwpmEngineClose0 fakeClose
#define FwpmTransactionBegin0 fakeBegin
#define FwpmTransactionCommit0 fakeCommit
#define FwpmTransactionAbort0 fakeAbort
#define FwpmProviderAdd0 fakeProvider
#define FwpmSubLayerAdd0 fakeSublayer
#define FwpmProviderDeleteByKey0 fakeDeleteKey
#define FwpmSubLayerDeleteByKey0 fakeDeleteKey
#define FwpmFilterCreateEnumHandle0 fakeEnumCreate
#define FwpmFilterEnum0 fakeEnum
#define FwpmFilterDestroyEnumHandle0 fakeEnumDestroy
#define FwpmFreeMemory0 fakeFree
#define FwpmGetAppIdFromFileName0 fakeApp
#define FwpmFilterAdd0 fakeAdd
#define FwpmFilterDeleteById0 fakeDelete
#define API
#include "../../native/PersistentFirewall.h"
// What Windows would decide for one IPv4 connection: the matching filter with the highest weight, inside the guard's sublayer.
static bool guardAllows(const std::wstring& app,UINT32 address,UINT16 port,UINT8 protocol,bool loopback=false,const GUID& layer=FWPM_LAYER_ALE_AUTH_CONNECT_V4,UINT16 from=50000,UINT64 through=1){
    const FakeFilter* best=nullptr;
    for(const auto& [id,f]:filters){
        if(!IsEqualGUID(f.sublayer,sandboxFirewall::guardSublayer)||!IsEqualGUID(f.layer,layer))continue;
        bool match=true,anyProtocol=false,protocolHit=false,anyNet=false,netHit=false,anyPort=false,portHit=false;size_t net=0;
        for(const auto& c:f.conditions){
            if(IsEqualGUID(c.fieldKey,FWPM_CONDITION_FLAGS))match&=!loopback;
            else if(IsEqualGUID(c.fieldKey,FWPM_CONDITION_IP_PROTOCOL)){anyProtocol=true;protocolHit|=c.conditionValue.uint8==protocol;}
            else if(IsEqualGUID(c.fieldKey,FWPM_CONDITION_IP_LOCAL_PORT)){anyPort=true;portHit|=c.conditionValue.uint16==from;}
            else if(IsEqualGUID(c.fieldKey,FWPM_CONDITION_IP_REMOTE_PORT))match&=c.conditionValue.uint16==port;
            else if(IsEqualGUID(c.fieldKey,FWPM_CONDITION_ALE_APP_ID))match&=f.path==app;
            else if(IsEqualGUID(c.fieldKey,FWPM_CONDITION_IP_LOCAL_INTERFACE))match&=f.through==through;
            else if(IsEqualGUID(c.fieldKey,FWPM_CONDITION_IP_REMOTE_ADDRESS)){anyNet=true;if(c.conditionValue.type!=FWP_V4_ADDR_MASK)continue;const auto& n=f.nets[net++];netHit|=(address&n.mask)==n.addr;}
            else match=false;
        }
        if(match&&(!anyProtocol||protocolHit)&&(!anyNet||netHit)&&(!anyPort||portHit)&&(!best||f.weight>best->weight))best=&f;
    }
    return !best||best->action==FWP_ACTION_PERMIT;
}
static void guardChecks(){
    constexpr UINT32 game=0xCB007114,router=0xC0A80101,host=0x0A000202,broadcast=0xFFFFFFFF; // 203.0.113.20, 192.168.1.1, 10.0.2.2
    const std::wstring service=sandboxFirewall::appIdPath(L"C:\\xa\\WindowSocks.Service.exe"),remote=sandboxFirewall::appIdPath(L"C:\\Remote\\RDxaomaoHost.exe"),other=sandboxFirewall::appIdPath(L"C:\\Games\\game.exe");
    const wchar_t exempt[]=L"C:\\xa\\WindowSocks.Service.exe\0C:\\Remote\\RDxaomaoHost.exe\0\\\\server\\x.exe\0";
    active=false;require(sandboxFirewall::guardSet(true,exempt)!=0&&filters.empty(),"no guard before capture runs");
    require(sandboxFirewall::guardRelay(41000)==0&&filters.empty(),"a relay port alone blocks nothing");
    active=true;require(sandboxFirewall::guardSet(true,exempt)==0,"guard installs; a network path among the exempt programs is skipped");
    UINT32 rules=0,leases=0;require(sandboxFirewall::guardInspect(&rules,&leases)==0&&rules==13&&leases==3,"guard filters and lease");
    auto leftover=[&](UINT16 port){return guardAllows(L"",game,20037,6,false,FWPM_LAYER_OUTBOUND_TRANSPORT_V4,port);};
    require(leftover(41000)&&leftover(50000),"healthy capture: the relay answers");
    require(sandboxFirewall::guardRelay(42000)==0&&sandboxFirewall::guardInspect(&rules,&leases)==0&&rules==13&&leases==3&&leftover(42000),"a replaced listener joins the running guard");
    for(const auto& [id,f]:filters)require(!f.persistent,"a restart of the computer removes the guard");
    require(guardAllows(other,game,443,6)&&guardAllows(other,game,9000,17)&&guardAllows(other,router,53,17),"healthy capture: nothing is refused");
    // A new image list must not disturb the lease, and having no images must not end it.
    require(sandboxFirewall::replace(L"")==0&&sandboxFirewall::allow()==0&&guardAllows(other,game,443,6),"no bound program: the lease stays");
    require(sandboxFirewall::guardSet(true,exempt)==0&&sandboxFirewall::guardInspect(&rules,&leases)==0&&rules==13&&leases==3,"replacing keeps one lease");
    // The service dies: Windows closes its dynamic sessions.
    for(auto it=sessions.begin();it!=sessions.end();){auto h=it->first;bool dynamic=it->second;++it;if(dynamic)fakeClose(h);}
    sandboxFirewall::guardLease=nullptr;sandboxFirewall::guardInstalled=false; // as in the restarted process
    require(!guardAllows(other,game,443,6)&&!guardAllows(other,game,9000,17),"service gone: no direct TCP or UDP");
    require(!guardAllows(other,router,53,17)&&!guardAllows(other,game,53,6),"service gone: no DNS, not even to the router");
    require(!leftover(41000)&&!leftover(42000)&&leftover(50000),"service gone: the last packets of relayed connections are held, other programs are untouched");
    require(guardAllows(other,router,445,6)&&guardAllows(other,host,8080,6)&&guardAllows(other,broadcast,67,17)&&guardAllows(other,0x7F000001,53,17,true),"service gone: local network, DHCP and loopback stay");
    require(guardAllows(remote,game,21116,17)&&guardAllows(remote,game,443,6)&&guardAllows(service,game,1080,6),"service gone: remote control and the service itself stay");
    require(guardAllows(other,game,0,1),"other protocols are not touched");
    // Restarted: the old block is still there; the new process takes over without a gap.
    require(sandboxFirewall::allow()==0&&!guardAllows(other,game,443,6),"a restarted service has to install its own guard first");
    require(sandboxFirewall::guardSet(false,exempt)==0&&guardAllows(other,game,443,6),"restart restores the lease");
    require(sandboxFirewall::guardInspect(&rules,&leases)==0&&rules==11&&leases==3,"old filters are replaced, not added to");
    captureFailed=true;require(sandboxFirewall::allow()!=0&&sandboxFirewall::withdraw()==0&&guardAllows(other,game,443,6),"failed capture: the driver still holds the packets, so Windows must not abort the connections");
    captureFailed=false;require(sandboxFirewall::allow()==0&&sandboxFirewall::guardInspect(&rules,&leases)==0&&leases==3,"capture replaced: still one lease");
    require(sandboxFirewall::guardWithdraw()==0&&!guardAllows(other,game,443,6)&&!guardAllows(other,router,445,6),"capture closed: blocked, and the local network too when it is not direct");
    require(guardAllows(other,router,67,17)&&!guardAllows(other,game,67,17),"DHCP only inside the local network");
    active=false;require(sandboxFirewall::guardRelay(43000)==0&&!guardAllows(other,game,443,6)&&!leftover(43000),"a relay port announced before the driver is open opens nothing");active=true;
    require(sandboxFirewall::allow()==0&&guardAllows(other,game,443,6),"capture started again: lease returns");
    failBlock=true;require(sandboxFirewall::guardSet(true,exempt)!=0,"failure surfaced");failBlock=false;
    require(guardAllows(other,game,443,6)&&sandboxFirewall::guardInspect(&rules,&leases)==0&&rules==11&&leases==3,"failed replacement keeps the running guard");
    require(sandboxFirewall::guardClear()==0&&guardAllows(other,game,443,6)&&sandboxFirewall::guardInspect(&rules,&leases)==0&&!rules&&!leases,"turning the global proxy off removes everything");
    active=false;captureFailed=false;
}
// VPN mode: only what goes into the adapter may pass while the service runs. A program that picks the real interface itself
// would show the real address, so for it the block counts at all times.
static void vpnGuardChecks(){
    constexpr UINT32 game=0xCB007114,router=0xC0A80101;constexpr UINT64 card=1,tunnel=77,second=78;const GUID& four=FWPM_LAYER_ALE_AUTH_CONNECT_V4;const GUID& six=FWPM_LAYER_ALE_AUTH_CONNECT_V6;
    const std::wstring service=sandboxFirewall::appIdPath(L"C:\\xa\\WindowSocks.Service.exe"),remote=sandboxFirewall::appIdPath(L"C:\\Remote\\RDxaomaoHost.exe"),other=sandboxFirewall::appIdPath(L"C:\\Games\\game.exe");
    const wchar_t exempt[]=L"C:\\xa\\WindowSocks.Service.exe\0C:\\Remote\\RDxaomaoHost.exe\0";
    auto passes=[&](const std::wstring& app,UINT32 address,UINT16 port,UINT8 protocol,UINT64 through){return guardAllows(app,address,port,protocol,false,four,50000,through);};
    UINT32 rules=0,leases=0;active=true;vpn::running=true;vpn::adapterLuid=tunnel;
    require(sandboxFirewall::guardSet(true,exempt)==0&&sandboxFirewall::guardInspect(&rules,&leases)==0&&leases==2,"VPN mode: a lease for the adapter only");
    require(passes(other,game,443,6,tunnel)&&passes(other,game,9000,17,tunnel)&&passes(other,game,53,17,tunnel),"VPN mode: everything may go into the adapter, names too");
    require(!passes(other,game,443,6,card)&&!passes(other,game,9000,17,card)&&!passes(other,router,53,17,card),"VPN mode: nothing goes past the adapter, not even a name to the router");
    require(!guardAllows(other,game,443,6,false,six),"VPN mode: IPv6 is refused at once, so programs change to IPv4");
    require(passes(other,router,445,6,card)&&passes(other,router,67,17,card)&&guardAllows(other,0x7F000001,53,17,true),"VPN mode: local network, DHCP and loopback stay");
    require(passes(remote,game,21116,17,card)&&passes(service,game,1080,6,card),"VPN mode: remote control and the service itself reach the outside");
    require(sandboxFirewall::guardSet(false,exempt)==0&&sandboxFirewall::guardInspect(&rules,&leases)==0&&leases==2&&passes(other,game,443,6,tunnel)&&!passes(other,router,445,6,card),"changed settings keep the lease");
    require(sandboxFirewall::replace(L"")==0&&sandboxFirewall::allow()==0&&sandboxFirewall::guardInspect(&rules,&leases)==0&&leases==2,"a check of the service does not add a lease");
    // A replaced adapter has a new identity: the lease has to follow it, and the old one must not stay.
    vpn::adapterLuid=second;require(sandboxFirewall::allow()==0&&passes(other,game,443,6,second)&&!passes(other,game,443,6,tunnel)&&sandboxFirewall::guardInspect(&rules,&leases)==0&&leases==2,"the lease follows a replaced adapter");
    // Between the two ways the block stays: classic capture ends, the adapter does not exist yet.
    require(sandboxFirewall::guardWithdraw()==0&&!passes(other,game,443,6,second)&&!passes(other,game,443,6,card),"engine closed: blocked");
    vpn::adapterLuid=0;require(sandboxFirewall::allow()==0&&sandboxFirewall::guardInspect(&rules,&leases)==0&&!leases,"no adapter, no lease");
    vpn::running=false;require(sandboxFirewall::allow()==0&&passes(other,game,443,6,card)&&guardAllows(other,game,443,6,false,six)&&sandboxFirewall::guardInspect(&rules,&leases)==0&&leases==3,"with the driver everything may pass, as the driver sees it");
    vpn::running=true;vpn::adapterLuid=tunnel;require(sandboxFirewall::guardWithdraw()==0&&sandboxFirewall::allow()==0&&!passes(other,game,443,6,card)&&passes(other,game,443,6,tunnel),"back to the adapter");
    // The service dies.
    for(auto it=sessions.begin();it!=sessions.end();){auto h=it->first;bool dynamic=it->second;++it;if(dynamic)fakeClose(h);}
    require(!passes(other,game,443,6,tunnel)&&!passes(other,game,443,6,card)&&passes(remote,game,21116,17,card),"service gone in VPN mode: programs wait, remote control stays");
    // The last packets of connections that a driver relayed before the change to the adapter, also when the service is killed
    // and a new one takes the block over. The same port number of a program that uses the adapter is not affected.
    auto leaves=[&](UINT16 port,UINT64 through){return guardAllows(L"",game,20037,6,false,FWPM_LAYER_OUTBOUND_TRANSPORT_V4,port,through);};
    sandboxFirewall::guardLease=nullptr;vpn::running=false;active=false;require(sandboxFirewall::guardRelay(57776)==0,"a driver's relay port");active=true;require(sandboxFirewall::allow()==0&&leaves(57776,card),"the relay answers while the driver sees it");
    require(sandboxFirewall::guardWithdraw()==0&&!leaves(57776,card),"the driver stops: its last packets are held");vpn::running=true;require(sandboxFirewall::allow()==0&&!leaves(57776,card)&&leaves(57776,tunnel)&&leaves(50000,card),"with the adapter they are still held, a program with that port is not");
    for(auto it=sessions.begin();it!=sessions.end();){auto h=it->first;bool dynamic=it->second;++it;if(dynamic)fakeClose(h);}
    sandboxFirewall::guardLease=nullptr;sandboxFirewall::guardInstalled=false;sandboxFirewall::relayPorts.clear(); // as in the restarted process
    require(sandboxFirewall::guardSet(true,exempt)==0&&!leaves(57776,card)&&leaves(57776,tunnel),"a restarted service holds what the killed one left");
    bool open=true;auto connected=[&](UINT16 port){return port==57776&&open;};
    require(sandboxFirewall::guardPrune(connected)==0&&!leaves(57776,card),"held while Windows has such a connection");open=false;require(sandboxFirewall::guardPrune(connected)==0&&leaves(57776,card)&&passes(other,game,443,6,tunnel)&&!passes(other,game,443,6,card),"then the port is free again, the block stays");
    require(sandboxFirewall::guardClear()==0&&filters.empty(),"turning it off leaves nothing");
    active=false;vpn::running=false;vpn::adapterLuid=0;
}
int main(int argc,char** argv){try{
    if(argc>1&&std::string(argv[1])=="guard"){guardChecks();vpnGuardChecks();require(sandboxFirewall::clear()==0&&filters.empty(),"fixture cleanup");printf("PASS: %u global guard assertions; fake BFE only.\n",assertions);return 0;}
    require(sandboxFirewall::replace(L"C:\\A.exe\0")==0,"initial persistent block");active=true;
    require(sandboxFirewall::allow()==0&&permitted(L"A.exe"),"initial A permit");track=true;
    if(argc>1&&std::string(argv[1])=="N4"){
        auto foreign=filters.begin()->second;foreign.id=++serial;foreign.provider.Data1^=1;filters[foreign.id]=foreign;
        auto otherLayer=filters.begin()->second;otherLayer.id=++serial;otherLayer.sublayer.Data1^=1;filters[otherLayer.id]=otherLayer;
        UINT32 b,p;require(sandboxFirewall::inspect(&b,&p)==0,"inspect");require(scoped&&IsEqualGUID(enumProvider,sandboxFirewall::provider),"N4 enumeration must specify the product provider");
        require(b==4&&p==4,"N4 inspect excludes foreign provider and foreign sublayer");
        track=false;require(sandboxFirewall::clear()==0&&filters.size()==2,"N4 cleanup preserves foreign provider/sublayer filters");filters.clear();
    }else{
        require(sandboxFirewall::replace(L"C:\\A.exe\0C:\\B.exe\0")==0,"replace AB");
        require(!gap&&permitted(L"A.exe")&&permitted(L"B.exe"),"N2 replace must retain A permit at every API boundary and immediately permit B");
        failPermit=true;require(sandboxFirewall::replace(L"C:\\A.exe\0C:\\B.exe\0C:\\C.exe\0")!=0,"permit failure surfaced");failPermit=false;
        require(!gap&&permitted(L"A.exe")&&permitted(L"B.exe")&&!permitted(L"C.exe"),"N2 failed new lease preserves old lease");
        require(sandboxFirewall::allow()==0&&permitted(L"C.exe"),"N2 allow retries changed images despite an existing lease");
        failBlock=true;require(sandboxFirewall::replace(L"C:\\A.exe\0")!=0,"block failure surfaced");failBlock=false;
        require(!gap&&permitted(L"C.exe"),"N2 failed block transaction retains old lease");
        require(sandboxFirewall::replace(L"C:\\A.exe\0")==0&&!gap&&!permitted(L"B.exe"),"N2 remove B keeps A permitted");
        failClose=true;require(sandboxFirewall::replace(L"C:\\A.exe\0C:\\B.exe\0")!=0,"old-session close failure surfaced");failClose=false;
        require(!gap&&permitted(L"A.exe"),"N2 close failure retains A");
        require(sandboxFirewall::allow()==0&&permitted(L"B.exe"),"N2 close failure is retryable");
        track=false;captureFailed=true;require(sandboxFirewall::allow()!=0&&!permitted(L"A.exe"),"unhealthy capture withdraws all permits");
    }
    track=false;require(sandboxFirewall::clear()==0&&filters.empty(),"fixture cleanup");
    printf("PASS: %u firewall assertions; fake BFE only.\n",assertions);return 0;
}catch(const std::exception& ex){fprintf(stderr,"FAIL: %s\n",ex.what());return 1;}}
