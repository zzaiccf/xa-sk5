// Packets of the VPN mode. They arrive on the adapter because the routes lead there, so no program has to be captured,
// opened or identified. TCP is handed to the relay's listener under the adapter's second address, UDP to the same
// workers as before. Only remote-control programs (and this service) are looked up, by the owner Windows lists for
// their socket and the name it knows for that process, and leave directly.
namespace vpn {
struct Metrics { std::atomic<uint64_t> read{0},written{0},writeFailures{0},fragments{0},resets{0},direct{0},held{0}; };
static Metrics metrics;

// ---- Wintun (official signed wintun.dll, used only through the calls of its public wintun.h) ----
static HMODULE library=nullptr;static void* adapter=nullptr;static void* session=nullptr;static HANDLE stopReading=nullptr;
static std::shared_mutex sessionMutex;
static void* (WINAPI* wtCreateAdapter)(LPCWSTR,LPCWSTR,const GUID*)=nullptr;
static void (WINAPI* wtCloseAdapter)(void*)=nullptr;
static void (WINAPI* wtGetAdapterLuid)(void*,NET_LUID*)=nullptr;
static void* (WINAPI* wtStartSession)(void*,DWORD)=nullptr;
static void (WINAPI* wtEndSession)(void*)=nullptr;
static HANDLE (WINAPI* wtGetReadWaitEvent)(void*)=nullptr;
static BYTE* (WINAPI* wtReceivePacket)(void*,DWORD*)=nullptr;
static void (WINAPI* wtReleaseReceivePacket)(void*,const BYTE*)=nullptr;
static BYTE* (WINAPI* wtAllocateSendPacket)(void*,DWORD)=nullptr;
static void (WINAPI* wtSendPacket)(void*,const BYTE*)=nullptr;
static void (WINAPI* wtSetLogger)(void (CALLBACK*)(int,DWORD64,LPCWSTR))=nullptr;
// What the adapter's own library reports, newest last; the only place that names the reason when Windows refuses one.
static std::mutex messageMutex;static std::deque<std::wstring> messages;
static void CALLBACK logMessage(int level,DWORD64,LPCWSTR text){std::lock_guard lk(messageMutex);messages.push_back((level>1?L"error: ":level?L"warning: ":L"")+std::wstring(text?text:L""));while(messages.size()>40)messages.pop_front();}
// Windows can still hold on to an adapter that was just removed or whose program was killed: creating the same one again
// then fails, and only after 15 seconds. Every start therefore takes the next of a fixed row of identities, so that no
// more than these can ever leave settings behind.
constexpr DWORD adapterIdentities=64;static DWORD adapterIdentity=0;
static void logMessages(const char* phase) {
    lifecycleEvent(phase);if(telemetryDirectory.empty())return;FILE* file=nullptr;if(_wfopen_s(&file,(telemetryDirectory+L"\\core-lifecycle.log").c_str(),L"a, ccs=UTF-8")||!file)return;
    {std::lock_guard lk(messageMutex);for(const auto& m:messages)fwprintf(file,L"  %u %s\n",adapterIdentity,m.c_str());}fclose(file);
}
static GUID adapterGuid(DWORD identity){return {0x783a5ea0+identity%adapterIdentities,0x5835,0x43ad,{0x86,0x9e,0x6f,0xcd,0x5a,0x31,0x02,0x01}};}
static const wchar_t identityKey[]=L"SOFTWARE\\xa sk5";static const wchar_t identityValue[]=L"VpnAdapter";
static DWORD readIdentity(){DWORD value=0,size=sizeof(value);return RegGetValueW(HKEY_LOCAL_MACHINE,identityKey,identityValue,RRF_RT_REG_DWORD,nullptr,&value,&size)==ERROR_SUCCESS?value%adapterIdentities:0;}
static void writeIdentity(DWORD value){value%=adapterIdentities;RegSetKeyValueW(HKEY_LOCAL_MACHINE,identityKey,identityValue,REG_DWORD,&value,sizeof(value));}
constexpr DWORD ringBytes=0x800000;
// TCP ends on this computer, so its segments may be large; a datagram up to this size stays in one piece.
static uint32_t adapterMtu=9000;

static bool write(const uint8_t* p,uint32_t length) {
    std::shared_lock lk(sessionMutex);if(!session)return false;
    BYTE* out=wtAllocateSendPacket(session,length);if(!out){++metrics.writeFailures;return false;}
    memcpy(out,p,length);wtSendPacket(session,out);++metrics.written;return true;
}

// ---- Checksums ----
static uint16_t fold(uint32_t sum){while(sum>>16)sum=(sum&0xffff)+(sum>>16);return (uint16_t)sum;}
static uint32_t sumWords(const uint8_t* p,size_t length,uint32_t sum=0){size_t i=0;for(;i+1<length;i+=2)sum+=be16(p+i);if(i<length)sum+=(uint32_t)p[i]<<8;return sum;}
// RFC 1624: only the exchanged words count, the payload is not read again.
static void adjust(uint8_t* checksum,const uint8_t* before,const uint8_t* after,size_t bytes) {
    uint32_t sum=(uint16_t)~be16(checksum);for(size_t i=0;i<bytes;i+=2)sum+=(uint32_t)(uint16_t)~be16(before+i)+be16(after+i);
    put16(checksum,(uint16_t)~fold(sum));
}
static void translate(uint8_t* p,uint32_t ip,uint32_t source,uint32_t destination,uint16_t sourcePort,uint16_t destinationPort) {
    uint8_t before[12],after[12];memcpy(before,p+12,8);memcpy(before+8,p+ip,4);
    memcpy(after,&source,4);memcpy(after+4,&destination,4);put16(after+8,sourcePort);put16(after+10,destinationPort);
    adjust(p+10,before,after,8);adjust(p+ip+16,before,after,12);memcpy(p+12,after,8);memcpy(p+ip,after+8,4);
}
// A packet built here: 20-byte IPv4 header and a TCP or UDP part with empty checksums.
static void seal(uint8_t* p,uint32_t length) {
    put16(p+10,0);put16(p+10,(uint16_t)~fold(sumWords(p,20)));
    uint8_t* checksum=p+20+(p[9]==6?16:6);put16(checksum,0);
    uint16_t value=(uint16_t)~fold(sumWords(p+20,length-20,sumWords(p+12,8,(uint32_t)p[9]+length-20)));
    if(p[9]==17&&!value)value=0xffff;
    put16(checksum,value);
}
static bool datagramToProgram(uint32_t source,uint16_t sourcePort,uint32_t destination,uint16_t destinationPort,const uint8_t* payload,size_t length) {
    if(length>65507)return false;
    std::vector<uint8_t> p(28+length);p[0]=0x45;put16(p.data()+2,(uint16_t)p.size());p[8]=64;p[9]=17;memcpy(p.data()+12,&source,4);memcpy(p.data()+16,&destination,4);
    put16(p.data()+20,sourcePort);put16(p.data()+22,destinationPort);put16(p.data()+24,(uint16_t)(8+length));if(length)memcpy(p.data()+28,payload,length);
    seal(p.data(),(uint32_t)p.size());return write(p.data(),(uint32_t)p.size());
}
static void refuse(const uint8_t* p,uint32_t length) {
    std::array<uint8_t,40> r{};if(!buildReset({p,length},r))return;
    seal(r.data(),40);if(write(r.data(),40))++metrics.resets;
}

// ---- Who sent it ----
static uint32_t socketOwner(const Key& key) {
    const bool udp=key.protocol==17;DWORD size=0;std::vector<uint8_t> data;DWORD rc=ERROR_INSUFFICIENT_BUFFER;
    for(int i=0;i<3&&rc==ERROR_INSUFFICIENT_BUFFER;i++){if(size)size+=4096;data.resize(size);
        rc=udp?GetExtendedUdpTable(size?data.data():nullptr,&size,FALSE,AF_INET,UDP_TABLE_OWNER_PID,0):GetExtendedTcpTable(size?data.data():nullptr,&size,FALSE,AF_INET,TCP_TABLE_OWNER_PID_ALL,0);}
    if(rc!=NO_ERROR||data.empty())return 0;
    if(udp){const auto* t=(const MIB_UDPTABLE_OWNER_PID*)data.data();uint32_t any=0;
        for(DWORD i=0;i<t->dwNumEntries;i++){const auto& r=t->table[i];if(ntohs((u_short)r.dwLocalPort)!=key.sp)continue;if(r.dwLocalAddr==key.src)return r.dwOwningPid;if(!r.dwLocalAddr)any=r.dwOwningPid;}
        return any;}
    const auto* t=(const MIB_TCPTABLE_OWNER_PID*)data.data();
    for(DWORD i=0;i<t->dwNumEntries;i++){const auto& r=t->table[i];if(r.dwLocalAddr==key.src&&ntohs((u_short)r.dwLocalPort)==key.sp&&r.dwRemoteAddr==key.dst&&ntohs((u_short)r.dwRemotePort)==key.dp&&r.dwOwningPid)return r.dwOwningPid;}
    return 0;
}
// The path Windows keeps for a process number. The process itself is not opened.
static std::wstring programPath(uint32_t pid) {
    using Query=LONG(NTAPI*)(ULONG,PVOID,ULONG,PULONG);static const auto query=(Query)GetProcAddress(GetModuleHandleW(L"ntdll.dll"),"NtQuerySystemInformation");
    if(!query||!pid)return {};
    struct Request { HANDLE process;USHORT length,maximum;PWSTR buffer; };constexpr ULONG processIdInformation=88;constexpr LONG lengthMismatch=(LONG)0xC0000004;
    std::vector<wchar_t> text(512);
    for(int i=0;i<2;i++) {
        Request request{(HANDLE)(ULONG_PTR)pid,0,(USHORT)(text.size()*sizeof(wchar_t)),text.data()};const LONG status=query(processIdInformation,&request,sizeof(request),nullptr);
        if(status>=0)return std::wstring(request.buffer,request.length/sizeof(wchar_t));
        if(status!=lengthMismatch)return {};
        text.resize(32767);
    }
    return {};
}
static bool remoteProgram(uint32_t pid) {
    std::vector<std::wstring> images;{std::shared_lock lk(stateMutex);if(!globalBypassRemote||remoteImages.empty())return false;images=remoteImages;}
    const auto path=programPath(pid);if(path.empty())return false;
    const auto slash=path.rfind(L'\\');const std::wstring name=slash==std::wstring::npos?path:path.substr(slash+1);
    for(const auto& image:images) {
        if(image.find_first_of(L"\\/")==std::wstring::npos){if(_wcsicmp(image.c_str(),name.c_str())==0)return true;continue;}
        std::wstring normal=image;std::replace(normal.begin(),normal.end(),L'/',L'\\');
        try{if(_wcsicmp(sandboxFirewall::appIdPath(normal).c_str(),path.c_str())==0)return true;}catch(const sandboxFirewall::Error&){}
    }
    return false;
}

// ---- Datagrams of programs that leave directly ----
// One socket for one local port, whatever the destination: hole punching needs the same outside port for the server
// that arranges the meeting and for the other computer.
struct DirectPort { uint16_t port=0;SOCKET socket=INVALID_SOCKET;std::atomic<bool> ended{false};std::atomic<uint64_t> last{GetTickCount64()}; };
static std::mutex directMutex;static std::map<uint16_t,std::shared_ptr<DirectPort>> directPorts;
constexpr uint64_t directIdleMs=180000;constexpr size_t maxDirectPorts=256;
static bool udpPortOpen(uint16_t port){return socketOwner({address,0,port,0,17})!=0;}
static void directReceiver(std::shared_ptr<DirectPort> d) {
    std::vector<uint8_t> data(65535);uint64_t checked=GetTickCount64();
    while(active&&running&&!d->ended) {
        sockaddr_in from{};int size=sizeof(from);const int n=recvfrom(d->socket,(char*)data.data(),(int)data.size(),0,(sockaddr*)&from,&size);
        const uint64_t now=GetTickCount64();
        if(n>=0){d->last=now;datagramToProgram(from.sin_addr.s_addr,ntohs(from.sin_port),address,d->port,data.data(),(size_t)n);}
        else {const int e=WSAGetLastError();if(e!=WSAETIMEDOUT&&e!=WSAECONNRESET&&e!=WSAENETRESET&&e!=WSAEMSGSIZE&&!networkAway(e))break;if(networkAway(e))Sleep(100);}
        if(elapsedSince(now,checked)>=2000){checked=now;if(elapsedSince(now,d->last)>directIdleMs||!udpPortOpen(d->port))break;}
    }
    std::lock_guard lk(directMutex);auto it=directPorts.find(d->port);if(it!=directPorts.end()&&it->second==d)directPorts.erase(it);closesocket(d->socket);d->socket=INVALID_SOCKET;
}
static void bindInternet(SOCKET s){bindOutside(s,inet_addr("1.1.1.1"));}
static uint32_t directSource=INADDR_ANY; // the checks stay on loopback
static void sendDirect(const Key& key,const uint8_t* payload,size_t length) {
    if(stopping)return;
    std::lock_guard lk(directMutex);auto it=directPorts.find(key.sp);
    if(it==directPorts.end()) {
        if(directPorts.size()>=maxDirectPorts||workers>=maxWorkers)return;
        auto d=std::make_shared<DirectPort>();d->port=key.sp;d->socket=socket(AF_INET,SOCK_DGRAM,IPPROTO_UDP);if(d->socket==INVALID_SOCKET)return;
        bindInternet(d->socket);configure_udp_socket(d->socket,262144,1000);sockaddr_in any{};any.sin_family=AF_INET;any.sin_addr.s_addr=directSource;
        if(bind(d->socket,(sockaddr*)&any,sizeof(any))||!spawn([d](){directReceiver(d);})){closesocket(d->socket);return;}
        it=directPorts.emplace(key.sp,d).first;++metrics.direct;
    }
    it->second->last=GetTickCount64();
    sockaddr_in to{};to.sin_family=AF_INET;to.sin_addr.s_addr=key.dst;to.sin_port=htons(key.dp);
    sendto(it->second->socket,(const char*)payload,(int)length,0,(sockaddr*)&to,sizeof(to));
}
// Ends the receivers at once instead of at their next timeout.
static void closeDirectPorts(){std::lock_guard lk(directMutex);for(auto& [port,d]:directPorts){d->ended=true;if(d->socket!=INVALID_SOCKET)CancelIoEx((HANDLE)d->socket,nullptr);}}
static bool directPort(uint16_t port){std::lock_guard lk(directMutex);return directPorts.count(port)!=0;}

// ---- Packets from programs ----
static std::shared_ptr<Flow> openFlow(const Key& key,uint32_t pid,bool direct,const uint8_t* p,uint32_t length,uint32_t syn) { // flowMutex is held
    RouteRule rule{0,0,0,0,2};
    if(!direct) {
        // The node is being checked or did not pass: hold the packet. The program repeats it, and nothing leaves directly.
        std::shared_lock lk(stateMutex);if(globalState!=1||profiles.find(globalProxy)==profiles.end()){++metrics.held;return nullptr;}
        rule.proxy=globalProxy;
    }
    if(stopping)return nullptr;
    if(liveFlowCount.load()>=maxLiveFlows||workers>=maxWorkers){++packetMetrics.flowCapHits;rareEvent(flowCapLogged,"flow-cap");if(key.protocol==6)refuse(p,length);return nullptr;}
    auto f=std::make_shared<Flow>();f->tunnel=true;f->seen=pid;f->key=key;f->rule=rule;f->syn=syn;
    if(key.protocol==6) {
        f->relay=listenPort;for(unsigned n=0;n<40000;n++){if(++nextAlias>60000)nextAlias=20000;if(!aliases.count(nextAlias)&&!aliasRetired(nextAlias)){f->alias=nextAlias;break;}}
        if(!f->alias)return nullptr;
        aliases[f->alias]=f;
    } else f->wake=CreateEventW(nullptr,TRUE,FALSE,nullptr);
    if(direct)++metrics.direct;
    flows[key]=f;trace(*f,Captured);return f;
}
static bool leavesDirectly(const Key& key,uint32_t& pid){pid=socketOwner(key);return pid&&(pid==GetCurrentProcessId()||remoteProgram(pid));}
static void tcpPacket(uint8_t* p,uint32_t length,uint32_t ip) {
    if(ip+20>length)return;
    const uint8_t flags=p[ip+13];const Key key{word(p+12),word(p+16),be16(p+ip),be16(p+ip+2),6};
    if(key.src==address&&key.dst==peer&&relayPort(key.sp)) { // the relay's side of a connection
        std::shared_ptr<Flow> f;{std::lock_guard lk(flowMutex);auto it=aliases.find(key.dp);if(it!=aliases.end()&&it->second->tunnel)f=it->second;}
        if(!f||(!stillBoundCached(*f)&&!(flags&5)))return;
        translate(p,ip,f->key.dst,f->key.src,f->key.dp,f->key.sp);write(p,length);return;
    }
    const bool syn=(flags&0x12)==2;const uint32_t sequence=word(p+ip+4);std::shared_ptr<Flow> f;
    {std::lock_guard lk(flowMutex);auto it=flows.find(key);if(it!=flows.end())f=it->second;
        // The same SYN again belongs to the same connection; another one means that the program reuses its port.
        if(f&&syn&&(!f->alive||f->syn!=sequence)){f->close();flows.erase(it);f.reset();}}
    if(f&&!syn&&!f->alive&&!hasTcpPayload({p,length})){translate(p,ip,peer,address,f->alias,f->relay);write(p,length);return;} // the last FIN and ACK of a finished connection
    if(f&&(!f->alive||!stillBoundCached(*f))){f->close(PolicyClosed);if(!syn){refuse(p,length);return;}f.reset();}
    if(!f) {
        if(!syn){refuse(p,length);return;}
        uint32_t pid=0;const bool direct=leavesDirectly(key,pid);
        std::lock_guard lk(flowMutex);flows.erase(key);f=openFlow(key,pid,direct,p,length,sequence);if(!f)return;
    }
    f->last=GetTickCount64();translate(p,ip,peer,address,f->alias,f->relay);write(p,length);
}
static void udpPacket(uint8_t* p,uint32_t length,uint32_t ip) {
    const uint32_t size=be16(p+ip+4);if(size<8||ip+size>length)return;
    const Key key{word(p+12),word(p+16),be16(p+ip),be16(p+ip+2),17};const uint32_t to=ntohl(key.dst);
    if((to&0xf0000000)==0xe0000000||to==0xffffffff||key.dst==(address|~prefixMask(adapterPrefix)))return; // discovery stays on the local network
    std::shared_ptr<Flow> f;{std::lock_guard lk(flowMutex);auto it=flows.find(key);if(it!=flows.end()){f=it->second;if(!f->alive){flows.erase(it);f.reset();}}}
    if(f&&!stillBoundCached(*f)){f->close(PolicyClosed);f.reset();}
    bool fresh=false;
    if(!f) {
        // Names of remote-control services resolve without the node, so that its outage never keeps such a tool away.
        const bool name=key.dp==53&&directDnsQuery(p,length);
        if(!name&&directPort(key.sp)){sendDirect(key,p+ip+8,size-8);return;}
        uint32_t pid=0;const bool direct=!name&&leavesDirectly(key,pid);
        if(direct){sendDirect(key,p+ip+8,size-8);return;}
        std::lock_guard lk(flowMutex);flows.erase(key);f=openFlow(key,pid,name,p,length,0);if(!f)return;
        fresh=true;
    }
    f->last=GetTickCount64();enqueueDatagram(*f,p+ip+8,p+ip+size,0,0,length);
    if(fresh&&!spawn([f](){udpWorker(f);})){rareEvent(spawnFailureLogged,"spawn-failed");f->close(UdpFailed,ERROR_NOT_ENOUGH_MEMORY);}
}
// A datagram larger than the adapter's packets comes in pieces, in order and right after each other, as this computer
// sends them. Only the reader uses these.
struct Pieces { uint64_t since=0;uint32_t header=0;std::vector<uint8_t> data; };
static std::map<std::tuple<uint32_t,uint32_t,uint16_t>,Pieces> pieces;
static void datagramPiece(const uint8_t* p,uint32_t length,uint32_t ip) {
    const uint32_t field=be16(p+6),offset=(field&0x1fff)*8;const uint64_t now=GetTickCount64();const auto key=std::make_tuple(word(p+12),word(p+16),be16(p+4));
    if(pieces.size()>=32)std::erase_if(pieces,[&](const auto& e){return elapsedSince(now,e.second.since)>1000;});
    if(!offset){if(pieces.size()<64)pieces[key]={now,ip,{p,p+length}};else ++metrics.fragments;return;}
    auto it=pieces.find(key);if(it==pieces.end()){++metrics.fragments;return;}auto& whole=it->second;
    if(whole.data.size()-whole.header!=offset||whole.data.size()+length-ip>65535){++metrics.fragments;pieces.erase(it);return;}
    whole.data.insert(whole.data.end(),p+ip,p+length);if(field&0x2000)return;
    auto data=std::move(whole.data);const uint32_t header=whole.header;pieces.erase(it);
    put16(data.data()+2,(uint16_t)data.size());put16(data.data()+6,0);udpPacket(data.data(),(uint32_t)data.size(),header);
}
// IPv6 has no route here (the firewall refuses it, so programs change to IPv4 at once) and SOCKS carries no ICMP.
static void packet(uint8_t* p,uint32_t size) {
    ++metrics.read;if(size<28||(p[0]>>4)!=4)return;
    const uint32_t ip=(p[0]&15)*4,length=be16(p+2);if(ip<20||length>size||ip+8>length)return;
    if(be16(p+6)&0x3fff){if(p[9]==17)datagramPiece(p,length,ip);else ++metrics.fragments;return;}
    if(p[9]==6)tcpPacket(p,length,ip);else if(p[9]==17)udpPacket(p,length,ip);
}
static void readLoop() {
    HANDLE waits[2]={stopReading,wtGetReadWaitEvent(session)};
    while(active&&running) {
        DWORD size=0;BYTE* p=wtReceivePacket(session,&size);
        if(p){packet(p,size);wtReleaseReceivePacket(session,p);continue;}
        const DWORD error=GetLastError();
        if(error==ERROR_NO_MORE_ITEMS){if(WaitForMultipleObjects(2,waits,FALSE,INFINITE)!=WAIT_OBJECT_0+1)break;continue;}
        if(active&&running){lastError=error;markCaptureFailed();}break; // the adapter is gone: disabled or removed by the user
    }
}

// ---- Changes of the computer's networks ----
static HANDLE networkChanged=nullptr;static std::thread networkThread;static HANDLE routeNotice=nullptr,interfaceNotice=nullptr;
static void NETIOAPI_API_ routeCallback(PVOID,PMIB_IPFORWARD_ROW2,MIB_NOTIFICATION_TYPE){if(networkChanged)SetEvent(networkChanged);}
static void NETIOAPI_API_ interfaceCallback(PVOID,PMIB_IPINTERFACE_ROW,MIB_NOTIFICATION_TYPE){if(networkChanged)SetEvent(networkChanged);}
static void networkLoop() {
    HANDLE waits[2]={stopReading,networkChanged};
    while(running) {
        const DWORD woke=WaitForMultipleObjects(2,waits,FALSE,30000);if(woke==WAIT_OBJECT_0||!running)break;
        if(woke==WAIT_OBJECT_0+1&&WaitForSingleObject(stopReading,150)==WAIT_OBJECT_0)break; // changes come in bursts
        readNetworks();{std::lock_guard lk(routeMutex);if(running)updateLanRoutesLocked();}
        std::lock_guard lk(directMutex);for(auto& [port,d]:directPorts)if(d->socket!=INVALID_SOCKET)bindInternet(d->socket);
    }
}

// ---- Start and stop (lifecycleMutex is held) ----
static void closeAdapter() {
    setRoutes(false);
    if(routeNotice){CancelMibChangeNotify2(routeNotice);routeNotice=nullptr;}if(interfaceNotice){CancelMibChangeNotify2(interfaceNotice);interfaceNotice=nullptr;}
    if(stopReading)SetEvent(stopReading);
    if(captureThread.joinable())captureThread.join();if(networkThread.joinable())networkThread.join();
    {std::unique_lock lk(sessionMutex);if(session){wtEndSession(session);session=nullptr;}}
    if(adapter){wtCloseAdapter(adapter);adapter=nullptr;}adapterLuid=0;
    for(HANDLE* h:{&stopReading,&networkChanged})if(*h){CloseHandle(*h);*h=nullptr;}
}
static bool bindListener() {
    listener=socket(AF_INET,SOCK_STREAM,IPPROTO_TCP);sockaddr_in local{};local.sin_family=AF_INET;local.sin_addr.s_addr=address;int length=sizeof(local);u_long nonblocking=1;bool bound=false;
    for(int i=0;i<60&&!(bound=!bind(listener,(sockaddr*)&local,sizeof(local)))&&WSAGetLastError()==WSAEADDRNOTAVAIL;i++)Sleep(50); // the address becomes usable a moment later
    if(!bound||listen(listener,SOMAXCONN)||ioctlsocket(listener,FIONBIO,&nonblocking)||getsockname(listener,(sockaddr*)&local,&length)){
        lastError=WSAGetLastError();if(listener!=INVALID_SOCKET)closesocket(listener);listener=INVALID_SOCKET;return false;}
    listenPort=ntohs(local.sin_port);return true;
}
static bool openAdapter() {
    address=chooseAddress();peer=htonl(ntohl(address)+1);
    for(int attempt=0;attempt<2&&!adapter;attempt++) {
        adapterIdentity=readIdentity();writeIdentity(adapterIdentity+1);const GUID id=adapterGuid(adapterIdentity);
        const uint64_t began=GetTickCount64();adapter=wtCreateAdapter(L"xa sk5",L"xa sk5",&id);if(!adapter)lastError=GetLastError();
        if(!adapter||GetTickCount64()-began>5000)logMessages(adapter?"vpn-adapter-slow":"vpn-adapter-refused");
    }
    if(!adapter)return false;lastError=0;
    NET_LUID luid{};wtGetAdapterLuid(adapter,&luid);adapterLuid=luid.Value;
    if(const DWORD rc=configureAdapter(luid.Value,adapterMtu);rc!=NO_ERROR){lastError=rc;return false;}
    {std::unique_lock lk(sessionMutex);session=wtStartSession(adapter,ringBytes);}if(!session){lastError=GetLastError();return false;}
    stopReading=CreateEventW(nullptr,TRUE,FALSE,nullptr);networkChanged=CreateEventW(nullptr,FALSE,FALSE,nullptr);if(!stopReading||!networkChanged){lastError=GetLastError();return false;}
    readNetworks();return bindListener();
}
static void startThreads() {
    captureFailed=false;
    captureThread=std::thread([](){try{readLoop();}catch(...){lastError=ERROR_UNHANDLED_EXCEPTION;markCaptureFailed();}});
    NotifyRouteChange2(AF_INET,routeCallback,nullptr,FALSE,&routeNotice);NotifyIpInterfaceChange(AF_INET,interfaceCallback,nullptr,FALSE,&interfaceNotice);
    networkThread=std::thread([](){try{networkLoop();}catch(...){lastError=ERROR_UNHANDLED_EXCEPTION;}});
}
static void unload(){if(library){if(wtSetLogger)wtSetLogger(nullptr);FreeLibrary(library);library=nullptr;}}
static bool load(const wchar_t* path) {
    library=LoadLibraryExW(path,nullptr,LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR|LOAD_LIBRARY_SEARCH_SYSTEM32);if(!library){lastError=GetLastError();return false;}
    const auto find=[](auto& target,const char* name){target=(std::remove_reference_t<decltype(target)>)GetProcAddress(library,name);return target!=nullptr;};
    if(find(wtCreateAdapter,"WintunCreateAdapter")&&find(wtCloseAdapter,"WintunCloseAdapter")&&find(wtGetAdapterLuid,"WintunGetAdapterLUID")&&find(wtStartSession,"WintunStartSession")&&
        find(wtEndSession,"WintunEndSession")&&find(wtGetReadWaitEvent,"WintunGetReadWaitEvent")&&find(wtReceivePacket,"WintunReceivePacket")&&find(wtReleaseReceivePacket,"WintunReleaseReceivePacket")&&
        find(wtAllocateSendPacket,"WintunAllocateSendPacket")&&find(wtSendPacket,"WintunSendPacket")&&find(wtSetLogger,"WintunSetLogger")){wtSetLogger(logMessage);return true;}
    lastError=ERROR_PROC_NOT_FOUND;unload();return false;
}
}
