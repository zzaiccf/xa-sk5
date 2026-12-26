// VPN mode with an adapter that exists only in this process: what programs send is handed to vpn::packet, what they would
// receive is collected. No adapter is created, no route or setting changed, wintun.dll is not loaded.
static std::mutex tunnelMutex;static std::vector<std::vector<uint8_t>> tunnelOut;static thread_local std::vector<uint8_t> tunnelPending;
static BYTE* WINAPI tunnelAllocate(void*,DWORD size){tunnelPending.assign(size,0);return tunnelPending.data();}
static void WINAPI tunnelSend(void*,const BYTE*){std::lock_guard lk(tunnelMutex);tunnelOut.push_back(tunnelPending);}
static std::vector<std::vector<uint8_t>> tunnelTake(){std::lock_guard lk(tunnelMutex);return std::exchange(tunnelOut,{});}
static bool tunnelWait(std::vector<uint8_t>& p,int ms){return waitFor([&]{std::lock_guard lk(tunnelMutex);if(tunnelOut.empty())return false;p=tunnelOut.front();tunnelOut.erase(tunnelOut.begin());return true;},ms);}
static std::vector<uint8_t> tunnelPacket(uint8_t protocol,uint32_t src,uint16_t sp,uint32_t dst,uint16_t dp,const std::vector<uint8_t>& payload={},uint8_t flags=2,uint32_t seq=1000){
    const size_t head=protocol==6?40:28;std::vector<uint8_t> p(head+payload.size());p[0]=0x45;put16(p.data()+2,(uint16_t)p.size());p[8]=64;p[9]=protocol;memcpy(p.data()+12,&src,4);memcpy(p.data()+16,&dst,4);
    put16(p.data()+20,sp);put16(p.data()+22,dp);
    if(protocol==6){const uint32_t number=htonl(seq);memcpy(p.data()+24,&number,4);p[32]=0x50;p[33]=flags;put16(p.data()+34,64240);}else put16(p.data()+24,(uint16_t)(8+payload.size()));
    if(!payload.empty())memcpy(p.data()+head,payload.data(),payload.size());vpn::seal(p.data(),(uint32_t)p.size());return p;
}
// The official helper computes the sums from nothing; it has to find the same ones.
static bool sumsRight(const std::vector<uint8_t>& p){auto again=p;put16(again.data()+10,0);put16(again.data()+20+(p[9]==6?16:6),0);return officialChecksums(again.data(),(UINT)again.size(),nullptr,0)&&again==p;}
static void enter(std::vector<uint8_t> p){vpn::packet(p.data(),(uint32_t)p.size());}
static bool addressed(const std::vector<uint8_t>& p,uint32_t src,uint16_t sp,uint32_t dst,uint16_t dp){return p.size()>=28&&word(p.data()+12)==src&&word(p.data()+16)==dst&&be16(p.data()+20)==sp&&be16(p.data()+22)==dp&&sumsRight(p);}
static SOCKET loopbackDatagram(uint16_t& port){
    SOCKET s=socket(AF_INET,SOCK_DGRAM,IPPROTO_UDP);sockaddr_in a{};a.sin_family=AF_INET;a.sin_addr.s_addr=inet_addr("127.0.0.1");int n=sizeof(a);DWORD timeout=3000;setsockopt(s,SOL_SOCKET,SO_RCVTIMEO,(char*)&timeout,sizeof(timeout));
    require(!bind(s,(sockaddr*)&a,n)&&!getsockname(s,(sockaddr*)&a,&n),"loopback datagram socket");port=ntohs(a.sin_port);return s;
}
// A program of its own that owns a datagram socket, as the owner of a socket is read from Windows.
static int holdFixture(char** argv){WSADATA ws;WSAStartup(MAKEWORD(2,2),&ws);SOCKET s=socket(AF_INET,SOCK_DGRAM,IPPROTO_UDP);sockaddr_in a{};a.sin_family=AF_INET;a.sin_addr.s_addr=inet_addr("127.0.0.1");a.sin_port=htons((uint16_t)atoi(argv[2]));if(bind(s,(sockaddr*)&a,sizeof(a)))return 1;Sleep(60000);return 0;}
struct Holder {
    HANDLE process=nullptr;uint32_t pid=0;uint16_t port=0;
    Holder(){closesocket(loopbackDatagram(port));char self[MAX_PATH];GetModuleFileNameA(nullptr,self,MAX_PATH);std::string command="\""+std::string(self)+"\" --hold-udp "+std::to_string(port);STARTUPINFOA si{};si.cb=sizeof(si);PROCESS_INFORMATION pi{};
        require(CreateProcessA(self,command.data(),nullptr,nullptr,FALSE,CREATE_NO_WINDOW,nullptr,nullptr,&si,&pi)!=0,"socket holder must launch");CloseHandle(pi.hThread);process=pi.hProcess;pid=pi.dwProcessId;
        require(waitFor([&]{return vpn::socketOwner({inet_addr("127.0.0.1"),0,port,0,17})==pid;},5000),"Windows names the program that owns a datagram socket");}
    ~Holder(){end();}
    void end(){if(process){TerminateProcess(process,0);WaitForSingleObject(process,5000);CloseHandle(process);process=nullptr;}}
};
static void vpnSumChecks(){
    const uint32_t app=inet_addr("172.19.0.1"),second=inet_addr("172.19.0.2"),game=inet_addr("203.0.113.20");std::mt19937 random(7);
    for(size_t n:{0,1,2,3,576,1399,8960})for(uint8_t protocol:{(uint8_t)6,(uint8_t)17}){std::vector<uint8_t> payload(n);for(auto& b:payload)b=(uint8_t)random();require(sumsRight(tunnelPacket(protocol,app,50000,game,443,payload,0x18)),"a packet built here has the right sums");}
    for(int i=0;i<20000;i++){std::vector<uint8_t> payload(random()%64);for(auto& b:payload)b=(uint8_t)(i%5?random():0xff);auto p=tunnelPacket(6,random(),(uint16_t)random(),random(),(uint16_t)random(),payload,(uint8_t)(random()&0x3f),random());
        const uint32_t from=i%3?random():second,to=i%3?random():app;const uint16_t sp=(uint16_t)random(),dp=(uint16_t)random();vpn::translate(p.data(),20,from,to,sp,dp);require(addressed(p,from,sp,to,dp),"a translated packet keeps the right sums without its payload being read");}
    const auto start=std::chrono::steady_clock::now();auto p=tunnelPacket(6,app,50000,game,443,std::vector<uint8_t>(8960),0x18);for(int i=0;i<1000000;i++)vpn::translate(p.data(),20,i&1?app:second,i&1?game:app,(uint16_t)i,443);
    printf("vpn_translate: %.0f ns a packet\n",elapsedMs(start));require(sumsRight(p),"a million translations leave no error");
}
static void vpnTcpChecks(){
    const uint32_t app=vpn::address,second=vpn::peer,game=inet_addr("203.0.113.20");FakeSocks socks;Core_SetProxy(910,"127.0.0.1",socks.port,"","");Core_SetProxy(911,"127.0.0.1",socks.port,"","");
    // While the node is checked nothing is answered and nothing leaves; the program repeats its request by itself.
    const uint64_t held=vpn::metrics.held;Core_ReplacePolicyEx(nullptr,0,L"\0",910,2,1);const auto syn=tunnelPacket(6,app,50001,game,443);enter(syn);
    require(tunnelTake().empty()&&flows.empty()&&vpn::metrics.held==held+1,"a connection waits while the node is checked");
    Core_ReplacePolicyEx(nullptr,0,L"\0",910,1,1);enter(syn);auto out=tunnelTake();
    require(out.size()==1&&flows.size()==1&&addressed(out[0],second,be16(out[0].data()+20),app,listenPort),"a program's connection reaches the relay from the adapter's second address");
    const uint16_t alias=be16(out[0].data()+20);const auto first=flows.begin()->second;require(first->rule.proxy==910&&aliases[alias]==first,"it belongs to the node of the global proxy");
    enter(syn);out=tunnelTake();require(out.size()==1&&be16(out[0].data()+20)==alias&&flows.size()==1,"a repeated request belongs to the same connection");
    enter(tunnelPacket(6,app,listenPort,second,alias,{},0x12,7000));out=tunnelTake();require(out.size()==1&&addressed(out[0],game,443,app,50001),"the relay's answer comes from the server the program asked");
    enter(tunnelPacket(6,app,listenPort,second,(uint16_t)(alias+1),{},0x12,7000));require(tunnelTake().empty(),"an answer without a connection goes nowhere");
    enter(tunnelPacket(6,app,50001,game,443,{},2,90000));out=tunnelTake();require(!first->alive&&out.size()==1&&be16(out[0].data()+20)!=alias&&flows.size()==1,"a program that uses its port again gets a new connection");
    enter(tunnelPacket(6,app,50002,game,443,{1,2,3},0x18,5));out=tunnelTake();require(out.size()==1&&(out[0][33]&4)&&addressed(out[0],game,443,app,50002),"a connection from before the start is ended, so that the program opens it again");
    enter(tunnelPacket(6,app,50002,game,443,{},4,5));require(tunnelTake().empty(),"an end is not answered");
    const auto next=flows.begin()->second;Core_ReplacePolicyEx(nullptr,0,L"\0",911,1,1);require(!next->alive&&lastStage(next->id)==PolicyClosed,"another node ends the connections of the old one");
    enter(tunnelPacket(6,app,50001,game,443,{1},0x18,90001));out=tunnelTake();require(out.size()==1&&(out[0][33]&4)&&addressed(out[0],game,443,app,50001),"and the program hears of it with its next data");
    enter(tunnelPacket(6,app,50001,game,443,{},0x11,90001));out=tunnelTake();require(out.size()==1&&addressed(out[0],second,next->alias,app,listenPort),"the last packets of a finished connection still reach the relay");
    // Pieces that make no sense must not be read past their end.
    for(size_t size:{0,1,19,20,27,39}){auto p=syn;p.resize(size);enter(p);}{auto p=syn;put16(p.data()+2,2000);enter(p);p=syn;p[0]=0x4f;enter(p);p=syn;p[0]=0x60;enter(p);p=syn;p[9]=1;enter(p);}
    require(tunnelTake().empty(),"broken, IPv6 and ping packets are dropped");
    flows.clear();aliases.clear();
}
static void vpnUdpChecks(){
    const uint32_t app=vpn::address,game=inet_addr("203.0.113.20");FakeSocks socks;Core_SetProxy(910,"127.0.0.1",socks.port,"","");Core_ReplacePolicyEx(nullptr,0,L"\0",910,1,1);
    Holder program;std::vector<uint8_t> got,p;uint32_t target=0;const std::vector<uint8_t> hello{'h','i'};
    for(uint32_t to:std::vector<uint32_t>{inet_addr("224.0.0.251"),inet_addr("239.255.255.250"),0xffffffffu,app|~vpn::prefixMask(vpn::adapterPrefix)})enter(tunnelPacket(17,app,program.port,to,5353,hello));
    require(flows.empty()&&tunnelTake().empty(),"discovery stays on the local network");
    enter(tunnelPacket(17,app,program.port,game,27015,hello));require(socks.receive(got,target,3000)&&got==hello&&target==game,"a program's datagram goes to the node");
    require(flows.size()==1&&flows.begin()->second->seen==program.pid&&!vpn::directPort(program.port),"its program is known by number only");
    socks.reply(game,27015,{'y','o'});require(tunnelWait(p,2000)&&p.size()==30&&addressed(p,game,27015,app,program.port)&&!memcmp(p.data()+28,"yo",2),"the answer comes from the server the program asked");
    socks.reply(game,27015,std::vector<uint8_t>(20000,7));require(tunnelWait(p,2000)&&p.size()==20028&&sumsRight(p),"a large answer stays in one piece");
    // A datagram larger than the adapter's packets.
    std::vector<uint8_t> large(1900);for(size_t i=0;i<large.size();i++)large[i]=(uint8_t)(i*31);const auto whole=tunnelPacket(17,app,program.port,game,27015,large);
    auto piece=[&](size_t from,size_t to,uint16_t id){std::vector<uint8_t> f(whole.begin(),whole.begin()+20);f.insert(f.end(),whole.begin()+20+from,whole.begin()+20+to);put16(f.data()+2,(uint16_t)f.size());put16(f.data()+4,id);put16(f.data()+6,(uint16_t)(from/8|(to<whole.size()-20?0x2000:0)));return f;};
    enter(piece(0,800,1));enter(piece(800,1600,1));enter(piece(1600,1908,1));require(socks.receive(got,target,3000)&&got==large,"a datagram in pieces reaches the node whole");
    const uint64_t dropped=vpn::metrics.fragments;enter(piece(0,800,2));enter(piece(1600,1908,2));enter(piece(800,1600,3));require(vpn::metrics.fragments==dropped+2&&!socks.receive(got,target,200),"one with a missing piece is dropped");
    enter(piece(0,800,4));enter(piece(0,800,5));enter(piece(800,1908,5));enter(piece(800,1908,4));require(socks.receive(got,target,3000)&&got==large&&socks.receive(got,target,3000)&&got==large,"two at the same time do not mix");
    const auto f=flows.begin()->second;Core_SetProxy(911,"127.0.0.1",socks.port,"","");Core_ReplacePolicyEx(nullptr,0,L"\0",911,1,1);require(!f->alive,"another node ends the datagram relay");
    enter(tunnelPacket(17,app,program.port,game,27015,hello));require(socks.receive(got,target,3000)&&got==hello&&flows.begin()->second->rule.proxy==911,"the next datagram opens one through the new node");
    // The program was closed: its relay ends when another one needs the node.
    const auto last=flows.begin()->second;program.end();closeGoneUdpSockets();require(!last->alive,"a closed program's datagram relay ends");
    require(waitFor([]{return workers.load()==0;},2000),"datagram workers end");flows.clear();
}
// Names go through the node; some lines carry no datagrams to port 53.
static void vpnNameChecks(){
    const uint32_t app=vpn::address,server=vpn::peer;FakeSocks socks;Core_SetProxy(910,"127.0.0.1",socks.port,"","");Core_ReplacePolicyEx(nullptr,0,L"\0",910,1,1);preferredDns=0;tcpDnsUntil=0;
    Holder program;std::vector<uint8_t> got,p;uint32_t target=0;std::vector<uint8_t> query{0x12,0x34,1,0,0,1,0,0,0,0,0,0,4,'g','a','m','e',7,'e','x','a','m','p','l','e',0,0,1,0,1};
    const uint64_t before=vpn::dnsOverTcpAnswers;const auto start=std::chrono::steady_clock::now();enter(tunnelPacket(17,app,program.port,server,53,query));
    require(socks.receive(got,target,3000)&&got==query&&target==inet_addr("1.1.1.1")&&socks.receive(got,target,3000)&&target==inet_addr("8.8.8.8"),"a name is asked through the node, then at the second resolver");
    require(tunnelWait(p,4000)&&addressed(p,server,53,app,program.port)&&!memcmp(p.data()+28,query.data(),2)&&vpn::dnsOverTcpAnswers==before+1&&socks.connects==1,"a line that loses these datagrams is asked over a connection");
    printf("vpn_names: first answer over a connection after %.0f ms\n",elapsedMs(start));require(waitFor([]{return workers.load()==0;},8000),"the worker of a name ends");flows.clear();
    query[1]=0x35;const auto again=std::chrono::steady_clock::now();enter(tunnelPacket(17,app,program.port,server,53,query));require(tunnelWait(p,2000)&&elapsedMs(again)<1000&&!memcmp(p.data()+28,query.data(),2)&&!socks.receive(got,target,100),"later names go there at once");
    const uint64_t until=tcpDnsUntil;query[1]=0x36;enter(tunnelPacket(17,app,program.port,server,53,query));require(tunnelWait(p,2000)&&tcpDnsUntil==until,"but not for ever: datagrams get another chance even if names are asked all the time");
    require(waitFor([]{return workers.load()==0;},8000),"the worker of a later name ends");tcpDnsUntil=GetTickCount64()-1;flows.clear();query[1]=0x37;enter(tunnelPacket(17,app,program.port,server,53,query));
    require(socks.receive(got,target,2000)&&got==query,"then the first question goes out as a datagram again");socks.reply(target,53,{0x12,0x37,0x81,0x80,0,1,0,0,0,0,0,0});require(tunnelWait(p,2000)&&!memcmp(p.data()+28,query.data(),2),"and its answer is used");
    require(waitFor([]{return workers.load()==0;},8000),"the worker of a later name ends");tcpDnsUntil=0;preferredDns=0;flows.clear();
}
// Remote-control programs leave directly; here this process itself, which is treated the same way.
static void vpnDirectChecks(){
    const uint32_t app=vpn::address;Core_SetProxy(910,"127.0.0.1",1,"","");Core_ReplacePolicyEx(nullptr,0,L"\0",910,2,1);uint16_t own=0,a=0,b=0;SOCKET mine=loopbackDatagram(own),one=loopbackDatagram(a),two=loopbackDatagram(b);
    {std::unique_lock lk(vpn::networkMutex);vpn::outsideRoutes={{0,0,0,1,1,0,1}};}vpn::directSource=app; // the loopback interface plays the outside
    char data[64];sockaddr_in from{},other{};int size=sizeof(from);enter(tunnelPacket(17,app,own,app,a,{'a'}));require(recvfrom(one,data,sizeof(data),0,(sockaddr*)&from,&size)==1&&data[0]=='a'&&ntohs(from.sin_port)!=own,"a remote-control program's datagram leaves although the node is out");
    size=sizeof(other);enter(tunnelPacket(17,app,own,app,b,{'b'}));require(recvfrom(two,data,sizeof(data),0,(sockaddr*)&other,&size)==1&&data[0]=='b'&&other.sin_port==from.sin_port&&flows.empty(),"both servers see the same outside port, or two computers would not find each other");
    std::vector<uint8_t> p;sendto(two,"yo",2,0,(sockaddr*)&other,sizeof(other));require(tunnelWait(p,2000)&&addressed(p,app,b,app,own)&&!memcmp(p.data()+28,"yo",2),"an answer from any server reaches the program");
    auto start=std::chrono::steady_clock::now();closesocket(mine);require(waitFor([]{return workers.load()==0;},5000)&&!vpn::directPort(own),"its outside port closes with the program");printf("vpn_direct: outside port closed %.0f ms after its program's socket\n",elapsedMs(start));
    mine=loopbackDatagram(own);enter(tunnelPacket(17,app,own,app,a,{'c'}));require(recvfrom(one,data,sizeof(data),0,nullptr,nullptr)==1,"a new socket gets a new outside port");
    start=std::chrono::steady_clock::now();vpn::closeDirectPorts();require(waitFor([]{return workers.load()==0;},900),"stopping does not wait for datagrams");printf("vpn_direct: closed in %.0f ms\n",elapsedMs(start));
    // The programs the user excluded, by name and by path. No process is opened for it.
    char self[MAX_PATH];GetModuleFileNameA(nullptr,self,MAX_PATH);const std::wstring path(self,self+strlen(self)),name=path.substr(path.rfind(L'\\')+1);Holder program;
    const auto direct=[&](const std::wstring& image,uint32_t bypass=1){auto list=image+L'\0';Core_ReplacePolicyEx2(nullptr,0,L"\0",910,2,1,bypass,list.c_str(),0,0,0);return vpn::remoteProgram(program.pid);};
    require(direct(name)&&direct(path)&&!direct(L"Another.exe")&&!direct(L"C:\\Another\\"+name)&&!direct(name,0),"an excluded program is recognised by its name or its path");
    require(vpn::programPath(program.pid)==sandboxFirewall::appIdPath(path)||_wcsicmp(vpn::programPath(program.pid).c_str(),sandboxFirewall::appIdPath(path).c_str())==0,"Windows names the image of a program");require(vpn::programPath(0).empty()&&!vpn::remoteProgram(0),"no program, no name");
    closesocket(mine);closesocket(one);closesocket(two);vpn::directSource=INADDR_ANY;Core_ReplacePolicyEx(nullptr,0,L"\0",910,2,1);
}
static void vpnNetworkChecks(){
    {std::unique_lock lk(vpn::networkMutex);vpn::outsideRoutes={{inet_addr("10.1.2.0"),vpn::prefixMask(24),0,7,300,24,7},{inet_addr("10.0.0.0"),vpn::prefixMask(8),0,8,10,8,8},{0,0,0,5,20,0,5},{0,0,0,6,30,0,6}};}
    require(vpn::outsideInterface(inet_addr("10.1.2.9"))==7&&vpn::outsideInterface(inet_addr("10.9.9.9"))==8&&vpn::outsideInterface(inet_addr("1.1.1.1"))==5,"the outside interface is the one Windows would use without the adapter");
    require(Core_VpnInterfaceFor(inet_addr("1.1.1.1"))==5&&Core_VpnInterfaceFor(inet_addr("127.0.0.1"))==0,"the service asks for its own connections");
    {std::unique_lock lk(vpn::networkMutex);vpn::outsideRoutes.clear();}SOCKET s=socket(AF_INET,SOCK_STREAM,IPPROTO_TCP);
    require(Core_VpnInterfaceFor(inet_addr("1.1.1.1"))==UINT32_MAX&&!vpn::bindOutside(s,inet_addr("1.1.1.1"))&&WSAGetLastError()==WSAENETUNREACH,"without a network nothing may slip into the own adapter");
    require(vpn::bindOutside(s,inet_addr("127.0.0.1")),"connections inside the computer stay free");closesocket(s);
    auto [here,there]=tcpPair();sockaddr_in end{};int length=sizeof(end);getsockname(here,(sockaddr*)&end,&length);require(connectionOnPort(ntohs(end.sin_port)),"a connection on a port is found");closesocket(here);closesocket(there);require(!connectionOnPort(1),"no connection on an unused port");
    require(vpn::prefixMask(0)==0&&vpn::prefixMask(30)==inet_addr("255.255.255.252")&&vpn::prefixMask(32)==0xffffffffu,"prefix masks");
    // Reading only: the computer's real networks.
    const uint64_t luid=vpn::adapterLuid;vpn::adapterLuid=0;vpn::readNetworks();const uint32_t candidate=vpn::chooseAddress();require(candidate&&(ntohl(candidate)&3)==1,"the adapter gets the first address of a small network");
    {std::shared_lock lk(vpn::networkMutex);require(std::is_sorted(vpn::outsideRoutes.begin(),vpn::outsideRoutes.end(),[](const auto& a,const auto& b){return a.length!=b.length?a.length>b.length:a.metric<b.metric;}),"networks are read, the narrowest first");}vpn::adapterLuid=luid;
}
// What a server sends last must reach a program that reads slowly.
static void vpnDrainChecks(){
    Core_SetProxy(910,"127.0.0.1",1,"","");Core_ReplacePolicyEx(nullptr,0,L"\0",910,1,1);auto [app,accepted]=tcpPair();auto f=std::make_shared<Flow>();f->tunnel=true;f->rule={0,910,0,0,2};f->key={vpn::address,inet_addr("203.0.113.20"),50020,443,6};
    std::vector<char> data(300000,'x');int room=1<<20;setsockopt(accepted,SOL_SOCKET,SO_SNDBUF,(char*)&room,sizeof(room));int narrow=8192;setsockopt(app,SOL_SOCKET,SO_RCVBUF,(char*)&narrow,sizeof(narrow));
    require(send_all(accepted,data.data(),(int)data.size())==(int)data.size(),"the relay writes the end of a download");shutdown(accepted,SD_SEND);shutdown(app,SD_SEND);
    std::atomic<bool> done{false};std::thread worker([&,accepted=accepted]{drainClient(*f,accepted);done=true;});Sleep(300);require(!done,"the relay waits while the program has not read everything");
    size_t got=0;char buffer[16384];for(int n;(n=recv(app,buffer,sizeof(buffer),0))>0;)got+=n;require(got==data.size(),"the program receives all of it");const auto start=std::chrono::steady_clock::now();worker.join();
    printf("vpn_drain: relay ends %.0f ms after the program read everything\n",elapsedMs(start));closesocket(app);closesocket(accepted);
    auto [idle,held]=tcpPair();std::thread waiting([&,held=held]{drainClient(*f,held);});Sleep(50);f->close(PolicyClosed);const auto ended=std::chrono::steady_clock::now();waiting.join();require(elapsedMs(ended)<500,"another node does not have to wait for it");closesocket(idle);closesocket(held);
}
static void vpnChecks(){
    reset();flows.clear();aliases.clear();vpn::address=inet_addr("127.0.0.1");vpn::peer=inet_addr("127.0.0.2");vpn::session=(void*)1;vpn::wtAllocateSendPacket=tunnelAllocate;vpn::wtSendPacket=tunnelSend;
    require(Core_VpnRunning()==0&&Core_VpnInterfaceFor(inet_addr("1.1.1.1"))==0,"without VPN mode Windows chooses");
    require(Core_VpnStart(L"C:\\no\\such\\wintun.dll")==0&&!vpn::running&&!active,"a missing library leaves nothing behind");
    vpnSumChecks();vpn::running=true;active=true;require(Core_Start(L"C:\\no\\WinDivert.dll")==0&&Core_VpnRunning()==1,"the driver never starts next to the adapter");
    vpnTcpChecks();vpnUdpChecks();vpnNameChecks();vpnDirectChecks();vpnNetworkChecks();vpnDrainChecks();
    active=false;vpn::running=false;vpn::session=nullptr;vpn::address=vpn::peer=0;{std::unique_lock lk(vpn::networkMutex);vpn::outsideRoutes.clear();vpn::outsideDns.clear();}flows.clear();aliases.clear();tunnelTake();reset();
}
