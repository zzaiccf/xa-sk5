// Exercises the production packet loop using the official parser/checksummer and
// fake receive/send functions. Never opens a WinDivert handle or changes routing.
#include <cstdio>
#include <stdexcept>
#include <future>
#include <random>
#include "../../native/WindowSocksNative.cpp"
#include <tlhelp32.h>

static unsigned checks=0,checksumCalls=0,sendCalls=0,batchSends=0,received=0,delivered=0;
static unsigned totalPackets=0;
static bool firstUnknown=false;
static bool malformedFirst=false;
static DWORD singleSendError=0,batchSendError=0;
static std::vector<uint8_t> fixture;
static WINDIVERT_ADDRESS lastAddress{};
static std::vector<uint8_t> lastPacket;
static decltype(wdChecksums) officialChecksums;
static void require(bool value,const char* message){++checks;if(!value)throw std::runtime_error(message);}
static BOOL fakeChecksums(void* p,UINT n,WINDIVERT_ADDRESS* a,UINT64 flags){++checksumCalls;return officialChecksums(p,n,a,flags);}
static BOOL fakeSend(HANDLE,const void* p,UINT n,UINT*,const WINDIVERT_ADDRESS* a){++sendCalls;lastPacket.assign((const uint8_t*)p,(const uint8_t*)p+n);lastAddress=*a;if(singleSendError){SetLastError(singleSendError);return FALSE;}return TRUE;}
static BOOL fakeShutdown(HANDLE,WINDIVERT_SHUTDOWN){return TRUE;}
static BOOL fakeClose(HANDLE){return TRUE;}
static BOOL fakeSendEx(HANDLE,const void* p,UINT n,UINT*,UINT64,const WINDIVERT_ADDRESS* a,UINT addrLength,OVERLAPPED*){
    ++batchSends;delivered+=addrLength/sizeof(WINDIVERT_ADDRESS);
    require(n==fixture.size()*(addrLength/sizeof(WINDIVERT_ADDRESS)),"batch lengths/addresses must match");
    for(UINT i=0;i<addrLength/sizeof(WINDIVERT_ADDRESS);i++){
        require(a[i].Timestamp==delivered-addrLength/sizeof(WINDIVERT_ADDRESS)+i+(firstUnknown?1:0),"packet/address order must be preserved");
        require(memcmp((const uint8_t*)p+i*fixture.size(),fixture.data(),fixture.size())==0,"direct packet must be unchanged");
    }
    if(batchSendError){DWORD error=batchSendError;batchSendError=0;SetLastError(error);return FALSE;}
    return TRUE;
}
static BOOL fakeRecvEx(HANDLE,void* p,UINT capacity,UINT* n,UINT64,WINDIVERT_ADDRESS* a,UINT* addrLength,OVERLAPPED*){
    if(received>=totalPackets){active=false;return FALSE;}
    UINT count=(std::min)({64u,totalPackets-received,capacity/(UINT)fixture.size(),*addrLength/(UINT)sizeof(WINDIVERT_ADDRESS)});
    for(UINT i=0;i<count;i++){
        memcpy((uint8_t*)p+i*fixture.size(),fixture.data(),fixture.size());
        if(firstUnknown&&received+i==0)put16((uint8_t*)p+i*fixture.size()+20,0);
        if(malformedFirst&&received+i==0)((uint8_t*)p)[i*fixture.size()]=0x40;
        a[i]={};a[i].Outbound=1;a[i].IPChecksum=a[i].TCPChecksum=a[i].UDPChecksum=1;a[i].Timestamp=received+i;
    }
    received+=count;*n=count*(UINT)fixture.size();*addrLength=count*sizeof(WINDIVERT_ADDRESS);return TRUE;
}
static std::vector<uint8_t> packet(bool udp=false,bool ipv6=false){
    std::vector<uint8_t> p(ipv6?60:40);p[0]=ipv6?0x60:0x45;
    if(ipv6){put16(p.data()+4,20);p[6]=udp?17:6;p[7]=64;p[8]=0x20;p[24]=0x20;p[39]=1;}
    else{put16(p.data()+2,40);p[8]=64;p[9]=udp?17:6;uint32_t src=inet_addr("192.0.2.1"),dst=inet_addr("198.51.100.1");memcpy(p.data()+12,&src,4);memcpy(p.data()+16,&dst,4);}
    auto off=ipv6?40:20;put16(p.data()+off,41001);put16(p.data()+off+2,443);
    if(udp)put16(p.data()+off+4,20);else{p[off+12]=0x50;p[off+13]=2;}
    return p;
}
static void reset(){Core_ReplacePolicy(nullptr,0,L"\0");received=delivered=batchSends=sendCalls=checksumCalls=0;tcpOwners.clear();firstUnknown=false;singleSendError=batchSendError=0;lastError=0;captureFailed=false;sandboxIdentityState=0;sandboxIdentityCache.clear();sandboxIdentityOrder.clear();retiredTuples.clear();retiredAliases.clear();retiredTupleCount=0;}
static uint32_t parentPid(){
    uint32_t parent=0;HANDLE snap=CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS,0);PROCESSENTRY32W e{};e.dwSize=sizeof(e);
    if(Process32FirstW(snap,&e))do{if(e.th32ProcessID==GetCurrentProcessId())parent=e.th32ParentProcessID;}while(Process32NextW(snap,&e));CloseHandle(snap);return parent;
}
static OwnerBatch tcpOwner(uint32_t pid,const std::vector<uint8_t>& p){
    OwnerBatch b;auto& table=b.tables[0];table.attempted=true;table.at=GetTickCount64();table.data.resize(sizeof(MIB_TCPTABLE_OWNER_PID));
    auto* t=(MIB_TCPTABLE_OWNER_PID*)table.data.data();t->dwNumEntries=1;auto& r=t->table[0];
    r.dwLocalAddr=word(p.data()+12);r.dwRemoteAddr=word(p.data()+16);r.dwLocalPort=htons(be16(p.data()+20));r.dwRemotePort=htons(be16(p.data()+22));r.dwOwningPid=pid;
    return b;
}
static void batchLoopChecks(){
    for(bool ipv6:{false,true})for(bool udp:{false,true}){
        reset();fixture=packet(udp,ipv6);totalPackets=1024;active=true;captureLoop();
        require(delivered==1024,"every direct packet must be sent");require(batchSends==16,"64 direct packets must use one send operation");
        require(checksumCalls==0,"valid unchanged checksums must not be recalculated");
    }
    reset();RouteRule direct{123456,0,42,2,0};Core_ReplaceRules(&direct,1);
    auto p=packet(true);OwnerBatch b;PassThroughBatch out;WINDIVERT_ADDRESS addr{};addr.IPChecksum=addr.UDPChecksum=1;
    require(processPacket(p,addr,b,&out),"inventory-only rules pass directly");require(b.queries==0,"inventory must not enumerate socket tables");
    require(out.addresses.size()==1,"inventory traffic stays direct");
    addr.UDPChecksum=0;require(processPacket(p,addr,b,&out),"offloaded packet still passes");
    require(checksumCalls==1,"offloaded/invalid checksums must still be completed");
}
static void sendFailureChecks(){
    reset();active=true;auto p=packet();WINDIVERT_ADDRESS addr{};addr.IPChecksum=addr.TCPChecksum=1;
    auto retained=std::make_shared<Flow>();retained->key={inet_addr("192.0.2.10"),inet_addr("198.51.100.10"),40000,443,6};retained->connected=true;
    flows[retained->key]=retained;
    singleSendError=ERROR_HOST_UNREACHABLE;
    require(!inject(p,addr,false),"a rejected packet must report injection failure");
    require(Core_IsRunning()!=0&&retained->alive,"a packet-local 1232 must not restart the engine or close unrelated relays");
    singleSendError=0;require(inject(p,addr,false),"later packets must still inject after 1232");
    auto droppedBefore=packetMetrics.expiredImpostors.load();
    for(bool ipv6:{false,true})for(uint8_t hop:{0,1,2}){
        auto expired=packet(false,ipv6);expired[ipv6?7:8]=hop;addr.Impostor=1;unsigned before=sendCalls;
        require(inject(expired,addr,false)==(hop>1),"impostor loop protection must reject only exhausted TTL/HopLimit");
        require(sendCalls==before+(hop>1?1:0),"expired impostors must not enter the driver");
        PassThroughBatch filtered;filtered.append(expired,addr);
        require(filtered.addresses.size()==(hop>1?1:0),"expired impostors must not poison a pass-through batch");
        addr.Impostor=0;require(inject(expired,addr,false),"ordinary low-TTL packets must retain Windows routing behavior");
    }
    require(packetMetrics.expiredImpostors==droppedBefore+8,"expired-impostor diagnostics must count both injection paths");
    singleSendError=ERROR_INVALID_HANDLE;require(!inject(p,addr,false)&&Core_IsRunning()==0,"invalid capture handles must remain fatal");
    flows.clear();retained.reset();reset();fixture=packet();totalPackets=192;active=true;batchSendError=ERROR_HOST_UNREACHABLE;captureLoop();
    require(received==192&&batchSends==3&&lastError==0,"batch 1232 must allow later receive batches without re-sending the rejected batch");
    reset();fixture=packet();totalPackets=192;active=true;batchSendError=ERROR_INVALID_HANDLE;captureLoop();
    require(received==64&&batchSends==1&&lastError==ERROR_INVALID_HANDLE,"fatal batch errors must still stop capture");
    reset();active=false;
}
static void policyChecks(uint32_t pid,uint64_t birth){
    reset();
    require(Core_ReplacePolicyEx2(nullptr,0,L"\0",19,2,1,1,L"RDxaomaoHost.exe\0",0,0,0)==1,"remote direct policy during quarantine");
    const auto stale=std::make_pair(pid,birth+1);
    require(!remoteControlProcess(stale.first,stale.second),"unconfirmed identity must not receive a direct exception");
    require(remoteCache.find(stale)==remoteCache.end(),"a failed identity check must be retried on the next packet");
    reset();Core_SetProxy(910,"127.0.0.1",1080,"","");RouteRule rule{pid,910,birth,1,0};Core_ReplacePolicy(&rule,1,L"\0");
    auto p=packet();WINDIVERT_ADDRESS addr{};addr.IPChecksum=addr.TCPChecksum=1;PassThroughBatch out;auto ownerTable=tcpOwner(pid,p);
    require(processPacket(p,addr,ownerTable,&out),"known blocked owner is classified");
    require(out.addresses.empty()&&sendCalls==0,"paused rules never become direct traffic");
    rule.blocked=0;Core_ReplacePolicy(&rule,1,L"\0");ownerTable=tcpOwner(pid,p);
    require(processPacket(p,addr,ownerTable,&out),"proxy SYN is classified");
    require(sendCalls==1&&checksumCalls==1,"rewritten SYN must be injected with fresh checksums");
    require(lastAddress.Outbound==0&&be16(lastPacket.data()+22)==listenPort,"proxy SYN must target the local relay");
    require(!flows.empty()&&flows.begin()->second->alive,"a routed flow must exist");
    rule.blocked=1;Core_ReplacePolicy(&rule,1,L"\0");require(!flows.begin()->second->alive,"pause must close an existing proxy flow immediately");
    {std::lock_guard lk(flowMutex);flows.clear();aliases.clear();}
    Core_ReplacePolicy(nullptr,0,L"Ld9BoxHeadless.exe\0");RouteRule found{};
    require(policyAction(pid,birth,false,found)==0,"unrelated executable stays direct");require(!guardResults.empty(),"guard decision must be cached");
    auto count=guardResults.size();Core_ReplacePolicy(nullptr,0,L"Ld9BoxHeadless.exe\0");require(guardResults.size()==count,"identical monitor policies must preserve classification cache");
    wchar_t path[32768];DWORD n=32768;HANDLE process=OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION,FALSE,pid);
    require(process&&QueryFullProcessImageNameW(process,0,path,&n),"parent image must be readable");CloseHandle(process);
    Core_SetGuards((std::wstring(path)+L'\0'+L'\0').c_str());
    require(policyAction(pid,birth,false,found)==2,"changing guards must invalidate a cached direct result");
    Core_ClearGuards();require(policyAction(pid,birth,false,found)==0,"clearing guards restores direct traffic");
    // Simulated ambiguous owners retain the existing fail-closed policy.
    OwnerBatch ambiguous;auto& table=ambiguous.tables[1];table.attempted=true;table.at=GetTickCount64();table.data.resize(sizeof(MIB_UDPTABLE_OWNER_MODULE)+sizeof(MIB_UDPROW_OWNER_MODULE));
    auto* t=(MIB_UDPTABLE_OWNER_MODULE*)table.data.data();t->dwNumEntries=2;
    for(unsigned i=0;i<2;i++){t->table[i]={};t->table[i].dwLocalPort=htons(41001);t->table[i].dwOwningPid=pid;t->table[i].liCreateTimestamp.QuadPart=birth+i;}
    uint64_t socketBirth=0;Key key{inet_addr("192.0.2.1"),inet_addr("198.51.100.1"),41001,443,17};
    require(owner(key,socketBirth,false,&ambiguous)==UINT32_MAX,"same-port sockets with different births must remain ambiguous");
}
static void concurrentActivityChecks(){
    reset();
    auto add=[](uint8_t protocol,uint16_t port,uint64_t last,bool alive=true,bool gateway=true){
        auto f=std::make_shared<Flow>();f->key={inet_addr("192.0.2.1"),inet_addr("198.51.100.1"),port,443,protocol};
        f->gatewayInterface=gateway?1:0;f->last=last;f->alias=port;if(!alive){f->close();f->closedAt=last;quarantine(f->key,f->alias,last);}
        flows[f->key]=f;aliases[f->alias]=f;return f;
    };
    // Model an activity update arriving after prune sampled its clock. Future
    // timestamps make this real cleanup-path regression deterministic.
    const uint64_t now=3600000;
    auto tcp=add(6,42001,now+60000),udp=add(17,42002,now+60000);
    auto closed=add(6,42003,now+60000,false);
    auto opening=add(6,42004,now,true,false);opening->opened=now+60000;
    prune(now);
    require(tcp->alive&&flows.count(tcp->key)&&aliases.count(tcp->alias),"concurrent TCP activity must not underflow into idle expiration");
    require(udp->alive&&flows.count(udp->key),"concurrent UDP activity must not underflow into idle expiration");
    require(retiredTuples.count(closed->key),"recently closed flow must retain its grace period despite a newer activity timestamp");
    require(opening->alive,"a flow opened after the cleanup clock sample must retain its socket discovery grace period");
    tcp->last=now;udp->last=now;closed->last=now;opening->gatewayInterface=1;
    prune(now);require(flows.size()==3,"recent activity and closed-flow grace periods must be retained");
    tcp->last=now-1800000;udp->last=now-60000;closed->last=now-240000;
    prune(now);require(flows.size()==3,"cleanup must honor the exact idle and closed-grace boundaries");
    prune(now+1);
    require(!tcp->alive&&!udp->alive&&flows.size()==1&&flows.count(opening->key),"truly idle TCP/UDP and expired closed flows must still be removed");
    require(aliases.size()==1&&aliases.count(opening->alias),"cleanup must release only expired flow aliases");
    flows.clear();aliases.clear();
}
static void socketReuseChecks(){
    reset();sockaddr_in a{};a.sin_family=AF_INET;a.sin_addr.s_addr=inet_addr("127.0.0.1");int n=sizeof(a);
    SOCKET s=socket(AF_INET,SOCK_DGRAM,IPPROTO_UDP);require(bind(s,(sockaddr*)&a,n)==0,"UDP fixture must bind");getsockname(s,(sockaddr*)&a,&n);
    Key key{a.sin_addr.s_addr,inet_addr("198.51.100.1"),ntohs(a.sin_port),443,17};OwnerBatch first;uint64_t oldBirth=0;
    require(owner(key,oldBirth,false,&first)==GetCurrentProcessId()&&oldBirth,"first socket must be identified");
    closesocket(s);Sleep(20);s=socket(AF_INET,SOCK_DGRAM,IPPROTO_UDP);require(bind(s,(sockaddr*)&a,n)==0,"UDP port must be reusable");
    OwnerBatch second;uint64_t newBirth=0;require(owner(key,newBirth,false,&second)==GetCurrentProcessId()&&newBirth!=oldBirth,"next batch must identify the replacement socket's creation time");
    require(first.queries==1&&second.queries==1,"ownership snapshots must be scoped to each batch");closesocket(s);
}
static void followedTreeChecks(uint32_t pid,uint64_t birth){
    reset();require(parentOf(GetCurrentProcessId(),created(GetCurrentProcessId()))==pid,"direct parent query must agree with an independent Toolhelp snapshot");
    require(parentOf(pid,birth+1)==0,"parent query must reject a recycled process identity");
    RouteRule root{123456789,910,42,1,1};Core_ReplacePolicy(&root,1,L"\0");RouteRule found{};
    require(policyAction(pid,birth,false,found)==0,"unrelated traffic stays direct under a followed process rule");
    // Invalidate the one-second negative result on every call. This exercises the
    // real ancestry fallback, which the old inventory-only benchmark never did.
    double longest=0;auto start=std::chrono::steady_clock::now();
    for(int i=0;i<100;i++){
        unrelatedProcesses.clear();auto one=std::chrono::steady_clock::now();
        require(policyAction(pid,birth,false,found)==0,"repeated ancestry lookup must preserve unrelated routing");
        longest=(std::max)(longest,std::chrono::duration<double,std::milli>(std::chrono::steady_clock::now()-one).count());
    }
    auto ms=std::chrono::duration<double,std::milli>(std::chrono::steady_clock::now()-start).count();
    require(ms<1000,"100 uncached ancestry lookups must not monopolize the packet thread for seconds");
    printf("followed_tree_uncached: 100 lookups, %.3f ms total, %.3f ms max\n",ms,longest);
    // A real child must inherit even when Windows job assignment is unavailable.
    // Set the test rule without creating a job, then use an independent Win32 child.
    rules={{GetCurrentProcessId(),910,created(GetCurrentProcessId()),1,1}};unrelatedProcesses.clear();
    wchar_t system[MAX_PATH];GetSystemDirectoryW(system,MAX_PATH);std::wstring executable=std::wstring(system)+L"\\ping.exe";
    std::wstring command=L"\""+executable+L"\" -n 60 127.0.0.1";STARTUPINFOW si{};si.cb=sizeof(si);PROCESS_INFORMATION pi{};
    require(CreateProcessW(executable.c_str(),command.data(),nullptr,nullptr,FALSE,CREATE_NO_WINDOW,nullptr,nullptr,&si,&pi)!=0,"live child fixture must launch");
    uint64_t childBirth=created(pi.dwProcessId);int inherited=policyAction(pi.dwProcessId,childBirth,false,found);
    TerminateProcess(pi.hProcess,0);WaitForSingleObject(pi.hProcess,5000);CloseHandle(pi.hThread);CloseHandle(pi.hProcess);
    require(childBirth&&inherited==2&&found.proxy==910,"real child must inherit the paused parent through point queries without a job");
    reset();
}
static void retryChecks(){
    reset();RouteRule rule{123456,0,42,1,0};Core_ReplaceRules(&rule,1);
    auto p=packet(true);put16(p.data()+20,0);WINDIVERT_ADDRESS addr{};OwnerBatch b;PassThroughBatch out;
    require(!processPacket(p,addr,b,&out),"unknown owner must be deferred, never passed directly");require(out.addresses.empty(),"unknown owner must not bypass a managed rule");
    for(int i=0;i<300;i++)deferPacket(p,addr);require(deferredPackets.size()==256,"retry queue must be bounded");
    active=true;std::thread worker(retryLoop);Sleep(5);auto start=std::chrono::steady_clock::now();active=false;retryWake.notify_all();worker.join();
    require(std::chrono::steady_clock::now()-start<std::chrono::seconds(1),"stop must interrupt retries promptly");
    {std::lock_guard lk(retryMutex);deferredPackets.clear();}
    // One unresolved datagram in a busy receive batch must not hold the 63 known
    // packets behind its retry timer. Use a real wildcard-bound fixture socket.
    reset();Core_ReplaceRules(&rule,1);SOCKET s=socket(AF_INET,SOCK_DGRAM,IPPROTO_UDP);sockaddr_in a{};a.sin_family=AF_INET;
    require(bind(s,(sockaddr*)&a,sizeof(a))==0,"mixed batch fixture must bind");int size=sizeof(a);getsockname(s,(sockaddr*)&a,&size);
    fixture=packet(true);put16(fixture.data()+20,ntohs(a.sin_port));firstUnknown=true;totalPackets=64;active=true;captureLoop();
    require(delivered==63&&batchSends==1,"unknown ownership must not delay forwarding the known packets in its batch");
    require(deferredPackets.size()==1,"only the unresolved packet should enter the retry queue");
    {std::lock_guard lk(retryMutex);deferredPackets.clear();}closesocket(s);
}
static void reportBenchmark(){
    reset();fixture=packet(true);totalPackets=64000;auto start=std::chrono::steady_clock::now();active=true;captureLoop();
    auto elapsed=std::chrono::duration<double,std::milli>(std::chrono::steady_clock::now()-start).count();
    printf("inventory_packet_loop: %u packets, %u receive/send batches, %.3f ms (driver calls simulated)\n",delivered,batchSends,elapsed);
    sockaddr_in a{};a.sin_family=AF_INET;a.sin_addr.s_addr=inet_addr("127.0.0.1");SOCKET s=socket(AF_INET,SOCK_DGRAM,IPPROTO_UDP);bind(s,(sockaddr*)&a,sizeof(a));int size=sizeof(a);getsockname(s,(sockaddr*)&a,&size);
    Key key{a.sin_addr.s_addr,inet_addr("198.51.100.1"),ntohs(a.sin_port),443,17};
    start=std::chrono::steady_clock::now();unsigned queries=0;
    for(int i=0;i<300;i++){OwnerBatch b;for(int j=0;j<64;j++){uint64_t birth=0;require(owner(key,birth,false,&b)==GetCurrentProcessId(),"batched UDP lookup must retain correct ownership");}queries+=b.queries;}
    auto us=std::chrono::duration<double,std::micro>(std::chrono::steady_clock::now()-start).count()/19200;
    printf("udp_batched_owner: %.3f us/packet, %u snapshots/19200 lookups\n",us,queries);closesocket(s);
}
static void shutdownChecks(){
    reset();wdShutdown=fakeShutdown;wdClose=fakeClose;DWORD before=0,after=0;GetProcessHandleCount(GetCurrentProcess(),&before);
    for(int i=0;i<10;i++){
        // Core_Stop owns the actual production retry/prune threads. The only
        // replaced components are the driver syscalls; no driver is installed.
        WSADATA ws;WSAStartup(MAKEWORD(2,2),&ws);divert=(HANDLE)1;active=true;
        retryThread=std::thread(retryLoop);pruneThread=std::thread(pruneLoop);
        auto start=std::chrono::steady_clock::now();Core_Stop();
        require(std::chrono::steady_clock::now()-start<std::chrono::seconds(1),"Core_Stop must wake both helper threads promptly");
        require(!active&&!retryThread.joinable()&&!pruneThread.joinable()&&deferredPackets.empty(),"stop must release all helper threads and queued packets");
    }
    GetProcessHandleCount(GetCurrentProcess(),&after);require(after<=before+2,"repeated start/stop must not leak thread/event handles");
}
static void telemetryChecks(){
    startTelemetry();require(telemetryPath.empty(),"ordinary applications/tests must not start persistent service telemetry");
    wchar_t temp[MAX_PATH];GetTempPathW(MAX_PATH,temp);std::wstring directory=std::wstring(temp)+L"WindowSocksNative-"+std::to_wstring(GetCurrentProcessId())+L"-"+std::to_wstring(GetTickCount64());
    require(CreateDirectoryW(directory.c_str(),nullptr)!=0,"isolated telemetry directory must be created");
    auto write=[&](const std::wstring& name){FILE* file=nullptr;_wfopen_s(&file,(directory+L"\\"+name).c_str(),L"wb");require(file!=nullptr,"telemetry fixture must open");fputs("fixture",file);fclose(file);};
    for(unsigned i=0;i<18;i++)write(L"packet-history-"+std::to_wstring(i)+L".jsonl");write(L"user-document.txt");
    telemetryDirectory=directory;telemetryPath=directory+L"\\packet-overflow.jsonl";FILE* large=nullptr;_wfopen_s(&large,telemetryPath.c_str(),L"wb");require(large!=nullptr,"overflow fixture must open");_fseeki64(large,8*1024*1024+1,SEEK_SET);fputc('x',large);fclose(large);
    saveTelemetry();require(telemetryPath.find(L"packet-overflow.jsonl")==std::wstring::npos,"full telemetry log must rotate instead of stopping records");
    WIN32_FIND_DATAW entry{};HANDLE find=FindFirstFileW((directory+L"\\packet-*.jsonl").c_str(),&entry);unsigned count=0;
    if(find!=INVALID_HANDLE_VALUE){do{++count;}while(FindNextFileW(find,&entry));FindClose(find);}
    require(count==16,"rotation must retain only sixteen generated segments");require(GetFileAttributesW((directory+L"\\user-document.txt").c_str())!=INVALID_FILE_ATTRIBUTES,"rotation must preserve unrelated documents");
    FILE* file=nullptr;_wfopen_s(&file,telemetryPath.c_str(),L"rb");require(file!=nullptr,"new telemetry segment must contain a record");char line[4096]{};bool written=fgets(line,sizeof(line),file)!=nullptr;
    require(written&&strstr(line,"\"native\":\"" XA_VERSION "\"")&&strstr(line,"\"ageMaxUs\""),"rotated record must include version and queue timing");
    require(fgets(line,sizeof(line),file)!=nullptr&&strstr(line,"\"detail\":true"),"packet detail record must remain available");
    require(fgets(line,sizeof(line),file)!=nullptr&&strstr(line,"\"relay\":true")&&strstr(line,"\"tcpQueueMaxUs\"")&&strstr(line,"\"tcpWouldBlock\"")&&strstr(line,"\"tcpStallTimeouts\""),"relay waiting and timeout counters must be persisted for remote diagnostics");
    fclose(file);
    telemetryPath.clear();telemetryDirectory.clear();
    // Delete only files in this exact directory created above; no recursive move/delete.
    find=FindFirstFileW((directory+L"\\*").c_str(),&entry);if(find!=INVALID_HANDLE_VALUE){do{if(!(entry.dwFileAttributes&FILE_ATTRIBUTE_DIRECTORY))DeleteFileW((directory+L"\\"+entry.cFileName).c_str());}while(FindNextFileW(find,&entry));FindClose(find);}require(RemoveDirectoryW(directory.c_str())!=0,"isolated telemetry files must be cleaned up");
}
static void p05Checks(){
    reset(); auto p=packet();p[33]=0x11;
    auto f=std::make_shared<Flow>();f->key={word(p.data()+12),word(p.data()+16),41001,443,6};
    f->rule={UINT32_MAX-1,910,42,0,0};f->alias=42000;f->close();
    flows[f->key]=f;aliases[f->alias]=f;
    RouteRule r=f->rule;Core_ReplacePolicy(&r,1,L"\0");
    WINDIVERT_ADDRESS a{};a.IPChecksum=a.TCPChecksum=1;PassThroughBatch out;auto owners=tcpOwner(r.pid,p);
    require(processPacket(p,a,owners,&out),"P0-5 exited TCP tail must be classified");
    require(out.addresses.empty()&&sendCalls==0,"P0-5 exited managed FIN must never escape directly");
    p[33]=4;owners=tcpOwner(r.pid,p);require(processPacket(p,a,owners,&out)&&out.addresses.empty(),"P0-5 exited RST must never escape directly");
    flows.clear();aliases.clear();reset();p=packet();put16(p.data()+20,listenPort);owners=tcpOwner(GetCurrentProcessId(),p);
    require(processPacket(p,a,owners,&out)&&out.addresses.empty()&&sendCalls==0,"P0-5 orphan relay packet must be dropped");
    retiredListenerPorts[17000]=GetTickCount64();put16(p.data()+20,17000);owners=tcpOwner(GetCurrentProcessId(),p);
    require(processPacket(p,a,owners,&out)&&out.addresses.empty()&&sendCalls==0,"P0-5 retired listener port must never regain the service direct exemption");retiredListenerPorts.clear();
    reset();RouteRule prior{UINT32_MAX-1,910,42,1,0},found{};Core_ReplacePolicy(&prior,1,L"unrelated.exe\0");
    require(policyAction(prior.pid,0,false,found)==2,"P0-5 unknown birth for a managed PID must fail closed");
    reset();f->last=1000;f->closedAt=1000;quarantine(f->key,f->alias,1000);flows[f->key]=f;aliases[f->alias]=f;prune(7000);
    require(retiredAliases.count(f->alias),"P0-5 relay alias must remain quarantined for TCP TIME_WAIT");
    prune(241001);require(!retiredAliases.count(f->alias),"P0-5 alias quarantine must eventually expire");flows.clear();aliases.clear();reset();
}
static void p06Checks(uint32_t pid,uint64_t birth){
    reset();Core_SetProxy(910,"127.0.0.1",1080,"","");RouteRule exemption{pid,0,birth,3,0},found{};
    Core_ReplacePolicyEx2(&exemption,1,L"\0",910,0,0,0,L"\0",0,0,0);require(policyAction(pid,birth,false,found)==0,"P0-6 guard exemption is direct when global is off");
    Core_ReplacePolicyEx2(&exemption,1,L"\0",910,1,0,0,L"\0",0,0,0);require(policyAction(pid,birth,false,found)==1&&found.proxy==910,"P0-6 guard exemption must use the global proxy");
    require(policyAction(pid,birth,true,found)==2,"P0-6 exempt IPv6 must retain global blocking");
    Core_ReplacePolicyEx2(&exemption,1,L"\0",910,2,0,0,L"\0",0,0,0);require(policyAction(pid,birth,false,found)==2,"P0-6 unhealthy global must block exempt targets");reset();
}
static void p04Checks(){
    reset();active=true;lastError=ERROR_INVALID_DATA;
    require(Core_IsRunning()!=0,"P0-4 diagnostic parser error must not mark healthy capture as stopped");
    lastError=0;singleSendError=ERROR_INVALID_PARAMETER;auto p=packet();WINDIVERT_ADDRESS a{};
    require(!inject(p,a,false)&&Core_IsRunning()!=0,"P0-4 packet rejection must not tear down all flows");
    gatewayError=ERROR_ACCESS_DENIED;require(Core_IsRunning()!=0,"P0-4 gateway errors must not mark host capture failed");gatewayError=0;
    reset();fixture=packet();totalPackets=128;firstUnknown=true;malformedFirst=true;active=true;auto before=packetMetrics.parseErrors.load();captureLoop();
    require(received==128&&delivered==127&&packetMetrics.parseErrors==before+1&&!captureFailed,"P0-4 malformed packet must not discard later valid packets in its batch");
    malformedFirst=false;reset();active=false;
}
static void p01Checks(uint32_t pid,uint64_t birth){
    reset();Core_SetGuards(L"@box:Xa_0123456789abcdef01234567\0");
    sandboxIdentityQuery=[](uint32_t,uint64_t,std::wstring& box){box=L"Xa_0123456789abcdef01234567";return 1;};
    RouteRule found{};
    require(policyAction(pid,birth,false,found)==2,"P0-1 service-created sandbox member must block before discovery even outside game directory");
    require(policyAction(pid,birth,true,found)==2,"P0-1 undiscovered sandbox IPv6 must block");
    sandboxIdentityQuery=[](uint32_t,uint64_t,std::wstring& box){box.clear();return 0;};
    require(policyAction(pid,birth+1,false,found)==0,"P0-1 outside same-image process must stay direct");
    sandboxIdentityQuery={};reset();
}
static void r3Checks(uint32_t pid,uint64_t birth){
    reset();Core_SetGuards(L"@box:Xa_0123456789abcdef01234567\0");
    sandboxIdentityState=1;sandboxIdentityCache.clear();sandboxIdentityQuery=[](uint32_t,uint64_t,std::wstring&){return -1;};
    RouteRule found{};
    require(policyAction(pid,birth,false,found)==0,"R3 missing or incompatible identity driver must not block unrelated host traffic");
    require(sandboxIdentityState==1,"N1 a single PID error must not change global driver health");
    auto key=std::make_pair(pid,birth);int attempts=0;
    sandboxIdentityQuery=[&](uint32_t,uint64_t,std::wstring&){++attempts;return 0;};
    pendingSandbox(pid,birth);require(attempts==0,"N1 unknown PID retry must back off");
    sandboxIdentityCache[key].checked=GetTickCount64()-500;
    pendingSandbox(pid,birth);require(attempts==1,"N1 unknown PID retries after 500ms");
    sandboxDriverFailures=0;recordSandboxDriverHealth(-1,1000);require(sandboxIdentityState==1,"N1 first driver failure keeps established routes");
    recordSandboxDriverHealth(-1,6000);require(sandboxIdentityState==1,"N1 second driver failure keeps established routes");
    recordSandboxDriverHealth(-1,11000);require(sandboxIdentityState==-1,"N1 third driver failure pauses managed routes");
    recordSandboxDriverHealth(1,16000);require(sandboxIdentityState==1&&sandboxDriverFailures==0,"N1 driver recovery automatically resumes existing identities");
    recordSandboxDriverHealth(-1,20000);recordSandboxDriverHealth(-1,35000);require(sandboxIdentityState==-1,"N1 15 second outage also reaches threshold");
    recordSandboxDriverHealth(1,40000);
    sandboxIdentityCache.clear();sandboxIdentityQuery=[](uint32_t,uint64_t,std::wstring&){return -2;};
    pendingSandbox(pid,birth);require(sandboxIdentityState==1&&sandboxDriverCheckRequested,"N1 packet path requests control-thread driver check without changing global health");
    sandboxIdentityState=-1;
    RouteRule boxed{pid,910,birth,0,8};Core_SetProxy(910,"127.0.0.1",1080,"","");Core_ReplacePolicy(&boxed,1,L"\0");
    require(policyAction(pid,birth,false,found)==2,"R3 verified sandbox members must block immediately on identity failure");
    Core_ReplacePolicy(nullptr,0,L"@box:Xa_0123456789abcdef01234567\0");sandboxIdentityCache.clear();sandboxIdentityOrder.clear();
    sandboxIdentityQuery=[](uint32_t,uint64_t,std::wstring&){return 0;};
    for(uint32_t i=1;i<=5000;i++)pendingSandbox(i,100);
    require(sandboxIdentityCache.size()==4096,"R3 cache pressure must evict incrementally, not discard all confirmed host identities");
    sandboxIdentityQuery={};reset();
}
static void r5Checks(){
    reset();Core_SetGuards(L"unrelated.exe\0");RouteRule found{};
    require(policyAction(4,0,false,found)==0,"R5 System without a managed identity must not be blocked by unrelated guards");
    require(policyAction(UINT32_MAX-1,0,false,found)==0,"R5 an unmanaged PPL/unknown-birth process must keep its existing policy");
    RouteRule known{UINT32_MAX-1,910,123,1,0};Core_ReplacePolicy(&known,1,L"unrelated.exe\0");
    require(policyAction(known.pid,0,false,found)==2,"R5 a previously managed PID with unknown birth must remain blocked");
    reset();
}
static std::vector<std::string> recoverySteps;
static bool recoveryOpenFails=false;
static HANDLE recoveryOpen(const char*,WINDIVERT_LAYER,INT16 priority,UINT64 flags){
    recoverySteps.push_back("open");require(priority!=capturePriority&&flags==0,"R8 replacement must intercept at a distinct priority");
    if(recoveryOpenFails){SetLastError(ERROR_ACCESS_DENIED);return INVALID_HANDLE_VALUE;}
    return (HANDLE)(uintptr_t)0x9876;
}
static BOOL recoveryShutdown(HANDLE,WINDIVERT_SHUTDOWN){recoverySteps.push_back("shutdown");return TRUE;}
static BOOL recoveryClose(HANDLE){recoverySteps.push_back("close");return TRUE;}
static void r8Checks(){
    reset();auto savedOpen=wdOpen;auto savedShutdown=wdShutdown;auto savedClose=wdClose;auto savedDivert=divert;
    wdOpen=recoveryOpen;wdShutdown=recoveryShutdown;wdClose=recoveryClose;
    active=true;captureFailed=false;recoverySteps.clear();
    require(Core_ReplaceCapture()==1&&recoverySteps.empty(),"R8 healthy capture must not restart");
    captureFailed=true;recoveryOpenFails=true;
    require(Core_ReplaceCapture()==0&&recoverySteps==std::vector<std::string>{"open"},"R8 failed replacement must not close the old handle");
    recoveryOpenFails=false;recoverySteps.clear();totalPackets=0;
    require(Core_ReplaceCapture()==1,"R8 capture replacement must start");
    if(captureThread.joinable())captureThread.join();
    require(recoverySteps==std::vector<std::string>{"open","shutdown","close"},"R8 new capture must exist before old capture stops");
    active=false;divert=savedDivert;wdOpen=savedOpen;wdShutdown=savedShutdown;wdClose=savedClose;reset();
}
static void r4Checks(){
    reset();flows.clear();aliases.clear();
    for(unsigned i=0;i<20000;i++){
        auto f=std::make_shared<Flow>();f->key={htonl(i+1),inet_addr("198.51.100.88"),40000,443,6};
        f->close();flows[f->key]=f;
    }
    auto p=packet();p[33]=16;WINDIVERT_ADDRESS addr{};addr.IPChecksum=addr.TCPChecksum=1;
    std::vector<uint64_t> times;OwnerBatch owners;PassThroughBatch out;
    for(int n=0;n<30000;n++){out.addresses.clear();out.bytes.clear();auto start=qpcUs();processPacket(p,addr,owners,&out);times.push_back(qpcUs()-start);}
    std::sort(times.begin(),times.end());printf("R4 20000 closed tuples classify p99=%llu us, p50=%llu us\n",times[times.size()*99/100],times[times.size()/2]);
    prune();require(flows.empty(),"R4 closed tuples must not retain full Flow objects after pruning");
    std::unique_lock held(flowMutex);
    auto future=std::async(std::launch::async,[&](){OwnerBatch b;PassThroughBatch direct;return processPacket(p,addr,b,&direct)&&direct.addresses.size()==1;});
    bool unblocked=future.wait_for(std::chrono::milliseconds(200))==std::future_status::ready;held.unlock();
    require(future.get()&&unblocked,"R4 unrelated host traffic without live flows must not wait for flowMutex");
    for(unsigned i=0;i<40000;i++){
        auto f=std::make_shared<Flow>();f->key={htonl(i+1),inet_addr("198.51.100.89"),40000,443,6};f->close();flows[f->key]=f;
    }
    uint32_t pid=parentPid();RouteRule r{pid,910,created(pid),0,0};Core_SetProxy(910,"127.0.0.1",1080,"","");Core_ReplacePolicy(&r,1,L"\0");
    auto syn=packet();auto ownerTable=tcpOwner(pid,syn);auto before=sendCalls;
    require(processPacket(syn,addr,ownerTable)&&sendCalls==before+1,"R4 40000 closed tuples cannot consume the live-flow admission limit");
    flows.clear();aliases.clear();reset();
    Key closed{inet_addr("192.0.2.55"),inet_addr("198.51.100.55"),44000,443,6};
    quarantine(closed,44000,2000);quarantine(closed,44000,1000);
    require(retiredTuples[closed].expiry==242000&&retiredAliases[44000]==242000,"R4 a late old close must not shorten a newer tuple or alias quarantine");reset();
}
static void r6Checks(uint32_t pid,uint64_t birth){
    reset();Core_SetProxy(910,"127.0.0.1",1080,"","");RouteRule sandbox{pid,910,birth,0,13};
    require(Core_ReplacePolicy(&sandbox,1,L"\0")==1,"R6 sandbox ancestry must support the no-Job flag");
    require(!processJobs.count({pid,birth}),"R6 sandbox identity must never be assigned to an xa sk5 Job");
    require(processLifetimes.count({pid,birth})==1,"R6 sandbox ancestry still pins root lifetime");
    wchar_t system[MAX_PATH];GetSystemDirectoryW(system,MAX_PATH);std::wstring executable=std::wstring(system)+L"\\ping.exe";
    std::wstring command=L"\""+executable+L"\" -n 60 127.0.0.1";STARTUPINFOW si{};si.cb=sizeof(si);PROCESS_INFORMATION pi{};
    require(CreateProcessW(executable.c_str(),command.data(),nullptr,nullptr,FALSE,CREATE_NO_WINDOW,nullptr,nullptr,&si,&pi)!=0,"R6 child fixture launches");
    RouteRule found{};int action=route(pi.dwProcessId,created(pi.dwProcessId),false,found);
    TerminateProcess(pi.hProcess,0);WaitForSingleObject(pi.hProcess,5000);CloseHandle(pi.hThread);CloseHandle(pi.hProcess);
    require(action==1&&found.proxy==910,"R6 no-Job sandbox child must retain ancestry routing");reset();
}
static void localSandboxChecks(uint32_t pid,uint64_t birth){
    reset();sandboxIdentityState=1;Core_SetProxy(910,"127.0.0.1",1080,"","");
    RouteRule entries[]={{pid,0,birth,2,13},{4242424242u,910,42,0,13}};RouteRule found{};
    const wchar_t* guards=L"@box:Xa_0123456789abcdef01234567\0";
    require(Core_ReplacePolicyEx(entries,2,guards,910,1,0)==1,"local and proxy sandbox rules coexist with global proxy");
    sandboxIdentityQuery=[](uint32_t,uint64_t,std::wstring& box){box=L"Xa_0123456789abcdef01234567";return 1;};
    require(policyAction(pid,birth,false,found)==3&&found.proxy==0,"explicit local sandbox bypasses global proxy for IPv4");
    require(policyAction(pid,birth,true,found)==3,"explicit local sandbox permits local IPv6");
    require(policyAction(4242424242u,42,false,found)==1&&found.proxy==910,"other sandbox retains fixed SOCKS route");
    require(policyAction(4242424242u,42,true,found)==2,"proxied sandbox IPv6 remains fail closed");
    auto p=packet();auto original=p;WINDIVERT_ADDRESS address{};address.Outbound=1;address.IPChecksum=address.TCPChecksum=address.UDPChecksum=1;
    auto owners=tcpOwner(pid,p);PassThroughBatch output;auto sends=sendCalls;
    require(processPacket(p,address,owners,&output)&&output.addresses.size()==1&&p==original&&sendCalls==sends,"local TCP bypass is byte-for-byte direct, without SOCKS relay");
    auto udp=packet(true);OwnerBatch udpOwners;auto& table=udpOwners.tables[1];table.attempted=true;table.at=GetTickCount64();table.data.resize(sizeof(MIB_UDPTABLE_OWNER_MODULE));
    auto* t=(MIB_UDPTABLE_OWNER_MODULE*)table.data.data();t->dwNumEntries=1;t->table[0]={};t->table[0].dwLocalAddr=word(udp.data()+12);t->table[0].dwLocalPort=htons(be16(udp.data()+20));t->table[0].dwOwningPid=pid;t->table[0].liCreateTimestamp.QuadPart=birth;
    original=udp;output.addresses.clear();output.bytes.clear();
    require(processPacket(udp,address,udpOwners,&output)&&output.addresses.size()==1&&udp==original&&sendCalls==sends,"local UDP bypass is byte-for-byte direct, without SOCKS association");
    require(policyAction(pid,birth+1,false,found)==2,"PID reuse cannot inherit explicit local permission");
    entries[0].blocked=1;Core_ReplacePolicyEx(entries,2,guards,910,1,0);
    require(policyAction(pid,birth,false,found)==2,"paused local sandbox remains blocked, not global fallback");
    // A bound sandbox without its own node (rule 3) follows the global proxy; unbound box processes still wait.
    entries[0].blocked=3;require(Core_ReplacePolicyEx(entries,2,guards,910,1,0)==1,"follow-global sandbox rule accepted");
    require(policyAction(pid,birth,false,found)==1&&found.proxy==910,"bound sandbox without its own node follows the global proxy");
    Core_ReplacePolicyEx(entries,2,guards,910,2,0);require(policyAction(pid,birth,false,found)==2,"follow-global sandbox is blocked while the global node is down");
    Core_ReplacePolicyEx(entries,2,guards,0,0,0);require(policyAction(pid,birth,false,found)==0,"follow-global sandbox uses the local network while the global proxy is off");
    require(policyAction(pid,birth+1,false,found)==2,"an unbound process in a managed box still waits for identity");
    entries[0].blocked=1;Core_ReplacePolicyEx(entries,2,guards,910,1,0);
    entries[0].blocked=2;entries[1].blocked=1;Core_ReplacePolicyEx(entries,2,guards,910,1,0);
    require(policyAction(4242424242u,42,false,found)==2,"proxy failure cannot turn a proxied sandbox into local mode");
    require(policyAction(pid,birth,false,found)==3,"another sandbox proxy failure does not change local selection");
    sandboxIdentityState=-1;
    require(policyAction(pid,birth,false,found)==2,"driver identity failure blocks explicit local sandbox too");
    sandboxIdentityState=1;
    require(policyAction(pid,birth,false,found)==3,"identity recovery restores original local mode");
    Core_ReplacePolicyEx(entries,2,guards,0,0,0);
    require(policyAction(pid,birth,false,found)==3,"local sandbox also works when global proxy is off");
    Core_ReplacePolicyEx(nullptr,0,guards,910,1,0);
    require(policyAction(pid,birth,false,found)==2,"removed direct permission keeps unknown sandbox quarantined");
    sandboxIdentityQuery={};reset();
}
// ---- WFP app IDs are built from the path string (never by opening the file) ----
static void appIdChecks(){
    wchar_t system[MAX_PATH];GetSystemDirectoryW(system,MAX_PATH);
    for(const std::wstring file:{std::wstring(system)+L"\\svchost.exe",std::wstring(system)+L"\\drivers\\etc\\hosts"}){
        FWP_BYTE_BLOB* expected=nullptr;
        if(FwpmGetAppIdFromFileName0(file.c_str(),&expected)!=ERROR_SUCCESS){std::puts("app_id: system conversion unavailable here; string form checked only");continue;}
        sandboxFirewall::Blob built(file);
        bool same=expected->size==built.value->size&&!memcmp(expected->data,built.value->data,expected->size);
        FwpmFreeMemory0((void**)&expected);
        require(same,"string-built WFP app ID equals the system conversion for an existing image");
    }
    sandboxFirewall::Blob missing(L"C:\\xa-sk5-missing-folder\\Application\\x\\svchost.exe");
    std::wstring text((const wchar_t*)missing.value->data);
    require(text.find(L"\\xa-sk5-missing-folder\\application\\x\\svchost.exe")!=std::wstring::npos&&text.rfind(L"\\device\\",0)==0,"app ID keeps the literal lowercase path and never resolves it");
    bool rejected=false;try{sandboxFirewall::Blob bad(L"C:\\a\\..\\Windows\\System32\\svchost.exe");}catch(const sandboxFirewall::Error&){rejected=true;}
    require(rejected,"app ID refuses parent-directory segments");
    sandboxFirewall::Blob dotted(L"C:\\Games\\..data\\x.exe"); // a folder merely starting with ".." is fine
    // Junctioned ancestor: the NT path resolved at verification matches what Windows computes.
    wchar_t temp[MAX_PATH];GetTempPathW(MAX_PATH,temp);
    std::wstring base=std::wstring(temp)+L"xa-appid-"+std::to_wstring(GetCurrentProcessId()),real=base+L"\\real",link=base+L"\\link";
    CreateDirectoryW(base.c_str(),nullptr);CreateDirectoryW(real.c_str(),nullptr);CreateDirectoryW((real+L"\\sub").c_str(),nullptr);
    HANDLE f=CreateFileW((real+L"\\sub\\x.exe").c_str(),GENERIC_WRITE,0,nullptr,CREATE_ALWAYS,0,nullptr);if(f!=INVALID_HANDLE_VALUE)CloseHandle(f);
    std::wstring command=L"cmd.exe /c mklink /J \""+link+L"\" \""+real+L"\" >nul";_wsystem(command.c_str());
    FWP_BYTE_BLOB* system_id=nullptr;
    if(GetFileAttributesW(link.c_str())!=INVALID_FILE_ATTRIBUTES&&FwpmGetAppIdFromFileName0((link+L"\\sub\\x.exe").c_str(),&system_id)==ERROR_SUCCESS){
        HANDLE dir=CreateFileW((link+L"\\sub").c_str(),0,7,nullptr,OPEN_EXISTING,FILE_FLAG_BACKUP_SEMANTICS,nullptr);
        wchar_t nt[MAX_PATH]{};DWORD n=dir==INVALID_HANDLE_VALUE?0:GetFinalPathNameByHandleW(dir,nt,MAX_PATH,VOLUME_NAME_NT);if(dir!=INVALID_HANDLE_VALUE)CloseHandle(dir);
        require(n>0&&n<MAX_PATH,"resolved NT path of a junctioned folder");
        sandboxFirewall::Blob resolved(std::wstring(nt)+L"\\x.exe"),lexical(link+L"\\sub\\x.exe");
        require(system_id->size==resolved.value->size&&!memcmp(system_id->data,resolved.value->data,system_id->size),"resolved form matches the system app ID through a junction");
        require(!(system_id->size==lexical.value->size&&!memcmp(system_id->data,lexical.value->data,system_id->size)),"lexical form alone would not match through a junction");
        FwpmFreeMemory0((void**)&system_id);
    } else std::puts("app_id: junction check skipped (mklink or conversion unavailable)");
    RemoveDirectoryW(link.c_str());DeleteFileW((real+L"\\sub\\x.exe").c_str());RemoveDirectoryW((real+L"\\sub").c_str());RemoveDirectoryW(real.c_str());RemoveDirectoryW(base.c_str());
}
// ---- Relay stability (accept loop, fail-fast resets, socket ownership, relay pump, UDP/DNS) ----
// Loopback sockets and in-process fakes only; no capture handle, driver or system setting.
static double elapsedMs(std::chrono::steady_clock::time_point start){return std::chrono::duration<double,std::milli>(std::chrono::steady_clock::now()-start).count();}
static bool waitFor(const std::function<bool()>& condition,int ms){auto start=std::chrono::steady_clock::now();while(!condition()){if(elapsedMs(start)>ms)return false;Sleep(5);}return true;}
static std::pair<SOCKET,SOCKET> tcpPair(){
    SOCKET l=socket(AF_INET,SOCK_STREAM,IPPROTO_TCP);sockaddr_in a{};a.sin_family=AF_INET;a.sin_addr.s_addr=inet_addr("127.0.0.1");int n=sizeof(a);
    require(!bind(l,(sockaddr*)&a,n)&&!listen(l,4),"loopback pair listener");getsockname(l,(sockaddr*)&a,&n);
    SOCKET c=socket(AF_INET,SOCK_STREAM,IPPROTO_TCP);require(!connect(c,(sockaddr*)&a,sizeof(a)),"loopback pair connects");
    SOCKET s=accept(l,nullptr,nullptr);closesocket(l);require(s!=INVALID_SOCKET,"loopback pair accepts");return {c,s};
}
static uint32_t eventError(uint64_t flow){std::lock_guard lk(eventMutex);for(auto it=events.rbegin();it!=events.rend();++it)if(it->flow==flow)return it->error;return 0;}
static uint32_t lastStage(uint64_t flow){std::lock_guard lk(eventMutex);for(auto it=events.rbegin();it!=events.rend();++it)if(it->flow==flow)return it->stage;return 0;}
static unsigned sentSoFar(){std::lock_guard lk(sendMutex);return sendCalls;}
// Minimal SOCKS5 server: no-auth, UDP ASSOCIATE onto one loopback relay socket, CONNECT
// answered with `connectReply` and then echoed until EOF.
struct FakeSocks {
    SOCKET listener=INVALID_SOCKET,relay=INVALID_SOCKET;uint16_t port=0,relayPort=0;uint8_t connectReply;
    std::atomic<int> associations{0},connects{0};std::atomic<bool> stop{false};std::mutex mutex;std::vector<SOCKET> controls;sockaddr_in peer{};std::thread thread;
    explicit FakeSocks(uint8_t reply=0):connectReply(reply){
        sockaddr_in a{};a.sin_family=AF_INET;a.sin_addr.s_addr=inet_addr("127.0.0.1");int n=sizeof(a);
        listener=socket(AF_INET,SOCK_STREAM,IPPROTO_TCP);require(!bind(listener,(sockaddr*)&a,n)&&!listen(listener,16),"fake SOCKS listens");getsockname(listener,(sockaddr*)&a,&n);port=ntohs(a.sin_port);
        a.sin_port=0;n=sizeof(a);relay=socket(AF_INET,SOCK_DGRAM,IPPROTO_UDP);require(!bind(relay,(sockaddr*)&a,n),"fake UDP relay binds");getsockname(relay,(sockaddr*)&a,&n);relayPort=ntohs(a.sin_port);
        thread=std::thread([this]{while(!stop){
            fd_set r;FD_ZERO(&r);FD_SET(listener,&r);timeval t{0,50000};if(select(0,&r,nullptr,nullptr,&t)<=0)continue;
            SOCKET c=accept(listener,nullptr,nullptr);if(c==INVALID_SOCKET)continue;DWORD timeout=3000;setsockopt(c,SOL_SOCKET,SO_RCVTIMEO,(char*)&timeout,sizeof(timeout));
            unsigned char b[10];if(recv_n(c,(char*)b,3)!=3||send_all(c,"\x05\x00",2)!=2||recv_n(c,(char*)b,10)!=10){closesocket(c);continue;}
            unsigned char reply[10]{5,0,0,1,127,0,0,1,0,0};
            if(b[1]==3){put16(reply+8,relayPort);{std::lock_guard lk(mutex);controls.push_back(c);++associations;}send_all(c,(char*)reply,10);continue;}
            reply[1]=connectReply;++connects;send_all(c,(char*)reply,10);
            if(connectReply){closesocket(c);continue;}
            std::thread([c]{char buf[4096];int got;while((got=recv(c,buf,sizeof(buf),0))>0)send_all(c,buf,got);shutdown(c,SD_SEND);closesocket(c);}).detach();
        }});
    }
    bool receive(std::vector<uint8_t>& payload,uint32_t& target,int ms){
        fd_set r;FD_ZERO(&r);FD_SET(relay,&r);timeval t{ms/1000,(ms%1000)*1000};if(select(0,&r,nullptr,nullptr,&t)<=0)return false;
        uint8_t b[2048];int size=sizeof(peer);int n=recvfrom(relay,(char*)b,sizeof(b),0,(sockaddr*)&peer,&size);
        if(n<10||b[3]!=1)return false;target=word(b+4);payload.assign(b+10,b+n);return true;
    }
    void reply(uint32_t source,uint16_t sourcePort,const std::vector<uint8_t>& payload){
        std::vector<uint8_t> m(10+payload.size());m[3]=1;memcpy(m.data()+4,&source,4);put16(m.data()+8,sourcePort);if(!payload.empty())memcpy(m.data()+10,payload.data(),payload.size());
        sendto(relay,(char*)m.data(),(int)m.size(),0,(sockaddr*)&peer,sizeof(peer));
    }
    void dropControls(){std::lock_guard lk(mutex);for(SOCKET c:controls)closesocket(c);controls.clear();}
    ~FakeSocks(){stop=true;thread.join();dropControls();closesocket(listener);closesocket(relay);}
};
static HANDLE unexpectedOpen(const char*,WINDIVERT_LAYER,INT16,UINT64){throw std::runtime_error("accept recovery must not reopen a healthy capture");}
static SOCKET acceptFixture(uint16_t& port){
    SOCKET l=socket(AF_INET,SOCK_STREAM,IPPROTO_TCP);sockaddr_in a{};a.sin_family=AF_INET;a.sin_addr.s_addr=inet_addr("127.0.0.1");int n=sizeof(a);
    require(!bind(l,(sockaddr*)&a,n)&&!listen(l,SOMAXCONN),"accept fixture listens");u_long nonblocking=1;ioctlsocket(l,FIONBIO,&nonblocking);
    getsockname(l,(sockaddr*)&a,&n);port=ntohs(a.sin_port);return l;
}
static bool resetByAcceptLoop(uint16_t port){ // connections without a relay alias are reset by the loop
    SOCKET c=socket(AF_INET,SOCK_STREAM,IPPROTO_TCP);sockaddr_in a{};a.sin_family=AF_INET;a.sin_addr.s_addr=inet_addr("127.0.0.1");a.sin_port=htons(port);
    if(connect(c,(sockaddr*)&a,sizeof(a))){closesocket(c);return false;}
    DWORD timeout=3000;setsockopt(c,SOL_SOCKET,SO_RCVTIMEO,(char*)&timeout,sizeof(timeout));char b;int n=recv(c,&b,1,0);int e=WSAGetLastError();closesocket(c);
    return n==SOCKET_ERROR&&e==WSAECONNRESET;
}
static void acceptChecks(){
    reset();aliases.clear();auto savedOpen=wdOpen;auto savedShutdown=wdShutdown;auto savedClose=wdClose;SOCKET savedListener=listener;
    wdOpen=unexpectedOpen;wdShutdown=fakeShutdown;wdClose=fakeClose;uint16_t port=0;listener=acceptFixture(port);
    // A peer that resets before accept() used to end the loop for good.
    SOCKET early=socket(AF_INET,SOCK_STREAM,IPPROTO_TCP);sockaddr_in a{};a.sin_family=AF_INET;a.sin_addr.s_addr=inet_addr("127.0.0.1");a.sin_port=htons(port);
    require(!connect(early,(sockaddr*)&a,sizeof(a)),"early fixture connects");linger abort{1,0};setsockopt(early,SOL_SOCKET,SO_LINGER,(char*)&abort,sizeof(abort));closesocket(early);
    active=true;acceptFailed=false;captureFailed=false;require(startAcceptThread(),"accept loop starts");
    require(resetByAcceptLoop(port),"a connection without a relay alias is reset at once");
    require(resetByAcceptLoop(port)&&!acceptFailed&&Core_IsRunning()!=0,"per-connection accept errors must never end the accept loop");
    // The accept loop alone failed (listener intact): restarted on the same listener and port.
    active=false;acceptThread.join();active=true;acceptFailed=true;const uint16_t savedPort=listenPort;
    require(Core_IsRunning()==0&&Core_ReplaceCapture()==1&&Core_IsRunning()!=0&&listenPort==savedPort,"Core_ReplaceCapture restarts a failed accept loop on its listener");
    require(resetByAcceptLoop(port),"the restarted accept loop serves connections again");
    closesocket(listener); // the listener itself is gone: the loop must end and say so
    require(waitFor([]{return acceptFailed.load();},3000)&&Core_IsRunning()==0,"a dead accept loop must report the engine unhealthy");
    require(Core_ReplaceCapture()==1&&Core_IsRunning()!=0,"Core_ReplaceCapture replaces a dead listener and heals the engine");
    require(listenPort!=savedPort&&retiredListenerPorts.count(savedPort)&&relayPort(savedPort)&&relayPort(listenPort),"the replaced listener's port stays a relay port, never a direct exemption");
    require(resetByAcceptLoop(listenPort),"the replacement listener serves connections");
    // Capture and accept recovery are independent: both are healed by the one call.
    closesocket(listener);require(waitFor([]{return acceptFailed.load();},3000),"second dead listener is detected");
    auto savedDivert=divert;wdOpen=recoveryOpen;wdShutdown=recoveryShutdown;wdClose=recoveryClose;recoverySteps.clear();recoveryOpenFails=false;totalPackets=0;received=0;
    captureFailed=true;const uint16_t secondPort=listenPort;
    require(Core_ReplaceCapture()==1&&recoverySteps==std::vector<std::string>{"open","shutdown","close"}&&!captureFailed&&!acceptFailed&&listenPort!=secondPort,"a dead listener never prevents replacing a failed capture handle");
    printf("accept_loop: %llu per-connection/listener errors recorded, loop and listener restored\n",packetMetrics.acceptErrors.load());
    if(captureThread.joinable())captureThread.join(); // the fake receive ends the replacement loop
    active=false;if(acceptThread.joinable())acceptThread.join();closesocket(listener);listener=savedListener;divert=savedDivert;
    listenPort=18000;{std::lock_guard lk(listenerPortMutex);retiredListenerPorts.clear();}
    wdOpen=savedOpen;wdShutdown=savedShutdown;wdClose=savedClose;acceptFailed=false;captureFailed=false;reset();
}
static std::vector<uint8_t> tcpSegment(uint8_t flags,size_t payload,uint32_t seq,uint32_t ack){
    auto p=packet();p.resize(40+payload,'x');put16(p.data()+2,(uint16_t)p.size());p[33]=flags;
    uint32_t s=htonl(seq),a=htonl(ack);memcpy(p.data()+24,&s,4);memcpy(p.data()+28,&a,4);return p;
}
static void resetChecks(uint32_t pid,uint64_t birth){
    reset();flows.clear();aliases.clear();WINDIVERT_ADDRESS addr{};addr.IPChecksum=addr.TCPChecksum=1;addr.Network.IfIdx=9;PassThroughBatch out;
    auto data=tcpSegment(0x18,10,1000,5000);Key key{word(data.data()+12),word(data.data()+16),41001,443,6};
    Flow keeper; // a live flow keeps the established-flow fast path engaged
    auto dead=std::make_shared<Flow>();dead->key=key;dead->alias=42100;dead->rule={pid,910,birth,0,0};dead->close(PolicyClosed);flows[key]=dead;aliases[dead->alias]=dead;
    auto owners=tcpOwner(pid,data);unsigned before=sendCalls;
    require(processPacket(data,addr,owners,&out)&&out.addresses.empty()&&sendCalls==before+1,"data for a closed relay is answered with a reset, never forwarded");
    require(lastPacket.size()==40&&word(lastPacket.data()+12)==key.dst&&word(lastPacket.data()+16)==key.src&&be16(lastPacket.data()+20)==443&&be16(lastPacket.data()+22)==41001,"the reset comes from the original remote endpoint");
    require(lastPacket[33]==0x04&&ntohl(word(lastPacket.data()+24))==5000&&lastAddress.Outbound==0&&lastAddress.Network.IfIdx==9,"the reset carries the acknowledged sequence and is injected inbound");
    auto ack=tcpSegment(0x10,0,1010,5000);before=sendCalls;
    require(processPacket(ack,addr,owners,&out)&&sendCalls==before&&out.addresses.empty(),"pure ACK tails of a closed relay stay silently dropped");
    auto rst=tcpSegment(0x14,10,1010,5000);before=sendCalls;
    require(processPacket(rst,addr,owners,&out)&&sendCalls==before&&out.addresses.empty(),"a reset is never answered with a reset");
    // The service's own socket on that tuple (e.g. an upstream dial reusing the port) is never reset or dropped.
    auto own=tcpOwner(GetCurrentProcessId(),data);before=sendCalls;
    require(processPacket(data,addr,own,&out)&&sendCalls==before&&out.addresses.size()==1,"the service's own traffic on a retired tuple passes untouched");
    out.addresses.clear();out.bytes.clear();
    flows.clear();aliases.clear();before=sendCalls; // quarantined tuple (relay pruned, TIME_WAIT guard)
    require(processPacket(data,addr,owners,&out)&&out.addresses.empty()&&sendCalls==before+1&&lastPacket[33]==0x04,"data for a quarantined relay tuple is reset, never forwarded");
    // Another process identity now owns the tuple: no reset; the stale quarantine is forgotten and the
    // packet is classified for its real owner (no rules here: direct).
    {std::unique_lock lk(quarantineMutex);retiredTuples[key].birth=birth+1;}before=sendCalls;
    require(processPacket(data,addr,owners,&out)&&sendCalls==before&&out.addresses.size()==1&&!retiredTuples.count(key),"a tuple reused by another process is classified for its owner, never reset");
    out.addresses.clear();out.bytes.clear();
    reset();Core_SetProxy(910,"127.0.0.1",1080,"","");RouteRule rule{pid,910,birth,0,0};Core_ReplacePolicy(&rule,1,L"\0");
    owners=tcpOwner(pid,data);before=sendCalls;
    require(processPacket(data,addr,owners,&out)&&out.addresses.empty()&&sendCalls==before+1&&lastPacket[33]==0x04&&flows.empty(),"a managed session that was not relayed from its SYN is reset instead of blackholed");
    auto syn=tcpSegment(0x02,0,7000,0);owners=tcpOwner(pid,syn);auto hits=packetMetrics.flowCapHits.load();before=sendCalls;
    workers+=maxWorkers;bool handled=processPacket(syn,addr,owners,&out);workers-=maxWorkers;
    require(handled&&sendCalls==before+1&&packetMetrics.flowCapHits==hits+1&&flows.empty()&&out.addresses.empty(),"a SYN over the relay cap is counted and reset, never dropped silently or forwarded");
    require(lastPacket[33]==0x14&&word(lastPacket.data()+24)==0&&ntohl(word(lastPacket.data()+28))==7001,"the cap reset acknowledges the SYN so connect() fails at once");
    stopping=true;owners=tcpOwner(pid,syn);before=sendCalls;handled=processPacket(syn,addr,owners,&out);stopping=false;
    require(handled&&sendCalls==before+1&&lastPacket[33]==0x14&&flows.empty()&&out.addresses.empty(),"no relay is admitted while Core_Stop drains workers");
    rule.blocked=1;Core_ReplacePolicy(&rule,1,L"\0");owners=tcpOwner(pid,syn);before=sendCalls;
    require(processPacket(syn,addr,owners,&out)&&sendCalls==before&&out.addresses.empty(),"a paused binding still drops its SYN silently (recovers on resume), never resets or forwards it");
    keeper.close();flows.clear();aliases.clear();reset();
}
// A relay keeps the listener port it was redirected to, even after the listener is replaced.
static void relayPortChecks(uint32_t pid,uint64_t birth){
    reset();flows.clear();aliases.clear();const uint16_t current=listenPort,old=17777;
    Core_SetProxy(910,"127.0.0.1",1080,"","");RouteRule rule{pid,910,birth,0,0};Core_ReplacePolicy(&rule,1,L"\0");
    auto f=std::make_shared<Flow>();f->key={inet_addr("192.0.2.70"),inet_addr("198.51.100.70"),41070,443,6};f->rule=rule;f->alias=42070;f->relay=old;f->last=GetTickCount64();
    aliases[f->alias]=f;flows[f->key]=f;
    {std::lock_guard lk(listenerPortMutex);retiredListenerPorts[old]=GetTickCount64()-239000;}
    prune();{std::lock_guard lk(listenerPortMutex);require(f->alive&&elapsedSince(GetTickCount64(),retiredListenerPorts[old])<5000,"a replaced listener port stays a relay port while a relay uses it");}
    auto reply=packet();memcpy(reply.data()+12,&f->key.src,4);memcpy(reply.data()+16,&f->key.dst,4);put16(reply.data()+20,old);put16(reply.data()+22,f->alias);reply[33]=0x10;
    WINDIVERT_ADDRESS addr{};addr.IPChecksum=addr.TCPChecksum=1;OwnerBatch owners;PassThroughBatch out;unsigned before=sendCalls;
    require(processPacket(reply,addr,owners,&out)&&sendCalls==before+1&&be16(lastPacket.data()+20)==443&&be16(lastPacket.data()+22)==41070,"a relay on a replaced port is still reverse-translated");
    put16(reply.data()+20,current);before=sendCalls;
    require(processPacket(reply,addr,owners,&out)&&sendCalls==before&&out.addresses.empty(),"a relay's alias is only translated from its own listener port");
    auto data=tcpSegment(0x18,4,1,1);memcpy(data.data()+12,&f->key.src,4);memcpy(data.data()+16,&f->key.dst,4);put16(data.data()+20,41070);before=sendCalls;
    require(processPacket(data,addr,owners,&out)&&sendCalls==before+1&&be16(lastPacket.data()+22)==old,"application packets keep going to the relay's own listener port");
    f->close();flows.clear();aliases.clear();{std::lock_guard lk(listenerPortMutex);retiredListenerPorts.clear();}reset();
}
static std::atomic<unsigned> workersAtShutdown{0};
static bool openAtShutdown=false;
static BOOL recordShutdown(HANDLE,WINDIVERT_SHUTDOWN){workersAtShutdown=workers.load();openAtShutdown=sandboxFirewall::guardLease!=nullptr;return TRUE;}
static void stopDrainChecks(){
    reset();WSADATA ws;WSAStartup(MAKEWORD(2,2),&ws);auto savedShutdown=wdShutdown;auto savedClose=wdClose;
    wdShutdown=recordShutdown;wdClose=fakeClose;divert=(HANDLE)1;active=true;workersAtShutdown=UINT_MAX;
    require(spawn([]{Sleep(150);}),"stand-in relay worker starts");
    // A session of its own without any filter stands for the lease that lets packets pass while capture runs.
    FWPM_SESSION0 own{};own.flags=FWPM_SESSION_FLAG_DYNAMIC;const bool leased=FwpmEngineOpen0(nullptr,RPC_C_AUTHN_WINNT,nullptr,&own,&sandboxFirewall::guardLease)==ERROR_SUCCESS;if(!leased)printf("stop_order: lease check skipped (no access to the filter engine)\n");
    auto f=std::make_shared<Flow>();f->key={inet_addr("192.0.2.71"),inet_addr("198.51.100.71"),41071,443,17};flows[f->key]=f;
    retryThread=std::thread(retryLoop);pruneThread=std::thread(pruneLoop);Core_Stop();
    require(workersAtShutdown==0&&!f->alive&&!stopping&&!active,"Core_Stop lets relay workers release their sockets before capture stops diverting");
    require(!openAtShutdown&&!sandboxFirewall::guardLease,"what may pass while capture runs ends before capture does, or packets of that moment leave directly");
    wdShutdown=savedShutdown;wdClose=savedClose;flows.clear();divert=(HANDLE)1;reset();
}
static void ownershipChecks(){
    auto [a,b]=tcpPair();auto f=std::make_shared<Flow>();f->key.protocol=6;
    require(f->claim(f->client,a)&&!f->claim(f->client,b),"a flow accepts exactly one application socket");
    std::thread([&]{f->close(PolicyClosed);}).join();
    int type=0,size=sizeof(type);
    require(getsockopt(a,SOL_SOCKET,SO_TYPE,(char*)&type,&size)==0,"closing a flow from another thread must not close the worker's socket handle");
    auto [c,d]=tcpPair();auto g=std::make_shared<Flow>();g->key.protocol=6;g->claim(g->client,c);DWORD timeout=5000;setsockopt(c,SOL_SOCKET,SO_RCVTIMEO,(char*)&timeout,sizeof(timeout));
    auto start=std::chrono::steady_clock::now();std::thread closer([&]{Sleep(100);g->close(PolicyClosed);});char x;int n=recv(c,&x,1,0);closer.join();double waited=elapsedMs(start);
    require(n<=0&&waited<2000,"closing a flow must interrupt its worker's blocking socket I/O");
    printf("flow_interrupt: blocked receive released after %.1f ms\n",waited);
    f->release(f->client);size=sizeof(type);require(getsockopt(a,SOL_SOCKET,SO_TYPE,(char*)&type,&size)==SOCKET_ERROR,"only the owner's release closes the handle");
    g->release(g->client);closesocket(b);closesocket(d);
}
static void pumpChecks(){
    reset();
    {auto [client,accepted]=tcpPair();auto [upstream,server]=tcpPair();auto f=std::make_shared<Flow>();f->key.protocol=6;uint32_t error=0,reason=0;
        std::thread pump([&]{reason=tcpPump(f,accepted,upstream,false,error);});Sleep(100);auto start=std::chrono::steady_clock::now();f->close(PolicyClosed);pump.join();double waited=elapsedMs(start);
        int keepalive=0,size=sizeof(keepalive);getsockopt(accepted,SOL_SOCKET,SO_KEEPALIVE,(char*)&keepalive,&size);
        DWORD receiveTimeout=1,sendTimeout=1;size=sizeof(DWORD);getsockopt(upstream,SOL_SOCKET,SO_RCVTIMEO,(char*)&receiveTimeout,&size);size=sizeof(DWORD);getsockopt(accepted,SOL_SOCKET,SO_SNDTIMEO,(char*)&sendTimeout,&size);
        require(waited<1000,"closing a flow must end its relay pump promptly");
        require(keepalive==1&&receiveTimeout==0&&sendTimeout==0,"established relay legs use keepalive and no send/receive timeout");
        DWORD patience=0;size=sizeof(patience);require(!getsockopt(upstream,IPPROTO_TCP,TCP_MAXRT,(char*)&patience,&size)&&patience==120,"the leg to the node waits two minutes for a line that is away");
        for(SOCKET s:{client,accepted,upstream,server})closesocket(s);}
    // The application writes 4 MiB before reading while the server sends 4 MiB: a stalled
    // direction must not stop the other (the single blocking pump wedged, then timed out).
    {auto [client,accepted]=tcpPair();auto [upstream,server]=tcpPair();auto f=std::make_shared<Flow>();f->key.protocol=6;uint32_t error=0,reason=0;
        DWORD timeout=20000;for(SOCKET s:{client,server}){setsockopt(s,SOL_SOCKET,SO_RCVTIMEO,(char*)&timeout,sizeof(timeout));setsockopt(s,SOL_SOCKET,SO_SNDTIMEO,(char*)&timeout,sizeof(timeout));}
        constexpr size_t total=4u<<20;size_t serverGot=0,clientGot=0,clientSent=0;auto start=std::chrono::steady_clock::now();
        std::thread pump([&]{reason=tcpPump(f,accepted,upstream,false,error);});
        std::thread serverReader([&]{std::vector<char> b(65536);int n;while((n=recv(server,b.data(),(int)b.size(),0))>0)serverGot+=n;});
        std::thread serverWriter([&]{std::vector<char> b(65536,'s');size_t sent=0;while(sent<total){int n=send(server,b.data(),(int)(std::min)(b.size(),total-sent),0);if(n<=0)break;sent+=n;}shutdown(server,SD_SEND);});
        std::vector<char> b(65536,'c');while(clientSent<total){int n=send(client,b.data(),(int)(std::min)(b.size(),total-clientSent),0);if(n<=0)break;clientSent+=n;}
        shutdown(client,SD_SEND);int n;while((n=recv(client,b.data(),(int)b.size(),0))>0)clientGot+=n;
        serverWriter.join();serverReader.join();pump.join();double took=elapsedMs(start);
        require(clientSent==total&&clientGot==total&&serverGot==total&&reason==Closed,"full-duplex transfer must complete while one side is not reading");
        printf("relay_full_duplex: 2 x 4 MiB in %.1f ms\n",took);
        for(SOCKET s:{client,accepted,upstream,server})closesocket(s);}
    // Mirrors RelayDiagnosticsTests (Core_RelayForTest): half-close keeps the response and records both EOFs.
    {auto [client,accepted]=tcpPair();auto [upstream,server]=tcpPair();uint64_t before=nextEvent.load();uint32_t reason=0;
        std::thread pump([&]{reason=Core_RelayForTest(accepted,upstream,GetCurrentProcessId(),created(GetCurrentProcessId()));});
        DWORD timeout=8000;for(SOCKET s:{client,server})setsockopt(s,SOL_SOCKET,SO_RCVTIMEO,(char*)&timeout,sizeof(timeout));
        char request[7]{},response[8]{},extra;send_all(client,"request",7);shutdown(client,SD_SEND);
        bool forward=recv_n(server,request,7)==7&&!memcmp(request,"request",7)&&recv(server,&extra,1,0)==0;
        send_all(server,"response",8);shutdown(server,SD_SEND);
        bool backward=recv_n(client,response,8)==8&&!memcmp(response,"response",8)&&recv(client,&extra,1,0)==0;pump.join();
        std::vector<FlowEvent> seen;{std::lock_guard lk(eventMutex);for(const auto& e:events)if(e.sequence>before)seen.push_back(e);}
        std::vector<uint32_t> stages;for(const auto& e:seen)stages.push_back(e.stage);
        require(forward&&backward&&reason==Closed&&stages==std::vector<uint32_t>{Captured,Connected,ClientEof,UpstreamEof,Closed}&&seen.back().sent==7&&seen.back().received==8,"half-close relays the response and records both EOFs in order");
        for(SOCKET s:{client,accepted,upstream,server})closesocket(s);}
    {auto [client,accepted]=tcpPair();auto [upstream,server]=tcpPair();uint64_t before=nextEvent.load();uint32_t reason=0;
        std::thread pump([&]{reason=Core_RelayForTest(accepted,upstream,GetCurrentProcessId(),created(GetCurrentProcessId()));});
        linger abort{1,0};setsockopt(server,SOL_SOCKET,SO_LINGER,(char*)&abort,sizeof(abort));closesocket(server);pump.join();
        uint32_t error=0;{std::lock_guard lk(eventMutex);for(const auto& e:events)if(e.sequence>before&&e.stage==UpstreamReadFailed)error=e.error;}
        require(reason==UpstreamReadFailed&&error==WSAECONNRESET,"an upstream reset is recorded as a read failure with its Winsock error");
        for(SOCKET s:{client,accepted,upstream})closesocket(s);}
}
static void tcpWorkerChecks(uint32_t pid,uint64_t birth){
    reset();active=true;RouteRule rule{pid,910,birth,0,0};
    auto flowFor=[&](SOCKET accepted){auto f=std::make_shared<Flow>();f->key={inet_addr("192.0.2.40"),inet_addr("198.51.100.40"),41040,443,6};f->rule=rule;f->claim(f->client,accepted);return f;};
    auto resetSeen=[](SOCKET app){DWORD timeout=3000;setsockopt(app,SOL_SOCKET,SO_RCVTIMEO,(char*)&timeout,sizeof(timeout));char b;int n=recv(app,&b,1,0);return n==SOCKET_ERROR&&WSAGetLastError()==WSAECONNRESET;};
    {FakeSocks socks(5);Core_SetProxy(910,"127.0.0.1",socks.port,"","");Core_ReplacePolicy(&rule,1,L"\0");
        auto [app,accepted]=tcpPair();auto f=flowFor(accepted);auto retries=packetMetrics.dialRetries.load();auto start=std::chrono::steady_clock::now();
        tcpWorker(f,accepted);double took=elapsedMs(start);
        require(socks.connects==2&&packetMetrics.dialRetries==retries+1,"a refused SOCKS CONNECT is retried exactly once");
        require(resetSeen(app)&&took<3000&&lastStage(f->id)==SocksFailed,"a failed proxy handshake resets the application connection at once");
        require(eventError(f->id)==0x50005,"the event keeps what the line answered");
        require(!f->alive&&f->client==INVALID_SOCKET&&f->upstream==INVALID_SOCKET,"the worker releases both sockets");closesocket(app);}
    {SOCKET probe=socket(AF_INET,SOCK_STREAM,IPPROTO_TCP);sockaddr_in a{};a.sin_family=AF_INET;a.sin_addr.s_addr=inet_addr("127.0.0.1");int n=sizeof(a);bind(probe,(sockaddr*)&a,n);getsockname(probe,(sockaddr*)&a,&n);closesocket(probe);
        Core_SetProxy(910,"127.0.0.1",ntohs(a.sin_port),"","");Core_ReplacePolicy(&rule,1,L"\0");
        auto [app,accepted]=tcpPair();auto f=flowFor(accepted);auto start=std::chrono::steady_clock::now();tcpWorker(f,accepted);
        require(resetSeen(app)&&elapsedMs(start)<8000&&lastStage(f->id)==DialFailed,"an unreachable proxy resets the application instead of a silent connect timeout");closesocket(app);}
    {FakeSocks socks(0);Core_SetProxy(910,"127.0.0.1",socks.port,"","");Core_ReplacePolicy(&rule,1,L"\0");
        auto [app,accepted]=tcpPair();auto f=flowFor(accepted);std::thread worker([&]{tcpWorker(f,accepted);});
        DWORD timeout=5000;setsockopt(app,SOL_SOCKET,SO_RCVTIMEO,(char*)&timeout,sizeof(timeout));char echo[4]{};
        bool echoed=send_all(app,"ping",4)==4&&recv_n(app,echo,4)==4&&!memcmp(echo,"ping",4);
        shutdown(app,SD_SEND);char tail;int eof=recv(app,&tail,1,0);worker.join();
        require(echoed&&eof==0&&lastStage(f->id)==Closed,"a relayed connection carries data and closes cleanly on two-way EOF");closesocket(app);}
    active=false;reset();
}
static void udpRelayChecks(uint32_t pid,uint64_t birth){
    reset();active=true;FakeSocks socks;Core_SetProxy(910,"127.0.0.1",socks.port,"","");RouteRule rule{pid,910,birth,0,0};Core_ReplacePolicy(&rule,1,L"\0");
    auto f=std::make_shared<Flow>();f->key={inet_addr("192.0.2.20"),inet_addr("198.51.100.20"),41020,27015,17};f->rule=rule;f->wake=CreateEventW(nullptr,TRUE,FALSE,nullptr);f->last=GetTickCount64();
    std::vector<uint8_t> got,hello{'h','i'};uint32_t target=0;enqueueDatagram(*f,hello.data(),hello.data()+hello.size(),pid,birth,30);
    auto reassociated=packetMetrics.udpReassociations.load();require(spawn([f]{udpWorker(f);}),"UDP worker starts");
    require(socks.receive(got,target,3000)&&got==hello&&target==f->key.dst,"a datagram queued before the association reaches the proxy relay");
    double worst=0,sum=0;
    for(uint8_t i=0;i<20;i++){std::vector<uint8_t> ping{i};auto start=std::chrono::steady_clock::now();enqueueDatagram(*f,ping.data(),ping.data()+1,pid,birth,29);
        require(socks.receive(got,target,1000)&&got==ping,"every queued datagram is relayed");double took=elapsedMs(start);worst=(std::max)(worst,took);sum+=took;}
    require(worst<50,"enqueue must wake the UDP worker instead of waiting for its poll timeout");
    printf("udp_doorbell: avg %.3f ms, max %.3f ms enqueue-to-relay\n",sum/20,worst);
    // The computer reconnects its network: datagrams are lost for a moment, the association and its exit port stay.
    static std::atomic<int> refused{0};static std::atomic<bool> away{false};
    sendDatagram=[](SOCKET s,const char* p,int n,int flags)->int{if(away){++refused;WSASetLastError(WSAENETUNREACH);return SOCKET_ERROR;}return send(s,p,n,flags);};
    away=true;for(int i=0;i<5;i++){enqueueDatagram(*f,hello.data(),hello.data()+hello.size(),pid,birth,30);Sleep(20);}
    require(waitFor([]{return refused>=1;},1000)&&f->alive&&socks.associations==1,"a network that is away for a moment does not end a UDP game");
    away=false;enqueueDatagram(*f,hello.data(),hello.data()+hello.size(),pid,birth,30);
    require(socks.receive(got,target,1000)&&got==hello&&socks.associations==1,"the same association continues when the network is back");
    sendDatagram=send;
    f->last=GetTickCount64()-50000;unsigned before=sentSoFar();socks.reply(f->key.dst,f->key.dp,{'p','u','s','h'});
    require(waitFor([&]{return sentSoFar()>before;},2000),"an inbound datagram is injected to the application");
    {std::lock_guard lk(flowMutex);flows[f->key]=f;}require(Core_ProxyHeardMs(910)<1000&&Core_ProxyHeardMs(911)==UINT32_MAX,"data from a node proves its line without a separate check");
    f->heard=GetTickCount64()-15000;{uint32_t quiet=Core_ProxyHeardMs(910);require(quiet>=15000&&quiet<17000,"a quiet line reports since when");}
    {std::lock_guard lk(flowMutex);flows.erase(f->key);}
    {std::lock_guard lk(sendMutex);require(lastPacket.size()==32&&word(lastPacket.data()+12)==f->key.dst&&word(lastPacket.data()+16)==f->key.src&&be16(lastPacket.data()+22)==41020&&!memcmp(lastPacket.data()+28,"push",4),"the reply is addressed to the application socket");}
    require(elapsedSince(GetTickCount64(),f->last.load())<5000,"inbound datagrams keep receive-only UDP flows alive");
    socks.dropControls(); // a proxy that ends the association's control connection
    require(waitFor([&]{return socks.associations.load()>=2;},5000)&&f->alive&&packetMetrics.udpReassociations==reassociated+1,"a lost control channel re-associates the same flow");
    std::vector<uint8_t> again{'a','g','a','i','n'};enqueueDatagram(*f,again.data(),again.data()+again.size(),pid,birth,33);
    require(socks.receive(got,target,3000)&&got==again,"the re-associated flow keeps relaying");
    auto start=std::chrono::steady_clock::now();f->close(PolicyClosed);
    require(waitFor([]{return workers.load()==0;},1000),"closing a UDP flow wakes and ends its worker promptly");
    printf("udp_close: worker ended %.1f ms after close\n",elapsedMs(start));
    // Proxied DNS: an unanswered query is re-sent via the other resolver, and the answered flow ends quickly.
    preferredDns=0;auto dns=std::make_shared<Flow>();dns->key={inet_addr("192.0.2.21"),inet_addr("192.0.2.53"),41053,53,17};dns->rule=rule;dns->wake=CreateEventW(nullptr,TRUE,FALSE,nullptr);dns->last=GetTickCount64();
    std::vector<uint8_t> query{0x12,0x34,1,0,0,1,0,0,0,0,0,0,'x'};auto fallbacks=packetMetrics.dnsFallbacks.load();
    enqueueDatagram(*dns,query.data(),query.data()+query.size(),pid,birth,41);require(spawn([dns]{udpWorker(dns);}),"DNS worker starts");
    require(socks.receive(got,target,3000)&&got==query&&target==inet_addr("1.1.1.1"),"proxied DNS starts with the preferred resolver");
    require(socks.receive(got,target,4000)&&got==query&&target==inet_addr("8.8.8.8")&&packetMetrics.dnsFallbacks==fallbacks+1,"an unanswered DNS query is re-sent through the fallback resolver");
    before=sentSoFar();socks.reply(inet_addr("8.8.8.8"),53,{0x12,0x34,0x81,0x80});
    require(waitFor([&]{return sentSoFar()>before;},2000)&&preferredDns==1u,"the fallback answer is delivered and becomes the preferred resolver");
    {std::lock_guard lk(sendMutex);require(word(lastPacket.data()+12)==dns->key.dst&&be16(lastPacket.data()+20)==53,"the DNS answer appears to come from the resolver the application asked");}
    start=std::chrono::steady_clock::now();
    require(waitFor([]{return workers.load()==0;},5000)&&!dns->alive&&lastStage(dns->id)==IdleExpired,"an answered DNS flow is released within seconds");
    printf("dns_reap: answered DNS flow released %.0f ms after its answer\n",elapsedMs(start));
    preferredDns=0;active=false;reset();
}
static void reapChecks(){
    reset();flows.clear();aliases.clear();const uint64_t now=10*3600000ull;
    auto add=[&](uint8_t protocol,uint16_t dport,uint16_t sport,uint64_t last,uint64_t received){auto f=std::make_shared<Flow>();f->key={inet_addr("192.0.2.1"),inet_addr("198.51.100.1"),sport,dport,protocol};f->gatewayInterface=1;f->last=last;f->received=received;flows[f->key]=f;return f;};
    auto answered=add(17,53,43001,now-5001,40),waiting=add(17,53,43002,now-5001,0),silent=add(17,53,43003,now-15001,0),game=add(17,27015,43004,now-30000,0);
    auto relay=add(6,443,43005,now-1800001,0),tuple=add(6,443,43006,now-1800001,0);relay->client=socket(AF_INET,SOCK_STREAM,IPPROTO_TCP);
    prune(now);
    require(!answered->alive&&waiting->alive&&!silent->alive&&game->alive,"DNS flows are reaped soon after their answers; other UDP keeps its idle limit");
    require(relay->alive&&!tuple->alive,"a TCP flow with a live relay is not reaped after 30 idle minutes; one without a relay still is");
    relay->last=now-21600001;prune(now);require(!relay->alive,"the 6 hour idle backstop still ends a relay");
    relay->release(relay->client);flows.clear();aliases.clear();reset();
}
static unsigned resolverCalls=0;static uint32_t resolverAnswer=0;
static uint32_t fakeResolver(const char*){++resolverCalls;return resolverAnswer;}
static void proxyAddressChecks(){
    auto saved=proxyResolver;proxyResolver=fakeResolver;{std::lock_guard lk(proxyAddressMutex);proxyAddresses.clear();}
    resolverCalls=0;resolverAnswer=inet_addr("203.0.113.7");
    require(proxyAddress("203.0.113.9")==inet_addr("203.0.113.9")&&resolverCalls==0,"numeric proxy hosts never use DNS");
    require(proxyAddress("proxy.example")==resolverAnswer&&proxyAddress("proxy.example")==resolverAnswer&&resolverCalls==1,"a proxy host name is resolved once per TTL");
    if(GetTickCount64()>proxyAddressTtlMs+proxyAddressRetryMs){
        {std::lock_guard lk(proxyAddressMutex);auto& e=proxyAddresses["proxy.example"];e.resolvedAt=GetTickCount64()-proxyAddressTtlMs-1;e.attemptedAt=0;}
        resolverAnswer=0;
        require(proxyAddress("proxy.example")==inet_addr("203.0.113.7")&&resolverCalls==2,"a failed refresh keeps the last good proxy address");
        require(proxyAddress("proxy.example")==inet_addr("203.0.113.7")&&resolverCalls==2,"failed refreshes are rate-limited while the old address is used");
    }
    if(GetTickCount64()>proxyAddressStaleMs+1000){
        {std::lock_guard lk(proxyAddressMutex);auto& e=proxyAddresses["proxy.example"];e.ip=inet_addr("203.0.113.7");e.resolvedAt=GetTickCount64()-proxyAddressStaleMs-1;e.attemptedAt=0;}
        resolverAnswer=0;require(proxyAddress("proxy.example")==0,"a last good proxy address is not used beyond its one hour stale limit");
        require(proxyAddress("proxy.example")==0,"past the stale limit every dial fails until the name resolves again");
        resolverAnswer=inet_addr("203.0.113.8");require(proxyAddress("proxy.example")==inet_addr("203.0.113.8"),"a recovered resolver supplies the new address at once");
    } else printf("proxy_address: stale-limit check skipped (system uptime under one hour)\n");
    resolverAnswer=0;require(proxyAddress("missing.example")==0,"a host that never resolved still fails");
    proxyResolver=saved;{std::lock_guard lk(proxyAddressMutex);proxyAddresses.clear();}
}
static void boundCacheChecks(uint32_t pid,uint64_t birth){
    reset();Core_SetProxy(910,"127.0.0.1",1080,"","");RouteRule rule{pid,910,birth,0,0};Core_ReplacePolicy(&rule,1,L"\0");
    Flow f;f.key={inet_addr("192.0.2.30"),inet_addr("198.51.100.30"),41030,443,6};f.rule=rule;
    require(stillBoundCached(f)&&stillBoundCached(f),"a routed flow is bound");
    RouteRule paused=rule;paused.blocked=1;Core_ReplacePolicy(&paused,1,L"\0");
    require(!stillBoundCached(f),"a policy change invalidates cached bindings immediately");
    Core_ReplacePolicy(&rule,1,L"\0");require(stillBoundCached(f),"a restored policy is seen immediately");
    {std::unique_lock lk(stateMutex);rules[0].blocked=1;} // no generation change: only the time bound applies
    Sleep(boundCacheMs+50);require(!stillBoundCached(f),"cached bindings are re-evaluated within 200 ms");
    f.close();reset();
}
// The capture filter, evaluated by the official WinDivert helper (no handle, no driver).
static void captureFilterChecks(HMODULE dll){
    auto compile=(decltype(&WinDivertHelperCompileFilter))GetProcAddress(dll,"WinDivertHelperCompileFilter");
    auto eval=(decltype(&WinDivertHelperEvalFilter))GetProcAddress(dll,"WinDivertHelperEvalFilter");
    require(compile&&eval,"official filter helpers must exist");
    const char* error=nullptr;UINT position=0;
    if(!compile(captureFilter,WINDIVERT_LAYER_NETWORK,nullptr,0,&error,&position))fprintf(stderr,"filter error at %u: %s\n",position,error?error:"?");
    require(compile(captureFilter,WINDIVERT_LAYER_NETWORK,nullptr,0,nullptr,nullptr),"capture filter must compile");
    auto udp4=[](const char* src,const char* dst,uint16_t sp,uint16_t dp){
        std::vector<uint8_t> p(28+16);p[0]=0x45;put16(p.data()+2,(uint16_t)p.size());p[8]=64;p[9]=17;
        inet_pton(AF_INET,src,p.data()+12);inet_pton(AF_INET,dst,p.data()+16);
        put16(p.data()+20,sp);put16(p.data()+22,dp);put16(p.data()+24,(uint16_t)(p.size()-20));return p;};
    auto udp6=[](const char* src,const char* dst,uint16_t sp,uint16_t dp){
        std::vector<uint8_t> p(48+16);p[0]=0x60;put16(p.data()+4,(uint16_t)(p.size()-40));p[6]=17;p[7]=64;
        inet_pton(AF_INET6,src,p.data()+8);inet_pton(AF_INET6,dst,p.data()+24);
        put16(p.data()+40,sp);put16(p.data()+42,dp);put16(p.data()+44,(uint16_t)(p.size()-40));return p;};
    auto captured=[&](std::vector<uint8_t> p,bool outbound=true){
        WINDIVERT_ADDRESS a{};a.Layer=WINDIVERT_LAYER_NETWORK;a.Outbound=outbound;a.IPv6=(p[0]>>4)==6;
        SetLastError(0);bool hit=eval(captureFilter,p.data(),(UINT)p.size(),&a)!=FALSE;
        require(hit||GetLastError()==0,"filter evaluation must not fail");return hit;};
    require(!captured(udp4("0.0.0.0","255.255.255.255",68,67)),"DHCP discover from 0.0.0.0 stays out of capture");
    require(!captured(udp4("192.168.202.112","255.255.255.255",68,67)),"DHCP rebinding broadcast stays out of capture");
    require(!captured(udp4("192.168.202.112","192.168.202.1",68,67)),"DHCP renewal to a LAN server stays out of capture");
    require(!captured(udp4("10.1.2.3","10.0.0.1",68,67))&&!captured(udp4("172.20.0.5","172.31.0.1",68,67)),"DHCP renewal to private servers stays out of capture");
    require(!captured(udp6("fe80::1","ff02::1:2",546,547)),"DHCPv6 solicit stays out of capture");
    require(!captured(udp6("fe80::1","fe80::2",546,547)),"DHCPv6 to a link-local server stays out of capture");
    require(captured(udp4("192.168.202.112","8.8.8.8",68,67)),"ports 68/67 to an internet host are still captured");
    require(captured(udp4("192.168.202.112","172.32.0.1",68,67))&&captured(udp4("192.168.202.112","192.169.0.1",68,67)),"public neighbours of private ranges are still captured");
    require(captured(udp6("2001:db8::1","2001:db8::2",546,547)),"DHCPv6 to a global address is still captured");
    require(captured(udp4("192.168.202.112","192.168.202.1",50000,53))&&captured(udp6("2001:db8::1","2001:4860:4860::8888",50000,53)),"DNS is still captured");
    require(captured(udp4("192.168.202.112","255.255.255.255",50000,67))&&captured(udp4("192.168.202.112","255.255.255.255",68,5000)),"only the DHCP client port pair is left out");
    require(captured(udp4("192.168.56.1","255.255.255.255",67,68)),"DHCP server replies (VMware gateway) are still captured");
    require(!captured(udp4("192.168.202.112","8.8.8.8",50000,53),false),"inbound packets are never captured");
}
// Windows copies a crashed game for its report. The copy has no thread, so it never ends by itself and lives only
// as long as somebody holds it: the engine must not be that somebody.
static void leftoverCopyChecks(){
    reset();
    using CreateCopy=LONG(NTAPI*)(HANDLE*,ACCESS_MASK,void*,HANDLE,ULONG,HANDLE,HANDLE,HANDLE,ULONG);
    auto createCopy=(CreateCopy)GetProcAddress(GetModuleHandleW(L"ntdll.dll"),"NtCreateProcessEx");require(createCopy!=nullptr,"process copy helper must exist");
    wchar_t system[MAX_PATH];GetSystemDirectoryW(system,MAX_PATH);std::wstring executable=std::wstring(system)+L"\\ping.exe";
    std::wstring command=L"\""+executable+L"\" -n 60 127.0.0.1";STARTUPINFOW si{};si.cb=sizeof(si);PROCESS_INFORMATION pi{};
    require(CreateProcessW(executable.c_str(),command.data(),nullptr,nullptr,FALSE,CREATE_NO_WINDOW,nullptr,nullptr,&si,&pi)!=0,"game fixture must launch");
    uint64_t birth=created(pi.dwProcessId);rules={{pi.dwProcessId,910,birth,1,1}};updateProcessJobs();
    HANDLE copy=nullptr;LONG status=createCopy(&copy,PROCESS_ALL_ACCESS,nullptr,pi.hProcess,0,nullptr,nullptr,nullptr,0);
    uint32_t copyPid=copy?GetProcessId(copy):0;RouteRule members[16]{};bool listed=false;
    for(int poll=0;poll<3;poll++){uint32_t n=Core_GetDescendants(pi.dwProcessId,birth,members,16);for(uint32_t i=0;i<n;i++)listed|=members[i].pid==copyPid;}
    if(copy)CloseHandle(copy);
    bool gone=false;for(int i=0;i<20&&!gone;i++){HANDLE p=OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION,FALSE,copyPid);gone=!p;if(p){CloseHandle(p);Sleep(50);}}
    uint32_t after=Core_GetDescendants(pi.dwProcessId,birth,members,16);bool stillListed=false;for(uint32_t i=0;i<after;i++)stillListed|=members[i].pid==copyPid;
    TerminateProcess(pi.hProcess,0);WaitForSingleObject(pi.hProcess,5000);CloseHandle(pi.hThread);CloseHandle(pi.hProcess);
    require(status>=0&&copyPid&&listed,"the copy must be seen as part of the game, as on the user's machine");
    require(gone,"the engine must not keep a finished game's copy alive");
    require(!stillListed,"a copy that is gone is no longer part of the game");
    reset();
}
// A launcher that accepts games on 127.x:P and dials the server's port P for each, and a game. Both are processes of
// their own with real connections, because who opened what, and when, is read from Windows.
static SOCKET connectTo(uint32_t address,uint16_t port){
    SOCKET s=socket(AF_INET,SOCK_STREAM,IPPROTO_TCP);sockaddr_in to{};to.sin_family=AF_INET;to.sin_addr.s_addr=address;to.sin_port=htons(port);
    for(int i=0;i<100;i++){if(!connect(s,(sockaddr*)&to,sizeof(to)))return s;Sleep(20);}return INVALID_SOCKET;
}
static int relayFixture(int argc,char** argv){
    WSADATA ws;WSAStartup(MAKEWORD(2,2),&ws);uint16_t port=(uint16_t)atoi(argv[2]);char id=0;
    if(!strcmp(argv[1],"--relay-game")){id=argv[3][0];SOCKET s=connectTo(inet_addr("127.0.0.168"),port);if(s==INVALID_SOCKET)return 1;send(s,&id,1,0);recv(s,&id,1,0);return 0;}
    if(argc<5)return 1;uint32_t server=inet_addr(argv[3]);int hold=atoi(argv[4]);const DWORD wait=argc>5?atoi(argv[5]):0;std::vector<SOCKET> games;
    SOCKET l=socket(AF_INET,SOCK_STREAM,IPPROTO_TCP);int only=1;setsockopt(l,SOL_SOCKET,SO_EXCLUSIVEADDRUSE,(char*)&only,sizeof(only));
    sockaddr_in local{};local.sin_family=AF_INET;local.sin_addr.s_addr=inet_addr("127.0.0.168");local.sin_port=htons(port);
    if(bind(l,(sockaddr*)&local,sizeof(local))||listen(l,8))return 1;
    for(;;){ // `hold` games connect before the first one is served, like games opened at the same moment.
        SOCKET game=accept(l,nullptr,nullptr);if(game==INVALID_SOCKET)return 0;games.push_back(game);if((int)games.size()<hold)continue;hold=0;
        for(SOCKET g:games){if(recv(g,&id,1,0)!=1)return 1;Sleep(wait);SOCKET up=connectTo(server,port);if(up==INVALID_SOCKET)return 1;send(up,&id,1,0);}games.clear();
    }
}
struct RelayGames {
    HANDLE job=CreateJobObjectW(nullptr,nullptr);SOCKET server=INVALID_SOCKET;uint32_t address=0;uint16_t port=0;std::vector<HANDLE> processes;std::vector<SOCKET> accepted;
    struct Program{uint32_t pid;uint64_t birth;HANDLE handle;};
    explicit RelayGames(int hold,int wait=0){
        JOBOBJECT_EXTENDED_LIMIT_INFORMATION limit{};limit.BasicLimitInformation.LimitFlags=JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;SetInformationJobObject(job,JobObjectExtendedLimitInformation,&limit,sizeof(limit));
        char name[256];gethostname(name,sizeof(name));addrinfo hints{},*list=nullptr;hints.ai_family=AF_INET;getaddrinfo(name,nullptr,&hints,&list);
        for(auto* a=list;a&&!address;a=a->ai_next){uint32_t ip=((sockaddr_in*)a->ai_addr)->sin_addr.s_addr;if(!loopback4(ip))address=ip;}if(list)freeaddrinfo(list);
        require(address!=0,"the relay check needs one network address of this computer");
        server=socket(AF_INET,SOCK_STREAM,IPPROTO_TCP);sockaddr_in local{};local.sin_family=AF_INET;local.sin_addr.s_addr=address;int size=sizeof(local);
        require(!bind(server,(sockaddr*)&local,sizeof(local))&&!listen(server,8)&&!getsockname(server,(sockaddr*)&local,&size),"relay server fixture");port=ntohs(local.sin_port);
        char ip[32];InetNtopA(AF_INET,&address,ip,sizeof(ip));launcher=start("--relay "+std::to_string(port)+" "+ip+" "+std::to_string(hold)+" "+std::to_string(wait));
    }
    Program launcher{};
    Program start(const std::string& arguments){
        char self[MAX_PATH];GetModuleFileNameA(nullptr,self,MAX_PATH);std::string command="\""+std::string(self)+"\" "+arguments;STARTUPINFOA si{};si.cb=sizeof(si);PROCESS_INFORMATION pi{};
        require(CreateProcessA(self,command.data(),nullptr,nullptr,FALSE,CREATE_NO_WINDOW,nullptr,nullptr,&si,&pi)!=0,"relay fixture must launch");
        AssignProcessToJobObject(job,pi.hProcess);CloseHandle(pi.hThread);processes.push_back(pi.hProcess);return {pi.dwProcessId,created(pi.dwProcessId),pi.hProcess};
    }
    Program game(char id){return start("--relay-game "+std::to_string(port)+" "+id);}
    // The launcher's next connection to the server, and the game it really belongs to.
    std::pair<std::vector<uint8_t>,char> next(){
        fd_set ready;FD_ZERO(&ready);FD_SET(server,&ready);timeval limit{10,0};require(select(0,&ready,nullptr,nullptr,&limit)==1,"the launcher must dial the server");
        sockaddr_in from{};int size=sizeof(from);SOCKET s=accept(server,(sockaddr*)&from,&size);char id=0;require(recv(s,&id,1,0)==1,"the launcher must pass the game's data on");accepted.push_back(s);
        auto p=packet();memcpy(p.data()+12,&from.sin_addr.s_addr,4);memcpy(p.data()+16,&address,4);put16(p.data()+20,ntohs(from.sin_port));put16(p.data()+22,port);return {p,id};
    }
    ~RelayGames(){for(SOCKET s:accepted)closesocket(s);closesocket(server);CloseHandle(job);for(HANDLE p:processes){WaitForSingleObject(p,5000);CloseHandle(p);}}
};
static std::shared_ptr<Flow> relayedFlow(const std::vector<uint8_t>& p){std::lock_guard lk(flowMutex);auto it=flows.find({word(p.data()+12),word(p.data()+16),be16(p.data()+20),be16(p.data()+22),6});return it==flows.end()?nullptr:it->second;}
// 0: passed directly, otherwise the node of the relay it was sent to; -1: held back.
static int openRelayed(const std::vector<uint8_t>& syn){
    auto p=syn;WINDIVERT_ADDRESS addr{};addr.IPChecksum=addr.TCPChecksum=1;OwnerBatch fresh;PassThroughBatch out;unsigned before=sendCalls;
    require(processPacket(p,addr,fresh,&out),"the launcher's connection must be classified");
    if(!out.addresses.empty())return 0;auto f=relayedFlow(syn);return sendCalls>before&&f&&f->alive?(int)f->rule.proxy:-1;
}
static void launcherRelayChecks(){
    auto clear=[]{reset();std::scoped_lock lk(flowMutex,relayClaimMutex);flows.clear();aliases.clear();relayClaims.clear();};
    auto rule=[](const RelayGames::Program& p,uint32_t proxy,uint32_t blocked=0){return RouteRule{p.pid,proxy,p.birth,blocked,1};};
    clear();for(uint32_t id:{911u,912u,913u})Core_SetProxy(id,"127.0.0.1",1080,"","");
    {RelayGames t(0);auto a=t.game('a');auto [first,firstId]=t.next();auto b=t.game('b');auto [second,secondId]=t.next();
        std::vector<RouteRule> r{rule(t.launcher,911),rule(a,911),rule(b,912)};Core_ReplacePolicy(r.data(),3,L"\0");
        require(firstId=='a'&&secondId=='b',"games must be served in order");
        require(openRelayed(first)==911,"the first game uses its own node");
        require(openRelayed(second)==912,"a later game must use its own node, not the node of the launcher that carries it");
        require(openRelayed(second)==912&&flows.size()==2,"a repeated request stays with the same game");
        auto f=relayedFlow(second);require(f->ownerPid==b.pid&&f->ownerBirth==b.birth&&f->rule.pid==t.launcher.pid,"traffic counts for the game that causes it");
        r[0].proxy=913;Core_ReplacePolicy(r.data(),3,L"\0");require(f->alive&&relayedFlow(first)->alive,"moving the launcher to another node must not disconnect the games it carries");
        r[2].blocked=1;Core_ReplacePolicy(r.data(),3,L"\0");require(!f->alive&&relayedFlow(first)->alive,"blocking one game must close its connection only");
        // A game without a place must not get online through the launcher of another game.
        auto c=t.game('c');auto [third,thirdId]=t.next();r.push_back(rule(c,0,1));Core_ReplacePolicy(r.data(),4,L"\0");
        require(thirdId=='c'&&openRelayed(third)==-1&&!relayedFlow(third),"a blocked game must stay blocked behind the launcher");
        r[3]=rule(c,912);Core_ReplacePolicy(r.data(),4,L"\0");require(openRelayed(third)==912,"the same request goes through once the game has a place");
        // Its own connections, and those for a program without a rule, keep following the launcher.
        auto d=t.game('d');auto [fourth,fourthId]=t.next();require(fourthId=='d'&&d.pid&&openRelayed(fourth)==913,"a program without a rule follows the launcher");
        auto other=first;put16(other.data()+22,443);OwnerBatch table=tcpOwner(t.launcher.pid,other);PassThroughBatch out;WINDIVERT_ADDRESS addr{};
        require(processPacket(other,addr,table,&out)&&relayedFlow(first)&&flows.rbegin()->second,"the launcher's own connections are classified");
        auto own=std::find_if(flows.begin(),flows.end(),[](const auto& item){return item.first.dp==443;});require(own!=flows.end()&&own->second->rule.proxy==913&&!own->second->relayed,"the launcher's own connections use the launcher's node");}
    clear();for(uint32_t id:{911u,912u,913u})Core_SetProxy(id,"127.0.0.1",1080,"","");
    {RelayGames t(0);auto a=t.game('a');auto [first,id]=t.next();RouteRule r=rule(a,912);Core_ReplacePolicy(&r,1,L"\0");
        require(id=='a'&&openRelayed(first)==912,"a proxied game must not leave from the real address through a launcher without a rule");
        Core_ReplacePolicy(nullptr,0,L"\0");auto b=t.game('b');auto [second,otherId]=t.next();r=rule(a,912);Core_ReplacePolicy(&r,1,L"\0");
        require(otherId=='b'&&b.pid&&openRelayed(second)==0,"a program without any rule stays direct");}
    clear();for(uint32_t id:{911u,912u,913u})Core_SetProxy(id,"127.0.0.1",1080,"","");
    for(bool ruled:{true,false}){RelayGames t(0,600);auto a=t.game('a');auto [first,id]=t.next();std::vector<RouteRule> r{rule(a,912)};if(ruled)r.push_back(rule(t.launcher,911));Core_ReplacePolicy(r.data(),(uint32_t)r.size(),L"\0");
        require(id=='a'&&openRelayed(first)==912,"a launcher that takes its time still carries the game's connection");}
    clear();for(uint32_t id:{911u,912u,913u})Core_SetProxy(id,"127.0.0.1",1080,"","");
    // A game that connects before it has an entry of its own is known by the launcher that started it, here this program.
    {RelayGames t(0);auto b=t.game('b');auto [first,id]=t.next();const uint32_t self=GetCurrentProcessId();std::vector<RouteRule> r{rule(t.launcher,911),{self,912,created(self),0,1}};Core_ReplacePolicy(r.data(),2,L"\0");
        require(id=='b'&&openRelayed(first)==912,"a game just started follows its own launcher");auto f=relayedFlow(first);
        require(f->ownerPid==b.pid&&f->ownerBirth==b.birth,"traffic must count for the game, not for a launcher that is about to exit");
        r[1]=rule(b,912);Core_ReplacePolicy(r.data(),2,L"\0");require(f->alive,"the launcher's exit must not disconnect the game it started");
        TerminateProcess(b.handle,0);WaitForSingleObject(b.handle,5000);require(stillBound(*f),"the launcher may finish sending for a closed game");
        r.pop_back();Core_ReplacePolicy(r.data(),1,L"\0");require(f->alive,"a closed game's last data is not cut off");}
    clear();for(uint32_t id:{911u,912u,913u})Core_SetProxy(id,"127.0.0.1",1080,"","");
    // Three games connect before the launcher serves the first; packets may also be looked at in another order.
    {RelayGames t(3);std::map<char,RelayGames::Program> games;for(char id:{'a','b','c'}){games[id]=t.game(id);for(int i=0;i<200;i++){OwnerBatch b;auto* rows=(const MIB_TCPTABLE_OWNER_PID*)b.get(false,false);bool up=false;for(DWORD n=0;n<rows->dwNumEntries;n++)up|=rows->table[n].dwOwningPid==games[id].pid&&rows->table[n].dwState==MIB_TCP_STATE_ESTAB;if(up)break;Sleep(10);}}
        std::vector<std::pair<std::vector<uint8_t>,char>> dials;for(int i=0;i<3;i++)dials.push_back(t.next());
        std::vector<RouteRule> r{rule(t.launcher,911),rule(games['a'],911),rule(games['b'],912),rule(games['c'],913)};Core_ReplacePolicy(r.data(),4,L"\0");
        for(int i:{1,2,0})require(openRelayed(dials[i].first)==911+dials[i].second-'a',"games that connect together must not swap nodes");}
    clear();
}
// The error Windows sends when a relayed reply finds its socket closed names the real address to the server.
static void errorAnswerChecks(uint32_t pid,uint64_t birth){
    reset();RouteRule rule{pid,910,birth,0,0};Core_SetProxy(910,"127.0.0.1",1080,"","");Core_ReplacePolicy(&rule,1,L"\0");
    auto udp=packet(true);const Key key{word(udp.data()+12),word(udp.data()+16),41001,443,17};auto f=std::make_shared<Flow>();f->key=key;f->alias=42200;f->rule=rule;flows[key]=f;
    auto answer=[&](uint8_t type,uint16_t localPort){std::vector<uint8_t> p(56);p[0]=0x45;put16(p.data()+2,56);p[8]=64;p[9]=1;memcpy(p.data()+12,&key.src,4);memcpy(p.data()+16,&key.dst,4);p[20]=type;p[21]=3;
        p[28]=0x45;put16(p.data()+30,40);p[36]=64;p[37]=17;memcpy(p.data()+40,&key.dst,4);memcpy(p.data()+44,&key.src,4);put16(p.data()+48,443);put16(p.data()+50,localPort);return p;};
    auto direct=[&](std::vector<uint8_t> p){WINDIVERT_ADDRESS a{};a.Outbound=1;OwnerBatch owners;PassThroughBatch out;require(processPacket(p,a,owners,&out),"an ICMP packet needs no owner");return out.addresses.size()==1;};
    require(!direct(answer(3,41001)),"an error about a relayed conversation must not leave from the real address");
    require(direct(answer(3,41002)),"an error about a direct conversation still leaves without the global proxy");
    require(direct(answer(8,41001)),"ping stays direct");
    require(Core_ReplacePolicyEx(nullptr,0,L"\0\0",910,1,1)==1&&!direct(answer(3,41002)),"under the global proxy no error answer leaves for an outside address");
    require(direct(answer(8,41002)),"ping stays direct under the global proxy");
    flows.clear();reset();
}
static void exitWhileBlockingChecks(){
    char self[MAX_PATH];GetModuleFileNameA(nullptr,self,MAX_PATH);std::string command="\""+std::string(self)+"\" --exit-while-blocking";STARTUPINFOA si{};si.cb=sizeof(si);PROCESS_INFORMATION pi{};
    require(CreateProcessA(self,command.data(),nullptr,nullptr,FALSE,CREATE_NO_WINDOW,nullptr,nullptr,&si,&pi)!=0,"exit fixture must launch");
    DWORD waited=WaitForSingleObject(pi.hProcess,30000),code=1;GetExitCodeProcess(pi.hProcess,&code);if(waited)TerminateProcess(pi.hProcess,1);CloseHandle(pi.hThread);CloseHandle(pi.hProcess);
    require(!waited&&code==0,"ending the service while the core still blocks must not be a crash");
}
#include "VpnChecks.h"
int main(int argc,char** argv){
    if(argc>2&&!strcmp(argv[1],"--hold-udp"))return holdFixture(argv);
    if(argc>1&&!strcmp(argv[1],"--exit-while-blocking")){SetErrorMode(SEM_NOGPFAULTERRORBOX);_set_abort_behavior(0,_CALL_REPORTFAULT|_WRITE_ABORT_MSG);captureThread=std::thread([]{Sleep(INFINITE);});retryThread=std::thread([]{Sleep(INFINITE);});return 0;}
    if(argc>2&&!strncmp(argv[1],"--relay",7))return relayFixture(argc,argv);
    try{
        if(argc<2)throw std::runtime_error("Pass the official WinDivert.dll path.");
        HMODULE dll=LoadLibraryA(argv[1]);require(dll!=nullptr,"official parser DLL must load");
        wdParsePacket=(decltype(wdParsePacket))GetProcAddress(dll,"WinDivertHelperParsePacket");officialChecksums=(decltype(wdChecksums))GetProcAddress(dll,"WinDivertHelperCalcChecksums");
        require(wdParsePacket&&officialChecksums,"official helpers must exist");
        wdChecksums=fakeChecksums;wdSend=fakeSend;wdSendEx=fakeSendEx;wdRecvEx=fakeRecvEx;divert=(HANDLE)1;
        WSADATA ws;WSAStartup(MAKEWORD(2,2),&ws);listenPort=18000;
        uint32_t pid=parentPid();uint64_t birth=created(pid);require(pid&&birth,"live parent identity required");
        auto relayChecks=[&]{appIdChecks();acceptChecks();relayPortChecks(pid,birth);stopDrainChecks();resetChecks(pid,birth);ownershipChecks();pumpChecks();tcpWorkerChecks(pid,birth);udpRelayChecks(pid,birth);reapChecks();proxyAddressChecks();boundCacheChecks(pid,birth);};
        if(argc>2){if(!strcmp(argv[2],"R6"))r6Checks(parentPid(),created(parentPid()));else if(!strcmp(argv[2],"R4"))r4Checks();else if(!strcmp(argv[2],"R5"))r5Checks();else if(!strcmp(argv[2],"R3"))r3Checks(pid,birth);else if(!strcmp(argv[2],"P0-5"))p05Checks();else if(!strcmp(argv[2],"P0-6"))p06Checks(pid,birth);else if(!strcmp(argv[2],"P0-4"))p04Checks();else if(!strcmp(argv[2],"P0-1"))p01Checks(pid,birth);else if(!strcmp(argv[2],"RELAY"))relayChecks();else if(!strcmp(argv[2],"FILTER"))captureFilterChecks(dll);else if(!strcmp(argv[2],"LEFTOVER"))leftoverCopyChecks();else if(!strcmp(argv[2],"LAUNCHER"))launcherRelayChecks();else if(!strcmp(argv[2],"EXIT"))exitWhileBlockingChecks();else if(!strcmp(argv[2],"VPN"))vpnChecks();else throw std::runtime_error("Unknown check");}
        else {captureFilterChecks(dll);errorAnswerChecks(pid,birth);exitWhileBlockingChecks();launcherRelayChecks();localSandboxChecks(pid,birth);r6Checks(parentPid(),created(parentPid()));r4Checks();r8Checks();r5Checks();r3Checks(pid,birth);p01Checks(pid,birth);p04Checks();p05Checks();p06Checks(pid,birth);batchLoopChecks();sendFailureChecks();policyChecks(pid,birth);concurrentActivityChecks();socketReuseChecks();followedTreeChecks(pid,birth);leftoverCopyChecks();retryChecks();relayChecks();vpnChecks();reportBenchmark();shutdownChecks();reset();telemetryChecks();}
        printf("PASS: %u packet-path assertions; no capture handle opened.\n",checks);WSACleanup();return 0;
    }catch(const std::exception& e){fprintf(stderr,"FAIL: %s\n",e.what());return 1;}
}
