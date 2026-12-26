// WindowSocks routing engine. SOCKS handshakes are linked from the pinned MIT ProxyBridge sources.
// No WinDivert import library or driver is needed to build or run protocol/policy tests.
#include <winsock2.h>
#include <windows.h>
#include <ws2tcpip.h>
#include <iphlpapi.h>
#include <sddl.h>
#include <atomic>
#include <algorithm>
#include <array>
#include <deque>
#include <map>
#include <memory>
#include <mutex>
#include <shared_mutex>
#include <string>
#include <thread>
#include <vector>
#include <chrono>
#include <functional>
#include <tuple>
#include <set>
#include <span>
#include <condition_variable>
#include <cstdio>
extern "C" {
#include "pb_internal.h"
LogCallback g_log_callback = nullptr;
}
#define API extern "C" __declspec(dllexport)
#ifndef XA_VERSION
#define XA_VERSION "unversioned"
#endif

struct RouteRule { uint32_t pid, proxy; uint64_t created; uint32_t blocked, reserved; };
struct Traffic { uint64_t sent, received, dropped; };
enum Stage : uint32_t { Captured=1, Connected=2, ClientEof=3, UpstreamEof=4, Closed=5, PolicyClosed=6, SocketGone=7,
    IdleExpired=8, DialFailed=20, SocksFailed=21, SelectFailed=22, ClientReadFailed=23, UpstreamReadFailed=24,
    SendToProxyFailed=25, SendToClientFailed=26, UdpFailed=27, EngineStopped=28 };
// Relay tuning. Proxy dial and SOCKS negotiation stay bounded; an established relay has no
// send/receive timeout (a slow reader must not kill a healthy connection) and relies on TCP
// keepalive plus the socket-owner table to find dead peers. Buffers are left to Windows
// autotuning: a fixed SO_RCVBUF disables receive-window autotuning for that socket.
constexpr DWORD dialTimeoutMs=3000,handshakeTimeoutMs=5000;
// Windows sends ten keepalive probes: a silent line is given up after about two minutes (30 s + 10 x 10 s).
constexpr ULONG keepaliveIdleMs=30000,keepaliveIntervalMs=10000;
// Unacknowledged data gets the same two minutes. The Windows default gives up after about 20 s, which ended every game
// on a line that was away for half a minute although both ends were still there when it came back.
constexpr DWORD lineOutageSeconds=120;
// Some SOCKS servers end a UDP association after ~60 s without control traffic (ProxyBridge pb_socks5.c). The channel
// survives a line that is away for up to a minute, so the game keeps its association and its port at the exit.
constexpr ULONG controlKeepaliveIdleMs=10000,controlKeepaliveIntervalMs=5000;
// While the computer reconnects its network, Windows refuses datagrams for a moment; they are lost like on any bad line.
constexpr uint64_t udpUnreachableGraceMs=10000;
constexpr unsigned maxLiveFlows=2048,maxWorkers=512,udpQueueLimit=128;
// An answered DNS flow ends 2 s after its last packet (worker), 5 s at the latest (prune backstop).
constexpr uint64_t udpIdleMs=60000,dnsAnsweredLingerMs=2000,dnsAnsweredBackstopMs=5000,dnsUnansweredIdleMs=15000;
// Without a relay socket a captured TCP tuple is reaped after 30 minutes. With a live relay,
// keepalive on both legs detects dead peers, so idle time alone only ends it after 6 hours.
constexpr uint64_t tcpIdleMs=1800000,tcpRelayIdleMs=21600000;
// A failed refresh keeps the last good address for at most an hour after it was resolved.
constexpr uint64_t proxyAddressTtlMs=300000,proxyAddressRetryMs=10000,proxyAddressStaleMs=3600000;
constexpr uint32_t boundCacheMs=200;
// Every policy input that stillBound() reads bumps this generation, so a per-flow cached
// binding decision is discarded immediately by any rule/guard/proxy/identity change.
static std::atomic<uint32_t> policyGeneration{1};
static void bumpPolicy(){policyGeneration.fetch_add(1);}
struct FlowEvent {
    uint64_t sequence,flow,at,created,sent,received;
    uint32_t pid,proxy,src,dst,sp,dp,protocol,stage,error,reserved;
};
struct Flow;
static bool gatewayStillBound(const Flow& f);
static void stopGateway();
static void trace(const Flow& f,uint32_t stage,uint32_t error=0);
static std::atomic<uint64_t> nextFlow{0},nextEvent{0};
static std::mutex eventMutex;
static std::deque<FlowEvent> events;
struct Key {
    uint32_t src, dst; uint16_t sp, dp; uint8_t protocol;
    bool operator<(const Key& b) const { return std::tie(src,dst,sp,dp,protocol) < std::tie(b.src,b.dst,b.sp,b.dp,b.protocol); }
};
static bool gatewayDhcpResponse(const Key& key,uint32_t index);
// Activity can advance on another thread after the caller samples its clock.
// Such a timestamp is fresh, not an unsigned wraparound worth years of idle time.
static uint64_t elapsedSince(uint64_t now,uint64_t timestamp) { return now>=timestamp?now-timestamp:0; }
static std::atomic<unsigned> liveFlowCount{0};
static std::shared_mutex quarantineMutex;
// A closed relay's tuple, with the process identity that owned it, so a later owner of the
// same tuple (another process, or the service's own upstream socket) is never mistaken for it.
struct RetiredTuple { uint64_t expiry=0;uint32_t pid=0;uint64_t birth=0; };
static std::map<Key,RetiredTuple> retiredTuples;
static std::map<uint16_t,uint64_t> retiredAliases;
static std::atomic<size_t> retiredTupleCount{0};
static void quarantine(const Key& key,uint16_t alias,uint64_t at,uint32_t pid=0,uint64_t birth=0){
    if(!key.protocol)return;
    std::unique_lock lk(quarantineMutex);
    if(key.protocol==6){auto& tuple=retiredTuples[key];if(at+240000>=tuple.expiry){tuple.expiry=at+240000;tuple.pid=pid;tuple.birth=birth;}retiredTupleCount=retiredTuples.size();}
    if(alias){auto& expiry=retiredAliases[alias];expiry=(std::max)(expiry,at+240000);}
}
static bool retiredTuple(const Key& key,RetiredTuple& tuple){
    if(!retiredTupleCount.load())return false;
    std::shared_lock lk(quarantineMutex);auto it=retiredTuples.find(key);if(it==retiredTuples.end()||GetTickCount64()>it->second.expiry)return false;
    tuple=it->second;return true;
}
static void forgetTuple(const Key& key){
    if(!retiredTupleCount.load())return;
    std::unique_lock lk(quarantineMutex);retiredTuples.erase(key);retiredTupleCount=retiredTuples.size();
}
static bool aliasRetired(uint16_t alias){std::shared_lock lk(quarantineMutex);auto it=retiredAliases.find(alias);return it!=retiredAliases.end()&&GetTickCount64()<=it->second;}
struct Flow {
    Flow(){++liveFlowCount;}
    uint64_t id=++nextFlow,opened=GetTickCount64();
    Key key{}; RouteRule rule{}; uint16_t alias{}; uint64_t socketCreated{}; WINDIVERT_ADDRESS address{};
    uint16_t relay=0; // listener port this TCP flow was redirected to; kept if the listener is replaced
    uint32_t gatewayHost=0,gatewayInterface=0;
    // The process whose rule this flow follows: itself, or the bound parent a short-lived child inherits from.
    // Traffic is counted there, so a launcher's children never vanish from the binding's totals when they exit.
    uint32_t ownerPid=0;uint64_t ownerBirth=0;
    bool relayed=false; // opened by a launcher for a game: follows the owner's rule, not the launcher's
    bool tunnel=false;uint32_t seen=0,syn=0; // VPN mode: came from the adapter; who Windows named for its socket; its first segment
    std::atomic<SOCKET> client{INVALID_SOCKET}, upstream{INVALID_SOCKET}, datagram{INVALID_SOCKET};
    std::atomic<bool> alive{true}, connected{false}; std::atomic<uint64_t> last{0},closedAt{0};
    std::atomic<uint64_t> sent{0},received{0};
    std::atomic<uint64_t> heard{0}; // when the node last delivered something for this flow
    // Packed stillBound() cache: bit 63 result, bits 32-62 policy generation, bits 0-31 tick.
    std::atomic<uint64_t> boundCache{0};
    std::mutex queueMutex; std::deque<std::vector<uint8_t>> queue;
    // UDP doorbell. Created before the flow is published and closed only by the destructor,
    // so packet threads holding a reference can always signal it.
    HANDLE wake=nullptr;
    // Sockets belong to the flow's worker. Other threads only interrupt pending I/O; the worker
    // alone closes a handle, after removing it from its slot under this mutex. A recycled
    // handle value can therefore never be cancelled, read or written on behalf of a dead flow.
    std::mutex socketMutex;
    void close(uint32_t reason=Closed,uint32_t error=0) { if(alive.exchange(false)){closedAt=GetTickCount64();quarantine(key,alias,closedAt,rule.pid,rule.created);--liveFlowCount;trace(*this,reason,error);} connected=false; interrupt(); }
    void interrupt() {
        {std::lock_guard lk(socketMutex);for(auto* p:{&client,&upstream,&datagram}){SOCKET s=p->load();if(s!=INVALID_SOCKET)CancelIoEx((HANDLE)s,nullptr);}}
        if(wake)SetEvent(wake);
    }
    bool claim(std::atomic<SOCKET>& slot,SOCKET s){std::lock_guard lk(socketMutex);if(slot.load()!=INVALID_SOCKET)return false;slot=s;return true;}
    // Owner only. Returns false when the flow was closed meanwhile; the socket is still released later.
    bool adopt(std::atomic<SOCKET>& slot,SOCKET s){SOCKET old;{std::lock_guard lk(socketMutex);old=slot.exchange(s);}if(old!=INVALID_SOCKET&&old!=s)closesocket(old);return alive.load();}
    // Owner only. An abortive release sends RST, so the peer sees a failure instead of a clean EOF.
    void release(std::atomic<SOCKET>& slot,bool abortive=false){
        SOCKET s;{std::lock_guard lk(socketMutex);s=slot.exchange(INVALID_SOCKET);}if(s==INVALID_SOCKET)return;
        if(abortive){linger reset{1,0};setsockopt(s,SOL_SOCKET,SO_LINGER,(const char*)&reset,sizeof(reset));}
        closesocket(s);
    }
    void releaseSockets(bool abortive=false){release(client,abortive);release(upstream,abortive);release(datagram);}
    ~Flow() { close(); releaseSockets(); if(wake)CloseHandle(wake); }
};
static void trace(const Flow& f,uint32_t stage,uint32_t error) {
    if((stage==ClientEof||stage==UpstreamEof)&&!f.alive)return; // A local policy/socket close is not an upstream EOF.
    FILETIME now;GetSystemTimeAsFileTime(&now);uint64_t at=((uint64_t)now.dwHighDateTime<<32)|now.dwLowDateTime;
    std::lock_guard lk(eventMutex);
    events.push_back({++nextEvent,f.id,at,f.rule.created,f.sent.load(),f.received.load(),f.tunnel?f.seen:f.rule.pid,f.rule.proxy,
        f.key.src,f.key.dst,f.key.sp,f.key.dp,f.key.protocol,stage,error,f.ownerPid});
    while(events.size()>1024)events.pop_front();
}
static std::shared_mutex stateMutex;
static std::vector<RouteRule> rules;
static std::vector<std::wstring> guards;
// Injectable driver identity query for packet-path fixtures; production installs the adapter below.
static std::function<int(uint32_t,uint64_t,std::wstring&)> sandboxIdentityQuery;
static std::atomic<int> sandboxIdentityState{0};
// State: 0 disabled, 1 proxy, 2 quarantine. Replaced atomically with process rules.
static uint32_t globalProxy=0,globalState=0;
static bool globalBypassLan=true;
static bool globalBypassRemote=false;
static std::vector<std::wstring> remoteImages;
static uint64_t remoteGeneration=0,rdpCreated=0;
static uint32_t rdpPid=0,rdpPort=0;
static std::mutex remoteCacheMutex;
static std::map<std::pair<uint32_t,uint64_t>,std::pair<uint64_t,bool>> remoteCache;
static std::vector<uint8_t> ownerSid;
// Inherited identities remain attached after their parent exits, until unbinding or process exit.
static std::map<std::pair<uint32_t,uint64_t>,std::pair<uint32_t,uint64_t>> descendants;
// Unrelated browser/background traffic must not take a full process snapshot on every packet.
// New children have a new identity; every policy replacement invalidates these short negative results.
static std::map<std::pair<uint32_t,uint64_t>,uint64_t> unrelatedProcesses;
static std::map<std::pair<uint32_t,uint64_t>,bool> guardResults; // stateMutex
struct ProcessLifetime { HANDLE handle; uint64_t exited; };
static std::map<std::pair<uint32_t,uint64_t>,ProcessLifetime> processLifetimes;
// Job membership is inherited by Windows before a child's first packet, even through a short-lived helper.
// No kill-on-close, resource limits or UI restrictions are applied. Explicit breakaway remains allowed.
static std::map<std::pair<uint32_t,uint64_t>,HANDLE> processJobs;
static std::map<uint32_t, PROXY_CONFIG> profiles;
static std::map<std::pair<uint32_t,uint64_t>, Traffic> traffic;
static std::mutex flowMutex, sendMutex, lifecycleMutex, listenerPortMutex;
static std::map<Key,std::shared_ptr<Flow>> flows;
static std::map<uint16_t,std::shared_ptr<Flow>> aliases;
static std::map<uint16_t,uint64_t> retiredListenerPorts;
static std::atomic<bool> active{false};
static std::atomic<unsigned> workers{0};
static std::thread captureThread, acceptThread, pruneThread, retryThread;
static SOCKET listener=INVALID_SOCKET;
static std::atomic<uint16_t> listenPort{0}; // replaced (never in place) if the listener dies
static uint16_t nextAlias=20000;
static std::atomic<bool> stopping{false}; // Core_Stop is draining relays: no new flows
static bool relayPort(uint16_t port){if(port==listenPort)return true;std::lock_guard lk(listenerPortMutex);auto it=retiredListenerPorts.find(port);return it!=retiredListenerPorts.end()&&elapsedSince(GetTickCount64(),it->second)<=240000;}
static HANDLE divert=INVALID_HANDLE_VALUE;
static HMODULE driverLibrary=nullptr;
static decltype(&WinDivertOpen) wdOpen;
static decltype(&WinDivertRecv) wdRecv;
static decltype(&WinDivertRecvEx) wdRecvEx;
static decltype(&WinDivertSend) wdSend;
static decltype(&WinDivertSendEx) wdSendEx;
static decltype(&WinDivertHelperParsePacket) wdParsePacket;
static decltype(&WinDivertClose) wdClose;
static decltype(&WinDivertHelperCalcChecksums) wdChecksums;
static decltype(&WinDivertShutdown) wdShutdown;
static std::atomic<uint32_t> lastError{0};
static std::atomic<bool> captureFailed{false};
#include "VpnNetwork.h"
#include "PersistentFirewall.h"
static void markCaptureFailed(){captureFailed=true;DWORD error=sandboxFirewall::withdraw();if(error)lastError=error;}
struct PacketMetrics {
    std::atomic<uint64_t> packets{0},bytes{0},impostor{0},loopback{0},icmp{0},batches{0},ownerQueries{0},ownerUs{0},ownerMaxUs{0},
        classifyUs{0},classifyMaxUs{0},sendUs{0},sendMaxUs{0},ageUs{0},ageMaxUs{0},ageSamples{0},unknown{0},overflow{0},parseErrors{0},
        routeUs{0},routeWaitUs{0},guardUs{0},guardWaitUs{0},ancestryWalks{0},ancestryUs{0},imageUs{0},parentQueries{0},parentErrors{0},
        sendFailures{0},sendHostUnreachable{0},expiredImpostors{0},lastSendError{0},
        tcpQueueSamples{0},tcpQueueUs{0},tcpQueueMaxUs{0},tcpWouldBlock{0},tcpStallTimeouts{0},
        // Relay health: cap hits fail new TCP connections with RST instead of a silent drop.
        flowCapHits{0},acceptErrors{0},lastAcceptError{0},spawnFailures{0},dialRetries{0},udpReassociations{0},
        dnsFallbacks{0},resets{0},proxyResolveFailures{0};
};
static PacketMetrics packetMetrics;
static std::wstring telemetryPath,telemetryDirectory;
static unsigned telemetryPart=0;
static uint64_t qpcUs() { LARGE_INTEGER now,frequency;QueryPerformanceCounter(&now);QueryPerformanceFrequency(&frequency);return (uint64_t)(now.QuadPart/frequency.QuadPart)*1000000+(uint64_t)(now.QuadPart%frequency.QuadPart)*1000000/frequency.QuadPart; }
static void peak(std::atomic<uint64_t>& maximum,uint64_t value){auto old=maximum.load(std::memory_order_relaxed);while(old<value&&!maximum.compare_exchange_weak(old,value,std::memory_order_relaxed)){} }
struct MetricTimer { std::atomic<uint64_t>& total;uint64_t start=qpcUs();~MetricTimer(){total+=qpcUs()-start;} };
static void rotateTelemetry(){
    SYSTEMTIME now;GetSystemTime(&now);wchar_t file[160];swprintf_s(file,L"\\packet-%04u%02u%02u-%02u%02u%02u%03u-%lu-%u.jsonl",now.wYear,now.wMonth,now.wDay,now.wHour,now.wMinute,now.wSecond,now.wMilliseconds,GetCurrentProcessId(),++telemetryPart);
    telemetryPath=telemetryDirectory+file;
    // Retain at most sixteen 8-MiB segments, including the new one. Only our
    // generated packet logs are eligible; no user documents or flow logs.
    std::vector<std::pair<uint64_t,std::wstring>> files;WIN32_FIND_DATAW entry{};
    HANDLE search=FindFirstFileW((telemetryDirectory+L"\\packet-*.jsonl").c_str(),&entry);
    if(search!=INVALID_HANDLE_VALUE){do{if(!(entry.dwFileAttributes&(FILE_ATTRIBUTE_DIRECTORY|FILE_ATTRIBUTE_REPARSE_POINT)))files.emplace_back(((uint64_t)entry.ftLastWriteTime.dwHighDateTime<<32)|entry.ftLastWriteTime.dwLowDateTime,entry.cFileName);}while(FindNextFileW(search,&entry));FindClose(search);}
    std::sort(files.begin(),files.end());for(size_t i=0;i+15<files.size();i++)DeleteFileW((telemetryDirectory+L"\\"+files[i].second).c_str());
}
static void startTelemetry(){
    wchar_t image[32768]{};DWORD count=GetModuleFileNameW(nullptr,image,32768);if(!count||count>=32768)return;
    const wchar_t* name=wcsrchr(image,L'\\');if(!name||_wcsicmp(name+1,L"WindowSocks.Service.exe"))return;
    wchar_t root[32768];DWORD length=GetEnvironmentVariableW(L"ProgramData",root,32768);if(!length||length>=32768)return;
    telemetryDirectory=std::wstring(root)+L"\\WindowSocks\\diagnostics";CreateDirectoryW(telemetryDirectory.c_str(),nullptr);rotateTelemetry();
}
static void saveTelemetry(){
    if(telemetryPath.empty())return;
    WIN32_FILE_ATTRIBUTE_DATA info{};if(GetFileAttributesExW(telemetryPath.c_str(),GetFileExInfoStandard,&info)&&((uint64_t)info.nFileSizeHigh<<32|info.nFileSizeLow)>8*1024*1024)rotateTelemetry();
    FILE* file=nullptr;if(_wfopen_s(&file,telemetryPath.c_str(),L"a")||!file)return;
    SYSTEMTIME now;GetSystemTime(&now);
    auto& m=packetMetrics;
    fprintf(file,"{\"utc\":\"%04u-%02u-%02uT%02u:%02u:%02u.%03uZ\",\"native\":\"" XA_VERSION "\",\"pid\":%lu,\"packets\":%llu,\"bytes\":%llu,\"batches\":%llu,\"impostor\":%llu,\"loopback\":%llu,\"icmp\":%llu,\"ownerQueries\":%llu,\"ownerUs\":%llu,\"ownerMaxUs\":%llu,\"classifyUs\":%llu,\"classifyMaxUs\":%llu,\"sendUs\":%llu,\"sendMaxUs\":%llu,\"ageUs\":%llu,\"ageMaxUs\":%llu,\"ageSamples\":%llu,\"unknown\":%llu,\"overflow\":%llu,\"parseErrors\":%llu}\n",
        now.wYear,now.wMonth,now.wDay,now.wHour,now.wMinute,now.wSecond,now.wMilliseconds,GetCurrentProcessId(),m.packets.load(),m.bytes.load(),m.batches.load(),m.impostor.load(),m.loopback.load(),m.icmp.load(),m.ownerQueries.load(),m.ownerUs.load(),m.ownerMaxUs.load(),m.classifyUs.load(),m.classifyMaxUs.load(),m.sendUs.load(),m.sendMaxUs.load(),m.ageUs.load(),m.ageMaxUs.load(),m.ageSamples.load(),m.unknown.load(),m.overflow.load(),m.parseErrors.load());
    fprintf(file,"{\"utc\":\"%04u-%02u-%02uT%02u:%02u:%02u.%03uZ\",\"detail\":true,\"routeUs\":%llu,\"routeWaitUs\":%llu,\"guardUs\":%llu,\"guardWaitUs\":%llu,\"ancestryWalks\":%llu,\"ancestryUs\":%llu,\"imageUs\":%llu,\"parentQueries\":%llu,\"parentErrors\":%llu,\"sendFailures\":%llu,\"sendHostUnreachable\":%llu,\"expiredImpostors\":%llu,\"lastSendError\":%llu}\n",
        now.wYear,now.wMonth,now.wDay,now.wHour,now.wMinute,now.wSecond,now.wMilliseconds,m.routeUs.load(),m.routeWaitUs.load(),m.guardUs.load(),m.guardWaitUs.load(),m.ancestryWalks.load(),m.ancestryUs.load(),m.imageUs.load(),m.parentQueries.load(),m.parentErrors.load(),m.sendFailures.load(),m.sendHostUnreachable.load(),m.expiredImpostors.load(),m.lastSendError.load());
    fprintf(file,"{\"utc\":\"%04u-%02u-%02uT%02u:%02u:%02u.%03uZ\",\"relay\":true,\"tcpQueueSamples\":%llu,\"tcpQueueUs\":%llu,\"tcpQueueMaxUs\":%llu,\"tcpWouldBlock\":%llu,\"tcpStallTimeouts\":%llu,\"liveFlows\":%u,\"workers\":%u,\"flowCapHits\":%llu,\"acceptErrors\":%llu,\"lastAcceptError\":%llu,\"spawnFailures\":%llu,\"dialRetries\":%llu,\"udpReassociations\":%llu,\"dnsFallbacks\":%llu,\"resets\":%llu,\"proxyResolveFailures\":%llu}\n",
        now.wYear,now.wMonth,now.wDay,now.wHour,now.wMinute,now.wSecond,now.wMilliseconds,m.tcpQueueSamples.load(),m.tcpQueueUs.load(),m.tcpQueueMaxUs.load(),m.tcpWouldBlock.load(),m.tcpStallTimeouts.load(),
        liveFlowCount.load(),workers.load(),m.flowCapHits.load(),m.acceptErrors.load(),m.lastAcceptError.load(),m.spawnFailures.load(),m.dialRetries.load(),m.udpReassociations.load(),m.dnsFallbacks.load(),m.resets.load(),m.proxyResolveFailures.load());
    fclose(file);
}
static void lifecycleEvent(const char* phase){
    if(telemetryDirectory.empty())return;FILE* file=nullptr;auto path=telemetryDirectory+L"\\core-lifecycle.log";
    WIN32_FILE_ATTRIBUTE_DATA info{};if(GetFileAttributesExW(path.c_str(),GetFileExInfoStandard,&info)&&info.nFileSizeLow>1024*1024)MoveFileExW(path.c_str(),(path+L".previous").c_str(),MOVEFILE_REPLACE_EXISTING);
    if(_wfopen_s(&file,path.c_str(),L"a")||!file)return;SYSTEMTIME now;GetSystemTime(&now);
    fprintf(file,"%04u-%02u-%02uT%02u:%02u:%02uZ pid=%lu phase=%s error=%u\n",now.wYear,now.wMonth,now.wDay,now.wHour,now.wMinute,now.wSecond,GetCurrentProcessId(),phase,lastError.load());fclose(file);
}
// Lifecycle line for a repeating condition, at most once a minute per condition.
static void rareEvent(std::atomic<uint64_t>& previous,const char* phase){
    uint64_t now=GetTickCount64(),last=previous.load();
    if((last&&now-last<60000)||!previous.compare_exchange_strong(last,now))return;
    lifecycleEvent(phase);
}

static uint16_t be16(const uint8_t* p) { return (uint16_t)((p[0]<<8)|p[1]); }
static void put16(uint8_t* p,uint16_t x) { p[0]=(uint8_t)(x>>8);p[1]=(uint8_t)x; }
static uint32_t word(const uint8_t* p) { uint32_t x;memcpy(&x,p,4);return x; }
struct ProcessHandles { // Keeps the actual process object of programs that send traffic, not a timed PID result.
    struct Item { HANDLE process;uint64_t used; };
    std::mutex mutex;std::map<uint32_t,Item> items;uint64_t swept=0;
    ~ProcessHandles(){for(auto& [id,item]:items)CloseHandle(item.process);}
};
static ProcessHandles processHandles;
static uint64_t runningSince(HANDLE process) { // 0 once the process has ended.
    FILETIME c,e,k,u;if(!GetProcessTimes(process,&c,&e,&k,&u)||e.dwHighDateTime||e.dwLowDateTime)return 0;
    return ((uint64_t)c.dwHighDateTime<<32)|c.dwLowDateTime;
}
// Checking the exit time on every use prevents PID reuse while avoiding OpenProcess/CloseHandle per packet.
static uint64_t created(uint32_t pid) {
    if(!pid||pid==UINT32_MAX)return 0;
    std::lock_guard lk(processHandles.mutex);auto& items=processHandles.items;uint64_t now=GetTickCount64();
    if(auto it=items.find(pid);it!=items.end()) {
        if(uint64_t birth=runningSince(it->second.process)){it->second.used=now;return birth;}
        CloseHandle(it->second.process);items.erase(it);
    }
    HANDLE p=OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION,FALSE,pid);if(!p)return 0;
    uint64_t birth=runningSince(p);if(!birth){CloseHandle(p);return 0;}
    if(items.size()>=4096){auto first=items.begin();CloseHandle(first->second.process);items.erase(first);}
    items[pid]={p,now};
    return birth;
}
// For lists and regular checks: looks without holding on. A handle that is kept keeps an ended program in Windows' list,
// and keeps the copy Windows makes of a crashed game (it has no thread, so it never ends by itself) for good.
static uint64_t birthOf(uint32_t pid) {
    HANDLE p=pid&&pid!=UINT32_MAX?OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION,FALSE,pid):nullptr;if(!p)return 0;
    uint64_t birth=runningSince(p);CloseHandle(p);return birth;
}
static void releaseUnusedProcesses() {
    std::lock_guard lk(processHandles.mutex);uint64_t now=GetTickCount64();if(now-processHandles.swept<5000)return;processHandles.swept=now;
    for(auto it=processHandles.items.begin();it!=processHandles.items.end();)
        if(now-it->second.used>30000||!runningSince(it->second.process)){CloseHandle(it->second.process);it=processHandles.items.erase(it);}else ++it;
}
static void updateProcessJobs() { // stateMutex is held exclusively.
    for(const auto& r:rules)if(r.reserved&4){auto it=processJobs.find({r.pid,r.created});if(it!=processJobs.end()){CloseHandle(it->second);processJobs.erase(it);}}
    for(const auto& r:rules)if((r.reserved&1)&&!(r.reserved&4)&&processJobs.find({r.pid,r.created})==processJobs.end()) {
        HANDLE process=OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION|PROCESS_SET_QUOTA|PROCESS_TERMINATE,FALSE,r.pid);
        if(!process)continue;
        FILETIME c,e,k,u;bool valid=GetProcessTimes(process,&c,&e,&k,&u)&&!e.dwHighDateTime&&!e.dwLowDateTime&&(((uint64_t)c.dwHighDateTime<<32)|c.dwLowDateTime)==r.created;
        bool covered=false;
        if(valid)for(const auto& [root,job]:processJobs) {
            bool followed=std::any_of(rules.begin(),rules.end(),[&](const auto& parent){return parent.pid==root.first&&parent.created==root.second&&(parent.reserved&1)&&!(parent.reserved&4);});
            BOOL member=FALSE;if(followed&&IsProcessInJob(process,job,&member)&&member){covered=true;break;}
        }
        if(valid&&!covered) {
            HANDLE job=CreateJobObjectW(nullptr,nullptr);JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits{};
            limits.BasicLimitInformation.LimitFlags=JOB_OBJECT_LIMIT_BREAKAWAY_OK;
            if(job&&SetInformationJobObject(job,JobObjectExtendedLimitInformation,&limits,sizeof(limits))&&AssignProcessToJobObject(job,process))processJobs[{r.pid,r.created}]=job;
            else if(job)CloseHandle(job);
        }
        CloseHandle(process);
    }
    for(auto it=processJobs.begin();it!=processJobs.end();) {
        JOBOBJECT_BASIC_ACCOUNTING_INFORMATION accounting{};
        if(QueryInformationJobObject(it->second,JobObjectBasicAccountingInformation,&accounting,sizeof(accounting),nullptr)&&accounting.ActiveProcesses==0){CloseHandle(it->second);it=processJobs.erase(it);}
        else ++it;
    }
}
static std::vector<std::pair<uint32_t,uint64_t>> jobMembers(uint32_t pid,uint64_t birth) { // stateMutex is held.
    std::vector<std::pair<uint32_t,uint64_t>> result;auto it=processJobs.find({pid,birth});if(it==processJobs.end())return result;
    std::vector<uint8_t> data(sizeof(JOBOBJECT_BASIC_PROCESS_ID_LIST)+sizeof(ULONG_PTR)*1024);
    if(!QueryInformationJobObject(it->second,JobObjectBasicProcessIdList,data.data(),(DWORD)data.size(),nullptr))return result;
    auto* list=reinterpret_cast<JOBOBJECT_BASIC_PROCESS_ID_LIST*>(data.data());
    for(DWORD i=0;i<list->NumberOfProcessIdsInList;i++){uint32_t child=(uint32_t)list->ProcessIdList[i];uint64_t childBirth=birthOf(child);if(child!=pid&&childBirth)result.emplace_back(child,childBirth);}
    return result;
}
static bool guarded(uint32_t pid) {
    MetricTimer timer{packetMetrics.guardUs};uint64_t waiting=qpcUs();
    std::unique_lock lk(stateMutex);packetMetrics.guardWaitUs+=qpcUs()-waiting;if(guards.empty())return false;
    uint64_t birth=created(pid);if(!birth)return false;
    auto key=std::make_pair(pid,birth);auto cached=guardResults.find(key);
    if(cached!=guardResults.end())return cached->second;
    if(guardResults.size()>=4096)guardResults.clear();
    auto result=[&](bool value){guardResults[key]=value;return value;};
    HANDLE p=OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION,FALSE,pid);if(!p)return false;
    wchar_t path[32768]; DWORD n=32768;uint64_t querying=qpcUs();bool ok=QueryFullProcessImageNameW(p,0,path,&n)!=0;packetMetrics.imageUs+=qpcUs()-querying;
    if(!ok){CloseHandle(p);return false;}
    // Sandboxie restricts token inspection. Exact managed directories must remain fail-closed even before membership discovery.
    for(const auto& g:guards) if(g.rfind(L"@dir:",0)==0) {
        const auto prefix=g.substr(5);
        if(!prefix.empty()&&prefix.back()==L'\\'&&_wcsnicmp(path,prefix.c_str(),prefix.size())==0){CloseHandle(p);return result(true);}
    }
    if(!ownerSid.empty()) {
        HANDLE token=nullptr; bool owned=false;
        if(OpenProcessToken(p,TOKEN_QUERY,&token)){DWORD bytes=0;GetTokenInformation(token,TokenUser,nullptr,0,&bytes);std::vector<uint8_t> info(bytes);if(bytes&&GetTokenInformation(token,TokenUser,info.data(),bytes,&bytes))owned=EqualSid(((TOKEN_USER*)info.data())->User.Sid,ownerSid.data())!=0;CloseHandle(token);}
        if(!owned){CloseHandle(p);return result(false);}
    }
    CloseHandle(p);
    const wchar_t* name=wcsrchr(path,L'\\');name=name?name+1:path;
    for(const auto& g:guards) {
        if(g.rfind(L"@dir:",0)==0) {
            const auto prefix=g.substr(5);
            if(!prefix.empty()&&prefix.back()==L'\\'&&_wcsnicmp(path,prefix.c_str(),prefix.size())==0)return result(true);
        } else if(_wcsicmp(wcspbrk(g.c_str(),L"\\/")?path:name,g.c_str())==0) return result(true);
    }
    return result(false);
}
// Layout documented by Microsoft for NtQueryInformationProcess(ProcessBasicInformation).
// Query one pinned process object. A whole-system Toolhelp snapshot on the packet
// thread takes hundreds of milliseconds on busy hosts and starves every application.
struct NativeProcessBasicInfo { LONG exitStatus;void* peb;ULONG_PTR affinity;LONG priority;ULONG_PTR pid,parent; };
using QueryProcessInfo=LONG(NTAPI*)(HANDLE,ULONG,void*,ULONG,ULONG*);
static QueryProcessInfo queryProcessInfo(){static auto fn=(QueryProcessInfo)GetProcAddress(GetModuleHandleW(L"ntdll.dll"),"NtQueryInformationProcess");return fn;}
static uint32_t parentOf(uint32_t pid,uint64_t birth) {
    ++packetMetrics.parentQueries;HANDLE process=OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION,FALSE,pid);
    if(!process){++packetMetrics.parentErrors;return 0;}
    FILETIME c,e,k,u;NativeProcessBasicInfo info{};ULONG length=0;auto query=queryProcessInfo();
    bool valid=GetProcessTimes(process,&c,&e,&k,&u)&&!e.dwLowDateTime&&!e.dwHighDateTime&&(((uint64_t)c.dwHighDateTime<<32)|c.dwLowDateTime)==birth;
    bool ok=valid&&query&&query(process,0,&info,sizeof(info),&length)>=0&&length==sizeof(info)&&info.pid==pid&&info.parent<=UINT32_MAX;
    CloseHandle(process);if(!ok){++packetMetrics.parentErrors;return 0;}return (uint32_t)info.parent;
}
static thread_local std::pair<uint32_t,uint64_t> routeOwner{0,0};
static int route(uint32_t pid,uint64_t birth,bool ipv6,RouteRule& found) {
    routeOwner={pid,birth};
    if(pid==GetCurrentProcessId())return 0;
    MetricTimer timer{packetMetrics.routeUs};uint64_t waiting=qpcUs();std::unique_lock lk(stateMutex);packetMetrics.routeWaitUs+=qpcUs()-waiting;
    auto action=[&](const RouteRule& r){routeOwner={r.pid,r.created};found=r;found.pid=pid;found.created=birth;if((r.reserved&8)&&sandboxIdentityState<0)return 2;return r.blocked==3?4:r.blocked==2?3:r.blocked||ipv6||profiles.find(r.proxy)==profiles.end()?2:1;};
    for(const auto& r:rules) if(r.pid==pid && r.created==birth && birth) {
        return action(r);
    }
    if(!birth)return pid!=4&&std::any_of(rules.begin(),rules.end(),[&](const auto& r){return r.pid==pid&&r.blocked!=2&&r.blocked!=3;})?2:0;
    if(std::none_of(rules.begin(),rules.end(),[](const auto&r){return (r.reserved&1)!=0;}))return 0;
    // A job proves membership of the currently opened process, not of a stale PID+birth supplied by a caller.
    // Validate before consulting either captured descendants or Windows job membership.
    if(created(pid)!=birth)return 0;
    auto unrelated=unrelatedProcesses.find({pid,birth});
    if(unrelated!=unrelatedProcesses.end()&&GetTickCount64()-unrelated->second<1000)return 0;
    if(!ownerSid.empty()) {
        HANDLE p=OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION,FALSE,pid),token=nullptr;bool owned=false;
        if(p&&OpenProcessToken(p,TOKEN_QUERY,&token)){DWORD bytes=0;GetTokenInformation(token,TokenUser,nullptr,0,&bytes);std::vector<uint8_t> info(bytes);
            if(bytes&&GetTokenInformation(token,TokenUser,info.data(),bytes,&bytes))owned=EqualSid(((TOKEN_USER*)info.data())->User.Sid,ownerSid.data())!=0;CloseHandle(token);}
        if(p)CloseHandle(p);if(!owned)return 0;
    }
    auto inherited=descendants.find({pid,birth});
    if(inherited!=descendants.end())for(const auto& r:rules)if(r.pid==inherited->second.first&&r.created==inherited->second.second&&(r.reserved&1))return action(r);
    HANDLE process=OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION,FALSE,pid);
    const RouteRule* jobRule=nullptr;bool conflict=false;
    if(process){for(const auto& r:rules)if((r.reserved&1)&&!(r.reserved&4)) {
        auto job=processJobs.find({r.pid,r.created});BOOL member=FALSE;
        if(job!=processJobs.end()&&IsProcessInJob(process,job->second,&member)&&member){
            if(jobRule&&(jobRule->proxy!=r.proxy||jobRule->blocked!=r.blocked))conflict=true;
            else jobRule=&r;
        }
    }CloseHandle(process);}
    if(conflict)return 2;
    if(jobRule){if(descendants.size()<4096)descendants[{pid,birth}]={jobRule->pid,jobRule->created};return action(*jobRule);}
    ++packetMetrics.ancestryWalks;MetricTimer ancestryTimer{packetMetrics.ancestryUs};
    uint32_t child=pid;uint64_t childBirth=birth;
    for(int depth=0;depth<32;depth++) {
        uint32_t parent=parentOf(child,childBirth);if(!parent||parent==child)break;
        child=parent;uint64_t parentBirth=created(child);
        if(!parentBirth||parentBirth>childBirth) {
            parentBirth=0;
            for(auto& [identity,lifetime]:processLifetimes)if(identity.first==child&&identity.second<=childBirth) {
                if(lifetime.handle){FILETIME c,e,k,u;if(GetProcessTimes(lifetime.handle,&c,&e,&k,&u))lifetime.exited=((uint64_t)e.dwHighDateTime<<32)|e.dwLowDateTime;
                    if(lifetime.exited){CloseHandle(lifetime.handle);lifetime.handle=nullptr;}}
                if(lifetime.exited&&childBirth<=lifetime.exited)parentBirth=(std::max)(parentBirth,identity.second);
            }
        }
        if(!parentBirth||parentBirth>childBirth)break;childBirth=parentBirth;
        for(const auto& r:rules)if(r.pid==child&&r.created==parentBirth&&(r.reserved&1)){
            if(descendants.size()<4096)descendants[{pid,birth}]={r.pid,r.created};
            return action(r);
        }
    }
    if(unrelatedProcesses.size()>=4096)unrelatedProcesses.clear();
    unrelatedProcesses[{pid,birth}]=GetTickCount64();
    return 0;
}
static void count(uint32_t pid,uint64_t sent,uint64_t received,uint64_t dropped,uint64_t birth=0) {
    if(!birth)birth=created(pid);if(!birth)return;
    std::unique_lock lk(stateMutex); auto& t=traffic[{pid,birth}];t.sent+=sent;t.received+=received;t.dropped+=dropped;
}
static bool remoteControlProcess(uint32_t pid,uint64_t birth) {
    if(!pid||pid==UINT32_MAX||!birth)return false;
    std::vector<std::wstring> images;uint64_t generation;
    {std::shared_lock lk(stateMutex);if(!globalState||!globalBypassRemote||remoteImages.empty())return false;generation=remoteGeneration;}
    const auto key=std::make_pair(pid,birth);
    {std::lock_guard lk(remoteCacheMutex);auto it=remoteCache.find(key);if(it!=remoteCache.end()&&it->second.first==generation)return it->second.second;}
    {std::shared_lock lk(stateMutex);images=remoteImages;generation=remoteGeneration;}
    bool match=false,identified=false;HANDLE process=OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION,FALSE,pid);
    if(process) {
        FILETIME c,e,k,u;wchar_t path[32768];DWORD length=32768;
        if(GetProcessTimes(process,&c,&e,&k,&u)&&(((uint64_t)c.dwHighDateTime<<32)|c.dwLowDateTime)==birth&&QueryFullProcessImageNameW(process,0,path,&length)) {
            identified=true;
            const wchar_t* name=wcsrchr(path,L'\\');name=name?name+1:path;
            for(const auto& image:images)if(_wcsicmp(wcspbrk(image.c_str(),L"\\/")?path:name,image.c_str())==0){match=true;break;}
        }
        CloseHandle(process);
    }
    {std::shared_lock lk(stateMutex);if(!globalState||!globalBypassRemote||remoteGeneration!=generation)return false;}
    // A transient lookup failure does not prove that this process is unrelated.
    if(identified){std::lock_guard lk(remoteCacheMutex);if(remoteCache.size()>=4096)remoteCache.clear();remoteCache[key]={generation,match};}
    return match;
}
static bool remoteRdpListener(uint32_t pid,uint64_t birth,uint16_t localPort) {
    std::shared_lock lk(stateMutex);
    // Restrict svchost/System exceptions to the configured RDP listener, not all service traffic.
    return globalState&&globalBypassRemote&&rdpPid&&rdpPort&&localPort==rdpPort&&
        ((pid==rdpPid&&birth&&birth==rdpCreated)||pid==4);
}
#include "SandboxIdentity.h"
static int policyAction(uint32_t pid,uint64_t birth,bool ipv6,RouteRule& rule,uint16_t localPort=0) {
    if(pid==GetCurrentProcessId())return 0; // Relay, health checks and SOCKS bootstrap must never recurse.
    int action=route(pid,birth,ipv6,rule);
    if(action&&action!=4)return action;
    // 4: an explicit rule that follows the global proxy (a bound sandbox without its own node). Its members are
    // already verified; only processes without a rule wait for sandbox identity.
    if(action!=4&&pendingSandbox(pid,birth))return 2;
    if(action!=4&&guarded(pid))return 2; // Exemption skips only the startup guard, never the global fallback.
    if(remoteRdpListener(pid,birth,localPort)||remoteControlProcess(pid,birth)){rule={pid,0,birth,2,0};return 3;}
    std::shared_lock lk(stateMutex);
    if(!globalState)return 0;
    rule={pid,globalProxy,birth,globalState==2?1u:0u,2};
    return !pid||pid==UINT32_MAX||!birth||ipv6||globalState==2||profiles.find(globalProxy)==profiles.end()?2:1;
}
static bool lan4(uint32_t address) {
    uint32_t ip=ntohl(address);
    return (ip&0xff000000)==0x0a000000||(ip&0xfff00000)==0xac100000||(ip&0xffff0000)==0xc0a80000||
        (ip&0xffff0000)==0xa9fe0000||(ip&0xf0000000)==0xe0000000||ip==0xffffffff;
}
static bool globalLanBypass(const uint8_t* packet,size_t length) {
    bool enabled;{std::shared_lock lk(stateMutex);enabled=globalState!=0&&globalBypassLan;}
    if(!enabled||!packet||length<20)return false;
    size_t offset;uint8_t protocol;
    if((packet[0]>>4)==4){offset=(packet[0]&15)*4;protocol=packet[9];if(offset<20||!lan4(word(packet+16)))return false;}
    else return false; // Global forwarding and LAN bypass are IPv4-only; ::1 control uses localCommunication.
    // DNS always follows SOCKS, including DNS addressed to the LAN gateway. DHCP/discovery stays local.
    return (protocol==6||protocol==17)&&offset+8<=length&&be16(packet+offset+2)!=53;
}
// Remote-control domains (RDxaomao, ToDesk, AnyDesk, ...) resolve directly under the global proxy, so a
// node outage never stops a remote tool from finding its servers and reconnecting. The tools' own traffic
// already goes direct; every other name keeps following SOCKS.
static std::vector<std::string> directDnsDomains;
static bool directDnsQuery(const uint8_t* packet,size_t length) {
    if(!packet||length<20||(packet[0]>>4)!=4||packet[9]!=17)return false;
    const size_t offset=(packet[0]&15)*4;
    if(offset<20||offset+8+12+1>length||be16(packet+offset+2)!=53)return false;
    const uint8_t* dns=packet+offset+8;const size_t size=length-offset-8;
    if((dns[2]&0x80)||be16(dns+4)!=1)return false; // a query with exactly one question
    std::string name;size_t at=12;bool terminated=false;
    while(at<size){
        const uint8_t n=dns[at++];
        if(n==0){terminated=true;break;}
        if(n>63||at+n>size||name.size()+n+1>253)return false;
        if(!name.empty())name+='.';
        for(size_t i=0;i<n;i++){char c=(char)dns[at+i];name+=(c>='A'&&c<='Z')?(char)(c+32):c;}
        at+=n;
    }
    if(!terminated||name.empty())return false;
    std::shared_lock lk(stateMutex);
    for(const auto& d:directDnsDomains)
        if(name==d||(name.size()>d.size()&&name[name.size()-d.size()-1]=='.'&&name.compare(name.size()-d.size(),d.size(),d)==0))return true;
    return false;
}
// Zero-separated list ending in an empty entry. Lowercase letters, digits, '-' and '.' only.
API int Core_SetDirectDnsDomains(const wchar_t* domains) {
    std::vector<std::string> next;
    if(domains)for(auto d=domains;*d;d+=wcslen(d)+1){
        std::string name;for(auto c=d;*c;c++){wchar_t w=*c;if(w>='A'&&w<='Z')w+=32;
            if(!((w>='a'&&w<='z')||(w>='0'&&w<='9')||w=='-'||w=='.')||name.size()>=253)return 0;name+=(char)w;}
        if(name.empty()||name.front()=='.'||name.back()=='.'||name.find('.')==std::string::npos||next.size()>=128)return 0;
        next.push_back(name);
    }
    std::unique_lock lk(stateMutex);directDnsDomains=std::move(next);return 1;
}
API int Core_DirectDnsForTest(const uint8_t* packet,uint32_t length){return directDnsQuery(packet,length)?1:0;}
static bool gameStillUses(const Flow& f) {
    if(created(f.ownerPid)==f.ownerBirth){RouteRule r{};return policyAction(f.ownerPid,f.ownerBirth,false,r)==1&&!(r.reserved&2)&&r.proxy==f.rule.proxy;}
    // The game was closed: the launcher finishes what it still has to send, on the same node.
    std::shared_lock lk(stateMutex);return profiles.find(f.rule.proxy)!=profiles.end();
}
static bool stillBound(const Flow& f) {
    if(f.gatewayInterface)return gatewayStillBound(f);
    if(f.tunnel){ // no program decides here, only the node of the global proxy
        if(!vpn::running)return false;if(!f.rule.proxy)return true;
        std::shared_lock lk(stateMutex);return globalState==1&&globalProxy==f.rule.proxy&&profiles.find(globalProxy)!=profiles.end();
    }
    uint64_t birth=created(f.rule.pid);if(!birth||birth!=f.rule.created)return false;
    if(f.relayed)return gameStillUses(f);
    RouteRule r{};if(policyAction(f.rule.pid,birth,false,r,f.key.sp)!=1||r.proxy!=f.rule.proxy)return false;
    std::shared_lock lk(stateMutex);return !(r.reserved&2)||!globalBypassLan||f.key.dp==53||!lan4(f.key.dst);
}
// Per-packet/per-read binding check. route() takes stateMutex exclusively, so evaluating it for
// every packet of every relay serialises the capture thread with all workers. A decision is
// reused for at most boundCacheMs and never across a policy generation; process exit and
// identity-driver health are therefore re-evaluated within 200 ms. Policy changes are immediate
// (and replacePolicy still closes unbound flows directly with the uncached check).
static bool stillBoundCached(Flow& f) {
    const uint32_t generation=policyGeneration.load()&0x7fffffffu,now=(uint32_t)GetTickCount64();
    const uint64_t cached=f.boundCache.load(std::memory_order_relaxed);
    if(cached&&(uint32_t)((cached>>32)&0x7fffffffu)==generation&&now-(uint32_t)cached<boundCacheMs)return (cached>>63)!=0;
    const bool result=stillBound(f); // generation was sampled first: a racing change forces a recheck
    f.boundCache.store(((uint64_t)result<<63)|((uint64_t)generation<<32)|now,std::memory_order_relaxed);
    return result;
}
static PROXY_CONFIG config(uint32_t id) { std::shared_lock lk(stateMutex);auto it=profiles.find(id);return it==profiles.end()?PROXY_CONFIG{}:it->second; }
static void closeGoneUdpSockets() {
    DWORD bytes=0;if(GetExtendedUdpTable(nullptr,&bytes,FALSE,AF_INET,UDP_TABLE_OWNER_MODULE,0)!=ERROR_INSUFFICIENT_BUFFER)return;
    std::vector<uint8_t> data(bytes+4096);bytes=(DWORD)data.size();
    if(GetExtendedUdpTable(data.data(),&bytes,FALSE,AF_INET,UDP_TABLE_OWNER_MODULE,0)!=NO_ERROR)return;
    auto* table=(MIB_UDPTABLE_OWNER_MODULE*)data.data();std::vector<std::shared_ptr<Flow>> snapshot;
    {std::lock_guard lk(flowMutex);for(auto& [key,f]:flows)if(key.protocol==17&&f->alive&&!f->gatewayInterface)snapshot.push_back(f);}
    for(auto& f:snapshot){const auto& key=f->key;
        bool found=false;for(DWORD i=0;i<table->dwNumEntries;i++){auto&r=table->table[i];
            if((f->tunnel||r.dwOwningPid==f->rule.pid)&&ntohs((u_short)r.dwLocalPort)==key.sp&&(!r.dwLocalAddr||r.dwLocalAddr==key.src)&&
                (!f->socketCreated||(uint64_t)r.liCreateTimestamp.QuadPart==f->socketCreated)){found=true;break;}
        }
        if(!found)f->close(SocketGone);
    }
}
// TCP ownership is stable for an established 5-tuple. Re-reading the entire system
// table for every ACK/data packet stalls unrelated traffic and the relay's own SOCKS
// negotiation under load. SYN always refreshes ownership; other packets reuse it for
// at most 250 ms, and only while the exact PID+creation time is still alive.
// UDP ownership is NEVER cached across receive batches. A batch uses one fresh
// table snapshot, including socket timestamps and all wildcard/duplicate owners.
// This avoids one full system enumeration per datagram without a timed UDP cache
// that could outlive a closed/reused port.
struct OwnerBatch {
    struct Table { bool attempted=false;uint64_t at=0;std::vector<uint8_t> data; };
    std::array<Table,4> tables;uint32_t queries=0;
    const uint8_t* get(bool udp,bool ipv6) {
        auto& table=tables[(ipv6?2:0)+(udp?1:0)];uint64_t now=GetTickCount64();
        if(table.attempted&&now-table.at<2)return table.data.empty()?nullptr:table.data.data();
        table.attempted=true;table.at=now;table.data.clear();++queries;DWORD family=ipv6?AF_INET6:AF_INET;
        struct Timing{uint64_t start=qpcUs();~Timing(){auto elapsed=qpcUs()-start;++packetMetrics.ownerQueries;packetMetrics.ownerUs+=elapsed;peak(packetMetrics.ownerMaxUs,elapsed);}} timing;
        auto read=[&](void* p,DWORD* size){return udp?GetExtendedUdpTable(p,size,FALSE,family,ipv6?UDP_TABLE_OWNER_PID:UDP_TABLE_OWNER_MODULE,0):GetExtendedTcpTable(p,size,FALSE,family,TCP_TABLE_OWNER_PID_ALL,0);};
        DWORD size=0;if(read(nullptr,&size)!=ERROR_INSUFFICIENT_BUFFER)return nullptr;
        // The table may grow between sizing and retrieval; retry allocation only,
        // never sleep in the packet receiver.
        for(int i=0;i<2;i++) {
            table.data.resize((size_t)size+4096);size=(DWORD)table.data.size();DWORD rc=read(table.data.data(),&size);
            if(rc==NO_ERROR)return table.data.data();if(rc!=ERROR_INSUFFICIENT_BUFFER)break;
        }
        table.data.clear();return nullptr;
    }
};
struct TcpOwner { uint32_t pid; uint64_t birth,checked; };
static thread_local std::map<Key,TcpOwner> tcpOwners;
static uint32_t owner(const Key& k,uint64_t& socketCreated,bool freshTcp=false,OwnerBatch* batch=nullptr) {
    uint64_t now=GetTickCount64();
    if(k.protocol==6) {
        auto cached=tcpOwners.find(k);
        if(cached!=tcpOwners.end()) {
            auto identity=cached->second;
            if(!freshTcp&&now-identity.checked<250&&identity.birth&&created(identity.pid)==identity.birth)return identity.pid;
            tcpOwners.erase(cached);
        }
    }
    OwnerBatch single;auto buffer=(batch?batch:&single)->get(k.protocol==17,false);if(!buffer)return 0;
    uint32_t pid=0;
    if(k.protocol==6) { auto* t=(const MIB_TCPTABLE_OWNER_PID*)buffer;for(DWORD i=0;i<t->dwNumEntries;i++){auto& r=t->table[i];if(r.dwOwningPid&&r.dwLocalAddr==k.src&&ntohs((u_short)r.dwLocalPort)==k.sp&&r.dwRemoteAddr==k.dst&&ntohs((u_short)r.dwRemotePort)==k.dp){if(pid&&pid!=r.dwOwningPid)return UINT32_MAX;pid=r.dwOwningPid;}} }
    else {auto* t=(const MIB_UDPTABLE_OWNER_MODULE*)buffer;for(DWORD i=0;i<t->dwNumEntries;i++){auto& r=t->table[i];if(r.dwOwningPid&&(r.dwLocalAddr==k.src||r.dwLocalAddr==0)&&ntohs((u_short)r.dwLocalPort)==k.sp){if(pid&&(pid!=r.dwOwningPid||socketCreated!=(uint64_t)r.liCreateTimestamp.QuadPart))return UINT32_MAX;pid=r.dwOwningPid;socketCreated=(uint64_t)r.liCreateTimestamp.QuadPart;}}}
    if(k.protocol==6&&pid&&pid!=UINT32_MAX) {
        uint64_t birth=created(pid);
        if(birth){if(tcpOwners.size()>=4096)tcpOwners.clear();tcpOwners[k]={pid,birth,now};}
    }
    return pid;
}
static uint32_t owner6(const uint8_t* packet,int offset,uint8_t protocol,OwnerBatch* batch=nullptr) {
    bool udp=protocol==17;OwnerBatch single;auto b=(batch?batch:&single)->get(udp,true);if(!b)return 0;
    uint16_t port=be16(packet+offset);uint32_t pid=0;uint8_t zero[16]{};
    if(udp){auto*t=(const MIB_UDP6TABLE_OWNER_PID*)b;for(DWORD i=0;i<t->dwNumEntries;i++){auto&r=t->table[i];if(ntohs((u_short)r.dwLocalPort)==port&&(!memcmp(r.ucLocalAddr,packet+8,16)||!memcmp(r.ucLocalAddr,zero,16))){if(pid&&pid!=r.dwOwningPid)return UINT32_MAX;pid=r.dwOwningPid;}}}
    else {auto*t=(const MIB_TCP6TABLE_OWNER_PID*)b;for(DWORD i=0;i<t->dwNumEntries;i++){auto&r=t->table[i];if(ntohs((u_short)r.dwLocalPort)==port&&ntohs((u_short)r.dwRemotePort)==be16(packet+offset+2)&&!memcmp(r.ucLocalAddr,packet+8,16)&&!memcmp(r.ucRemoteAddr,packet+24,16)){if(pid&&pid!=r.dwOwningPid)return UINT32_MAX;pid=r.dwOwningPid;}}}
    return pid;
}
// Some launchers carry the connections of every game started later: the game connects to 127.x:P and the launcher
// that was opened first dials the server's port P for it. Such a connection belongs to the game, so it follows the
// game's rule. Following the launcher's would put all games on one node and let a blocked game online.
struct RelayClient { Key key;uint32_t pid=0;uint64_t since=0; };
static std::mutex relayClaimMutex;
struct RelayClaim { uint32_t relay;RelayClient client; };
static std::map<Key,RelayClaim> relayClaims; // the launcher's connection to the server -> the game's connection to the launcher
static bool sameKey(const Key& a,const Key& b){return !(a<b)&&!(b<a);}
constexpr uint64_t relayBurst=250*10000ull,relayRecent=30*10000000ull; // FILETIME units
static bool loopback4(uint32_t address){return (ntohl(address)>>24)==127;}
static bool relayClient(const Key& key,uint32_t relay,bool managed,OwnerBatch& owners,RelayClient& found) {
    // Nearly every connection ends here: the process accepted nothing from this computer on that port number.
    auto* known=(const MIB_TCPTABLE_OWNER_PID*)owners.get(false,false);if(!known)return false;
    bool accepted=false;for(DWORD i=0;i<known->dwNumEntries&&!accepted;i++){auto& r=known->table[i];
        accepted=r.dwOwningPid==relay&&ntohs((u_short)r.dwLocalPort)==key.dp&&loopback4(r.dwRemoteAddr)&&r.dwState==MIB_TCP_STATE_ESTAB;}
    if(!accepted)return false;
    // Only this table says when each connection was opened.
    DWORD size=0;std::vector<uint8_t> data;DWORD rc=GetExtendedTcpTable(nullptr,&size,FALSE,AF_INET,TCP_TABLE_OWNER_MODULE_ALL,0);
    for(int i=0;i<3&&rc==ERROR_INSUFFICIENT_BUFFER;i++){data.resize((size_t)size+4096);size=(DWORD)data.size();rc=GetExtendedTcpTable(data.data(),&size,FALSE,AF_INET,TCP_TABLE_OWNER_MODULE_ALL,0);}
    if(rc!=NO_ERROR||data.empty())return false;
    auto* table=(const MIB_TCPTABLE_OWNER_MODULE*)data.data();std::map<Key,const MIB_TCPROW_OWNER_MODULE*> rows;std::vector<RelayClient> clients,upstreams;
    for(DWORD i=0;i<table->dwNumEntries;i++){auto& r=table->table[i];if(r.dwState!=MIB_TCP_STATE_LISTEN)rows[{r.dwLocalAddr,r.dwRemoteAddr,ntohs((u_short)r.dwLocalPort),ntohs((u_short)r.dwRemotePort),6}]=&r;}
    for(const auto& [k,r]:rows) {
        if(r->dwOwningPid!=relay)continue;
        if(k.sp==key.dp&&loopback4(k.dst)&&r->dwState==MIB_TCP_STATE_ESTAB) {
            auto peer=rows.find({k.dst,k.src,k.dp,k.sp,6});
            if(peer!=rows.end()&&peer->second->dwOwningPid&&peer->second->dwOwningPid!=relay)
                clients.push_back({peer->first,peer->second->dwOwningPid,(uint64_t)peer->second->liCreateTimestamp.QuadPart});
        } else if(k.dp==key.dp&&!loopback4(k.dst)&&(r->dwState==MIB_TCP_STATE_SYN_SENT||r->dwState==MIB_TCP_STATE_ESTAB))
            upstreams.push_back({k,relay,(uint64_t)r->liCreateTimestamp.QuadPart});
    }
    auto older=[](const RelayClient& a,const RelayClient& b){return std::tie(a.since,a.key)<std::tie(b.since,b.key);};
    std::sort(clients.begin(),clients.end(),older);std::sort(upstreams.begin(),upstreams.end(),older);
    std::lock_guard lk(relayClaimMutex);
    // A game that lost its server connection may get a new one: only a claim with both ends open counts.
    auto open=[](const std::vector<RelayClient>& list,const Key& k,uint32_t pid){return std::any_of(list.begin(),list.end(),[&](const auto& c){return c.pid==pid&&sameKey(c.key,k);});};
    std::erase_if(relayClaims,[&](const auto& c){return c.second.relay==relay&&c.first.dp==key.dp&&!(open(upstreams,c.first,relay)&&open(clients,c.second.client.key,c.second.client.pid));});
    std::erase_if(clients,[&](const auto& c){return std::any_of(relayClaims.begin(),relayClaims.end(),[&](const auto& claim){return sameKey(claim.second.client.key,c.key);});});
    // In the order they were opened, so that two games starting together are not mixed up. Right after a game connects
    // the launcher dials; otherwise the connection is for the game that connected last.
    for(const auto& up:upstreams) {
        if(clients.empty())break;
        if(relayClaims.count(up.key))continue;
        const bool wanted=sameKey(up.key,key);
        auto end=std::find_if(clients.begin(),clients.end(),[&](const auto& c){return c.since>up.since;});if(end==clients.begin())continue;
        auto pick=std::find_if(clients.begin(),end,[&](const auto& c){return up.since-c.since<=relayBurst;});
        if(pick==end){if(!wanted)continue;pick=end-1;if(!managed&&up.since-pick->since>relayRecent)continue;}
        relayClaims[up.key]={relay,*pick};clients.erase(pick);
    }
    auto claim=relayClaims.find(key);if(claim==relayClaims.end())return false;
    found=claim->second.client;return true;
}
// Replaces the decision for a connection that `pid` opens for a program with a rule of its own.
static bool followRelayedClient(const Key& key,uint32_t pid,int& action,RouteRule& rule,OwnerBatch& owners) {
    if(action==3||loopback4(key.dst))return false; // Programs that must stay direct are never moved.
    {std::shared_lock lk(stateMutex);if(rules.empty())return false;}
    RelayClient client;if(!relayClient(key,pid,action&&!(rule.reserved&2),owners,client))return false;
    const auto own=routeOwner;RouteRule theirs{};const uint64_t birth=created(client.pid);
    const int decided=birth?policyAction(client.pid,birth,false,theirs):0;
    if((decided!=1&&decided!=2)||(theirs.reserved&2)){routeOwner=own;return false;} // No rule of its own: the launcher's applies.
    // Counted for the game itself: the launcher that started it may be gone in a moment, and with it its row's figures.
    routeOwner={client.pid,birth};action=decided;rule=theirs;rule.pid=pid;rule.created=created(pid);return true;
}
static void forgetClosedRelays(const std::set<Key>& open) {
    std::lock_guard lk(relayClaimMutex);std::erase_if(relayClaims,[&](const auto& claim){return !open.count(claim.first);});
}
static void checksums(std::span<uint8_t> p,WINDIVERT_ADDRESS& address,bool modified) {
    if(modified||((p[0]>>4)==4&&!address.IPChecksum)||(!address.TCPChecksum&&!address.UDPChecksum))
        wdChecksums(p.data(),(UINT)p.size(),&address,0);
}
// WinDivert rejects impostor packets when its loop-protection decrement exhausts
// TTL/HopLimit. Drop only that packet; never reset the engine or replay a batch.
static bool expiredImpostor(std::span<const uint8_t> p,const WINDIVERT_ADDRESS& address) {
    if(!address.Impostor||p.empty())return false;
    bool expired=((p[0]>>4)==4&&p.size()>=20&&p[8]<=1)||((p[0]>>4)==6&&p.size()>=40&&p[7]<=1);
    if(expired)++packetMetrics.expiredImpostors;
    return expired;
}
static bool fatalSendError(DWORD error) {
    ++packetMetrics.sendFailures;packetMetrics.lastSendError=error;
    if(error==ERROR_HOST_UNREACHABLE){++packetMetrics.sendHostUnreachable;return false;}
    lastError=error;
    bool fatal=error==ERROR_INVALID_HANDLE||error==ERROR_OPERATION_ABORTED||error==ERROR_ACCESS_DENIED||error==ERROR_INVALID_FUNCTION;
    if(fatal)markCaptureFailed();
    return fatal;
}
static bool inject(std::span<uint8_t> p,WINDIVERT_ADDRESS address,bool modified=true) {
    std::lock_guard lk(sendMutex); if(divert==INVALID_HANDLE_VALUE)return false;
    if(expiredImpostor(p,address))return false;
    checksums(p,address,modified);
    if(!wdSend(divert,p.data(),(UINT)p.size(),nullptr,&address)){fatalSendError(GetLastError());return false;}return true;
}
// IPv4 TCP RST from the original remote endpoint to the local application, answering one of
// the application's outbound segments (RFC 793 reset generation). Used only where the packet is
// already being dropped fail-closed: nothing reaches the network, the app just stops waiting.
static bool buildReset(std::span<const uint8_t> p,std::array<uint8_t,40>& r) {
    if(p.size()<40||(p[0]>>4)!=4||p[9]!=6)return false;
    const size_t ip=(p[0]&15)*4,total=(std::min)((size_t)be16(p.data()+2),p.size());
    if(ip<20||ip+20>total)return false;
    const uint8_t flags=p[ip+13];const size_t header=(size_t)(p[ip+12]>>4)*4;
    if((flags&4)||header<20||ip+header>total)return false; // never answer a reset
    const uint32_t payload=(uint32_t)(total-ip-header),seq=ntohl(word(p.data()+ip+4)),ack=ntohl(word(p.data()+ip+8));
    r={};r[0]=0x45;put16(r.data()+2,40);r[8]=64;r[9]=6;
    memcpy(r.data()+12,p.data()+16,4);memcpy(r.data()+16,p.data()+12,4);
    memcpy(r.data()+20,p.data()+ip+2,2);memcpy(r.data()+22,p.data()+ip,2);
    const bool acked=(flags&0x10)!=0;const uint32_t rseq=htonl(acked?ack:0),rack=htonl(seq+payload+((flags&2)?1:0)+((flags&1)?1:0));
    memcpy(r.data()+24,&rseq,4);memcpy(r.data()+28,&rack,4);r[32]=0x50;r[33]=acked?0x04:0x14;return true;
}
static bool resetLocalTcp(std::span<const uint8_t> p,WINDIVERT_ADDRESS addr) {
    std::array<uint8_t,40> r{};if(!buildReset(p,r))return false;
    addr.Outbound=0;addr.Loopback=0;addr.Impostor=0;
    if(!inject(r,addr))return false;
    ++packetMetrics.resets;return true;
}
static bool hasTcpPayload(std::span<const uint8_t> p) {
    if(p.size()<40||(p[0]>>4)!=4||p[9]!=6)return false;
    const size_t ip=(p[0]&15)*4,total=(std::min)((size_t)be16(p.data()+2),p.size());
    return ip>=20&&ip+20<=total&&ip+(size_t)(p[ip+12]>>4)*4<total;
}
static void tcpOptions(SOCKET s,DWORD timeout) {
    int on=1;setsockopt(s,IPPROTO_TCP,TCP_NODELAY,(const char*)&on,sizeof(on));
    setsockopt(s,SOL_SOCKET,SO_RCVTIMEO,(const char*)&timeout,sizeof(timeout));setsockopt(s,SOL_SOCKET,SO_SNDTIMEO,(const char*)&timeout,sizeof(timeout));
}
// Data phase: no I/O timeout, TCP keepalive instead (ProxyBridge pb_relay.c data-phase setup).
static void streamOptions(SOCKET s,ULONG idle=keepaliveIdleMs,ULONG interval=keepaliveIntervalMs) {
    tcpOptions(s,0);BOOL on=TRUE;setsockopt(s,SOL_SOCKET,SO_KEEPALIVE,(const char*)&on,sizeof(on));
    tcp_keepalive keepalive{1,idle,interval};DWORD bytes=0;WSAIoctl(s,SIO_KEEPALIVE_VALS,&keepalive,sizeof(keepalive),nullptr,0,&bytes,nullptr,nullptr);
}
// The leg to the node crosses the internet; the leg to the game never leaves this computer.
static void lineOptions(SOCKET s){DWORD seconds=lineOutageSeconds;setsockopt(s,IPPROTO_TCP,TCP_MAXRT,(const char*)&seconds,sizeof(seconds));}
static bool networkAway(int error){return error==WSAENETDOWN||error==WSAENETUNREACH||error==WSAEHOSTUNREACH||error==WSAEADDRNOTAVAIL;}
static int (WSAAPI *sendDatagram)(SOCKET,const char*,int,int)=send; // replaced by packet-path fixtures
static SOCKET openLocal(uint32_t destination,uint16_t port,bool udp=false) {
    SOCKET s=socket(AF_INET,udp?SOCK_DGRAM:SOCK_STREAM,udp?IPPROTO_UDP:IPPROTO_TCP);if(s==INVALID_SOCKET)return s;
    if(!udp)tcpOptions(s,handshakeTimeoutMs); // bounded only until the relay starts
    sockaddr_in addr{};addr.sin_family=AF_INET;addr.sin_addr.s_addr=destination;addr.sin_port=htons(port);
    if(!destination||!vpn::bindOutside(s,destination)||(udp?connect(s,(sockaddr*)&addr,sizeof(addr)):connect_with_timeout(s,(sockaddr*)&addr,sizeof(addr),dialTimeoutMs))){int error=WSAGetLastError();closesocket(s);WSASetLastError(error);return INVALID_SOCKET;}return s;
}
// Proxy host names are resolved at most every five minutes. A failed refresh keeps the last good
// address, so a resolver blip cannot fail every new flow. Numeric hosts never touch DNS.
struct ProxyAddress { uint32_t ip=0;uint64_t resolvedAt=0,attemptedAt=0;bool refreshing=false; };
static std::mutex proxyAddressMutex;
static std::map<std::string,ProxyAddress> proxyAddresses;
static uint32_t (*proxyResolver)(const char*)=resolve_hostname; // replaced by packet-path fixtures
static uint32_t proxyAddress(const char* host) {
    IN_ADDR numeric{};if(InetPtonA(AF_INET,host,&numeric)==1)return numeric.s_addr;
    const std::string name(host);uint64_t now=GetTickCount64();
    auto usable=[](const ProxyAddress& entry,uint64_t at){return entry.ip&&elapsedSince(at,entry.resolvedAt)<proxyAddressStaleMs;};
    {std::lock_guard lk(proxyAddressMutex);auto& entry=proxyAddresses[name];
        if(entry.ip&&elapsedSince(now,entry.resolvedAt)<proxyAddressTtlMs)return entry.ip;
        if(usable(entry,now)&&(entry.refreshing||elapsedSince(now,entry.attemptedAt)<proxyAddressRetryMs))return entry.ip;
        entry.refreshing=true;entry.attemptedAt=now;}
    const uint32_t ip=proxyResolver(host);
    std::lock_guard lk(proxyAddressMutex);auto& entry=proxyAddresses[name];entry.refreshing=false;
    if(ip){entry.ip=ip;entry.resolvedAt=GetTickCount64();return ip;}
    ++packetMetrics.proxyResolveFailures;
    return usable(entry,GetTickCount64())?entry.ip:0; // past the stale limit the dial fails
}
static SOCKET dial(const PROXY_CONFIG& cfg) {
    if(!cfg.port||!cfg.host[0])return INVALID_SOCKET;
    const uint32_t ip=proxyAddress(cfg.host);if(!ip){WSASetLastError(WSAHOST_NOT_FOUND);return INVALID_SOCKET;}
    return openLocal(ip,cfg.port);
}
// Proxied DNS goes to a public resolver through the proxy. The last resolver that answered is
// preferred; a timeout switches to the other one.
static uint32_t dnsResolver(unsigned index){return index%2?inet_addr("8.8.8.8"):inet_addr("1.1.1.1");}
static std::atomic<unsigned> preferredDns{0};
static uint32_t alternateDns(uint32_t resolver){return resolver==dnsResolver(0)?dnsResolver(1):dnsResolver(0);}
static bool dnsResolverAddress(uint32_t address){return address==dnsResolver(0)||address==dnsResolver(1);}
// Leaves without the node: a virtual machine set to the local network, a remote-control program in VPN mode.
static bool localGatewayFlow(const Flow& f){return (f.gatewayInterface||f.tunnel)&&f.rule.proxy==0;}
static uint32_t relayDestination(const Flow& f) {
    if(!localGatewayFlow(f))return f.key.dp==53?dnsResolver(preferredDns.load()):f.key.dst;
    if(f.tunnel){const uint32_t server=f.key.dp==53?vpn::outsideResolver():f.key.dst;return server?server:dnsResolver(0);}
    if(f.key.dp!=53||f.key.dst!=f.gatewayHost)return f.key.dst;
    // DHCP advertises the dedicated gateway as DNS. Local routes use the host's IPv4 resolver.
    ULONG size=0;GetNetworkParams(nullptr,&size);if(!size||size>65536)return inet_addr("1.1.1.1");std::vector<uint8_t> data(size);
    if(GetNetworkParams((FIXED_INFO*)data.data(),&size)==NO_ERROR)
        for(auto* dns=&((FIXED_INFO*)data.data())->DnsServerList;dns;dns=dns->Next){
            uint32_t ip=inet_addr(dns->IpAddress.String);
            if(ip&&ip!=INADDR_NONE&&(ntohl(ip)>>24)!=127&&(ntohl(ip)&0xffffff00)!=(ntohl(f.gatewayHost)&0xffffff00))return ip;
        }
    return inet_addr("1.1.1.1");
}
// Thread creation can fail under resource pressure. Report that to the caller instead of throwing
// through the capture/accept loops, which used to end those loops permanently.
static bool spawn(std::function<void()> task) {
    ++workers;
    try {std::thread([task](){try{task();}catch(...){lastError=ERROR_UNHANDLED_EXCEPTION;}--workers;}).detach();return true;}
    catch(...){--workers;++packetMetrics.spawnFailures;lastError=ERROR_NOT_ENOUGH_MEMORY;return false;}
}
static std::atomic<uint64_t> acceptErrorLogged{0},flowCapLogged{0},spawnFailureLogged{0};
// Queue one outbound datagram and ring the worker's doorbell, so it is sent immediately
// instead of on the worker's next polling tick.
static void enqueueDatagram(Flow& f,const uint8_t* begin,const uint8_t* end,uint32_t pid,uint64_t birth,uint32_t length) {
    bool queued=false;{std::lock_guard lk(f.queueMutex);if(f.queue.size()<udpQueueLimit){f.queue.emplace_back(begin,end);queued=true;}}
    if(!queued){count(pid,0,0,length,birth);return;}
    if(f.wake)SetEvent(f.wake);
}
// Per-process accounting takes stateMutex exclusively; relays coalesce it to four updates a second.
// Flow::sent/received (diagnostic events) are still updated immediately.
struct TrafficBatch {
    Flow& f;uint64_t sent=0,received=0,flushed=GetTickCount64();
    void add(uint64_t up,uint64_t down){sent+=up;received+=down;if(elapsedSince(GetTickCount64(),flushed)>=250)flush();}
    void flush(){if((sent||received)&&!f.tunnel)count(f.ownerPid?f.ownerPid:f.rule.pid,sent,received,0,f.ownerPid?f.ownerBirth:f.rule.created);sent=received=0;flushed=GetTickCount64();}
    ~TrafficBatch(){flush();}
};
static bool deliverDatagram(Flow& f,const uint8_t* payload,size_t length); // to the program, from the server it asked
// In VPN mode every name of the computer is looked up through the node, and some lines carry no datagrams to port 53.
static std::atomic<uint64_t> tcpDnsUntil{0};
constexpr uint64_t tcpDnsMs=600000;
static bool dnsOverTcp(const PROXY_CONFIG& cfg,const std::vector<uint8_t>& query,std::vector<uint8_t>& answer) {
    if(query.size()<12||query.size()>4096)return false;
    for(unsigned i=0;i<2&&active;i++) {
        const SOCKET s=dial(cfg);if(s==INVALID_SOCKET)return false;const unsigned resolver=preferredDns.load()+i;bool ok=false;
        if(!socks5_connect(s,dnsResolver(resolver),53,&cfg)) {
            std::vector<uint8_t> message(2+query.size());put16(message.data(),(uint16_t)query.size());memcpy(message.data()+2,query.data(),query.size());uint8_t size[2]{};
            if(send_all(s,(const char*)message.data(),(int)message.size())==(int)message.size()&&recv_n(s,(char*)size,2)==2&&be16(size)>=12){
                answer.resize(be16(size));ok=recv_n(s,(char*)answer.data(),(int)answer.size())==(int)answer.size()&&!memcmp(answer.data(),query.data(),2);}
        }
        // Datagrams are tried again after a while, however many names are asked: what lost them may have been an outage.
        closesocket(s);if(ok){const uint64_t now=GetTickCount64();if(now>=tcpDnsUntil.load())tcpDnsUntil=now+tcpDnsMs;preferredDns=resolver%2;++vpn::dnsOverTcpAnswers;return true;}
    }
    return false;
}
static void dnsTcpFlow(std::shared_ptr<Flow> f,const PROXY_CONFIG& cfg) {
    f->connected=true;trace(*f,Connected);
    while(active&&f->alive&&stillBoundCached(*f)) {
        ResetEvent(f->wake);std::deque<std::vector<uint8_t>> pending;{std::lock_guard lk(f->queueMutex);pending.swap(f->queue);}
        for(const auto& query:pending){std::vector<uint8_t> answer;f->sent+=query.size();
            if(dnsOverTcp(cfg,query,answer)){f->heard=f->last=GetTickCount64();if(deliverDatagram(*f,answer.data(),answer.size()))f->received+=answer.size();}}
        if(elapsedSince(GetTickCount64(),f->last.load())>=(f->received.load()?dnsAnsweredLingerMs:dnsUnansweredIdleMs)){f->close(IdleExpired);return;}
        WaitForSingleObject(f->wake,200);
    }
    f->close(active?PolicyClosed:EngineStopped);
}
static void udpWorker(std::shared_ptr<Flow> f) {
    // Release exited application sockets before requesting another association from the same proxy.
    closeGoneUdpSockets();if(!f->alive)return;
    // Event objects outlive the owner guard: sockets (and their event selections) are released first.
    struct Events{WSAEVENT udp=WSACreateEvent(),control=WSACreateEvent();~Events(){if(udp!=WSA_INVALID_EVENT)WSACloseEvent(udp);if(control!=WSA_INVALID_EVENT)WSACloseEvent(control);}} events;
    struct Owner{Flow& f;~Owner(){f.releaseSockets();}} owner{*f};
    if(events.udp==WSA_INVALID_EVENT||events.control==WSA_INVALID_EVENT){f->close(UdpFailed,WSAGetLastError());return;}
    const bool local=localGatewayFlow(*f),dnsFlow=f->key.dp==53,proxiedDns=dnsFlow&&!local;const auto cfg=config(f->rule.proxy);
    const bool tcpDns=f->tunnel&&proxiedDns;if(tcpDns&&GetTickCount64()<tcpDnsUntil.load()){dnsTcpFlow(f,cfg);return;}
    uint32_t destination=relayDestination(*f),stage=0,error=0;
    SOCKET control=INVALID_SOCKET,udp=INVALID_SOCKET;
    // Sockets are event-driven (non-blocking): the worker waits on datagrams, the control
    // channel and the enqueue doorbell together.
    auto establish=[&]()->bool{
        sockaddr_in relay{};
        if(!local){
            control=dial(cfg);if(control==INVALID_SOCKET){stage=DialFailed;error=WSAGetLastError();return false;}
            if(!f->adopt(f->upstream,control)){stage=Closed;return false;}
            WSASetLastError(0);if(socks5_udp_associate_with_config(control,&relay,&cfg)){stage=SocksFailed;error=WSAGetLastError();return false;}
            // BND.ADDR 0.0.0.0 means the address of the control connection (RFC 1928).
            if(!relay.sin_addr.s_addr){sockaddr_in peer{};int size=sizeof(peer);if(!getpeername(control,(sockaddr*)&peer,&size))relay.sin_addr=peer.sin_addr;}
            // Keep the association's control channel alive and remove the negotiation timeouts.
            streamOptions(control,controlKeepaliveIdleMs,controlKeepaliveIntervalMs);lineOptions(control);
            if(WSAEventSelect(control,events.control,FD_READ|FD_CLOSE)){stage=UdpFailed;error=WSAGetLastError();return false;}
        }
        udp=local?openLocal(destination,f->key.dp,true):socket(AF_INET,SOCK_DGRAM,IPPROTO_UDP);
        if(udp==INVALID_SOCKET){stage=UdpFailed;error=WSAGetLastError();return false;}
        if(!f->adopt(f->datagram,udp)){stage=Closed;return false;}
        if(!local&&(!vpn::bindOutside(udp,relay.sin_addr.s_addr)||connect(udp,(sockaddr*)&relay,sizeof(relay)))){stage=UdpFailed;error=WSAGetLastError();return false;}
        configure_udp_socket(udp,262144,1000);
        if(WSAEventSelect(udp,events.udp,FD_READ)){stage=UdpFailed;error=WSAGetLastError();return false;}
        stage=0;error=0;return true;
    };
    if(!establish()){
        if(tcpDns&&active&&f->alive){f->releaseSockets();dnsTcpFlow(f,cfg);return;}
        f->close(stage,error);return;
    }
    f->connected=true;if(!local)f->heard=GetTickCount64();trace(*f,Connected);
    // A lost control channel ends the proxy's association. Re-associate the same flow (a few times
    // per minute at most) so the application keeps its socket; give up and end the flow otherwise.
    unsigned reassociations=0;uint64_t reassociationWindow=GetTickCount64();
    auto reassociate=[&]()->bool{
        const uint64_t now=GetTickCount64();
        if(elapsedSince(now,reassociationWindow)>60000){reassociationWindow=now;reassociations=0;}
        if(++reassociations>3){stage=Closed;error=0;return false;}
        ++packetMetrics.udpReassociations;
        for(int attempt=0;attempt<2;attempt++){
            if(attempt)for(int i=0;i<10&&active&&f->alive;i++)Sleep(50);
            if(!active||!f->alive||!stillBoundCached(*f)){stage=Closed;error=0;return false;}
            f->release(f->upstream);f->release(f->datagram);control=udp=INVALID_SOCKET;
            if(establish()){trace(*f,Connected);return true;}
        }
        return false;
    };
    TrafficBatch traffic{*f};
    struct PendingQuery{uint16_t id;std::vector<uint8_t> payload;uint64_t sentAt;bool retried;};
    std::vector<PendingQuery> queries; // proxied DNS only: unanswered queries, for resolver fallback
    std::vector<uint8_t> data(65535),message;
    auto transmit=[&](const std::vector<uint8_t>& payload,uint32_t target)->int{ // 0 or a Winsock error
        const std::vector<uint8_t>* outgoing=&payload;
        if(!local){message.assign(10+payload.size(),0);message[3]=1;memcpy(message.data()+4,&target,4);put16(message.data()+8,f->key.dp);
            if(!payload.empty())memcpy(message.data()+10,payload.data(),payload.size());outgoing=&message;}
        return sendDatagram(udp,outgoing->empty()?"":(const char*)outgoing->data(),(int)outgoing->size(),0)==SOCKET_ERROR?WSAGetLastError():0;
    };
    uint32_t reason=Closed;uint64_t awaySince=0;
    for(;;) {
        // Reset the doorbell before every check: a close() or enqueue after this point rings it
        // again, so neither can be lost to the reset.
        if(f->wake)ResetEvent(f->wake);
        const uint64_t now=GetTickCount64();
        if(!active){reason=EngineStopped;break;}
        if(!f->alive)break;
        if(!stillBoundCached(*f)){reason=PolicyClosed;break;}
        // A DNS socket is done shortly after its answers; holding its association, control
        // connection and thread for the full UDP idle time exhausted workers under load.
        const bool answered=dnsFlow&&f->received.load()&&queries.empty();
        if(elapsedSince(now,f->last.load())>=(answered?dnsAnsweredLingerMs:dnsFlow?dnsUnansweredIdleMs:udpIdleMs)){reason=IdleExpired;break;}
        std::deque<std::vector<uint8_t>> pending;{std::lock_guard lk(f->queueMutex);pending.swap(f->queue);}
        bool failed=false;
        for(auto& payload:pending) {
            const int sendError=transmit(payload,destination);
            if(!sendError)awaySince=0;else if(networkAway(sendError)&&!awaySince)awaySince=now;
            if(sendError==WSAEWOULDBLOCK||sendError==WSAENOBUFS||(networkAway(sendError)&&elapsedSince(now,awaySince)<udpUnreachableGraceMs)){count(f->rule.pid,0,0,payload.size(),f->rule.created);continue;}
            if(sendError){reason=SendToProxyFailed;error=sendError;failed=true;break;}
            f->sent+=payload.size();traffic.add(payload.size(),0);
            if(proxiedDns&&payload.size()>=12){if(queries.size()>=16)queries.erase(queries.begin());queries.push_back({be16(payload.data()),payload,now,false});}
        }
        if(failed)break;
        HANDLE waits[3];DWORD handles=0;waits[handles++]=events.udp;if(!local)waits[handles++]=events.control;if(f->wake)waits[handles++]=f->wake;
        uint64_t timeout=f->wake?200:20;
        for(const auto& query:queries)if(!query.retried||tcpDns)timeout=(std::min)(timeout,query.sentAt+1500>now?query.sentAt+1500-now:0);
        if(WSAWaitForMultipleEvents(handles,waits,FALSE,(DWORD)timeout,FALSE)==WSA_WAIT_FAILED){reason=SelectFailed;error=WSAGetLastError();break;}
        if(!local) {
            WSANETWORKEVENTS happened{};bool lost=WSAEnumNetworkEvents(control,events.control,&happened)!=0||(happened.lNetworkEvents&FD_CLOSE);
            if(!lost&&(happened.lNetworkEvents&FD_READ)){char sink[256];for(;;){int n=recv(control,sink,sizeof(sink),0);if(n>0)continue;if(n==0||WSAGetLastError()!=WSAEWOULDBLOCK)lost=true;break;}}
            if(lost) {
                trace(*f,UpstreamEof); // the association's lifetime is its TCP control channel
                if(!reassociate()){reason=stage;break;}
                continue;
            }
        }
        WSANETWORKEVENTS readable{};WSAEnumNetworkEvents(udp,events.udp,&readable);
        for(int i=0;i<64;i++) {
            const int length=recv(udp,(char*)data.data(),(int)data.size(),0);
            if(length<0){const int e=WSAGetLastError();if(e==WSAEWOULDBLOCK)break;if(e==WSAECONNRESET||e==WSAENETRESET||e==WSAEMSGSIZE)continue;reason=UdpFailed;error=e;failed=true;break;}
            const int header=local?0:10;if(length<header)continue;
            uint32_t source=0;
            if(!local){
                source=word(data.data()+4);
                if(data[0]||data[1]||data[2]||data[3]!=1||be16(data.data()+8)!=f->key.dp)continue;
                if(proxiedDns?!dnsResolverAddress(source):source!=destination)continue;
            }
            const int payloadLength=length-header;
            if(payloadLength>65507)continue;
            if(!local)f->heard=GetTickCount64();
            f->last=GetTickCount64(); // inbound traffic keeps receive-only flows (voice, server push) alive
            if(proxiedDns&&payloadLength>=2){
                const uint16_t id=be16(data.data()+header);
                queries.erase(std::remove_if(queries.begin(),queries.end(),[&](const PendingQuery& q){return q.id==id;}),queries.end());
                preferredDns=source==dnsResolver(1)?1u:0u;
            }
            if(stillBoundCached(*f)&&deliverDatagram(*f,data.data()+header,(size_t)payloadLength)){f->received+=payloadLength;traffic.add(0,payloadLength);}
        }
        if(failed)break;
        // Resolver fallback: an unanswered query is re-sent once through the other public resolver.
        if(proxiedDns) {
            const uint64_t at=GetTickCount64();bool switched=false;
            for(auto& query:queries)if(!query.retried&&elapsedSince(at,query.sentAt)>=1500) {
                if(!switched){destination=alternateDns(destination);preferredDns=destination==dnsResolver(1)?1u:0u;++packetMetrics.dnsFallbacks;switched=true;}
                query.retried=true;query.sentAt=at;
                const int sendError=transmit(query.payload,destination);if(!sendError){f->sent+=query.payload.size();traffic.add(query.payload.size(),0);}
            }
            // Neither resolver answered a datagram: the same question over a connection.
            if(tcpDns)for(auto query=queries.begin();query!=queries.end();) {
                if(!query->retried||elapsedSince(GetTickCount64(),query->sentAt)<1500){++query;continue;}
                std::vector<uint8_t> answer;const bool answered=dnsOverTcp(cfg,query->payload,answer);query=queries.erase(query);
                if(answered){f->heard=f->last=GetTickCount64();if(deliverDatagram(*f,answer.data(),answer.size()))f->received+=answer.size();}
            }
        }
    }
    f->close(reason,error);
}
#include "TcpRelay.h"
// A server that finishes last leaves bytes and the end of the connection in Windows' buffer when the pump is done. They
// reach the program only while the flow translates them, so it stays until the program has confirmed everything.
static void drainClient(Flow& f,SOCKET accepted) {
    uint64_t moved=GetTickCount64(),confirmed=0;
    for(DWORD wait=0;active&&f.alive&&stillBoundCached(f);) {
        TCP_INFO_v0 info{};DWORD version=0,bytes=0;
        if(WSAIoctl(accepted,SIO_TCP_INFO,&version,sizeof(version),&info,sizeof(info),&bytes,nullptr,nullptr))return; // the connection is gone
        if(info.State==TCPSTATE_CLOSED||info.State==TCPSTATE_TIME_WAIT)return;
        const uint64_t now=GetTickCount64(),done=info.BytesOut-(std::min<uint64_t>)(info.BytesOut,info.BytesInFlight);
        if(done!=confirmed){confirmed=done;moved=now;}else if(elapsedSince(now,moved)>=relayStallLimitMs.load(std::memory_order_relaxed))return;
        f.last=now;Sleep(wait);if(wait<20)++wait;
    }
}
constexpr uint32_t lineReply=0x50000; // event error: this | RFC 1928 REP, clear of every Windows error code
static void tcpWorker(std::shared_ptr<Flow> f,SOCKET accepted) {
    struct Owner{Flow& f;bool abortive=true;~Owner(){f.releaseSockets(abortive);}} owner{*f};
    const bool local=localGatewayFlow(*f);const auto cfg=config(f->rule.proxy);uint32_t destination=relayDestination(*f);
    uint32_t stage=0,error=0;SOCKET remote=INVALID_SOCKET;
    // One retry absorbs a transient proxy refusal/reset (proxied DNS retries via the other
    // resolver). A definitive failure then resets the application's connection immediately
    // instead of leaving it to its own ~21 s connect timeout. Never a direct fallback.
    for(int attempt=0;attempt<2;attempt++) {
        if(attempt){if(!active||!f->alive)break;++packetMetrics.dialRetries;f->release(f->upstream);if(!local&&f->key.dp==53)destination=alternateDns(destination);}
        remote=local?openLocal(destination,f->key.dp):dial(cfg);
        if(remote==INVALID_SOCKET){stage=DialFailed;error=WSAGetLastError();continue;}
        if(!f->adopt(f->upstream,remote)){stage=Closed;error=0;break;}
        WSASetLastError(0);int reply=-1;
        if(local||!socks5_connect_reply(remote,destination,f->key.dp,&cfg,&reply)){stage=0;error=0;break;}
        // The line's own answer tells a refusal from a server it cannot reach; Windows knows neither.
        error=WSAGetLastError();if(reply>=0)error=lineReply|(uint32_t)reply;
        stage=SocksFailed;
    }
    if(!stage&&!local)f->heard=GetTickCount64();
    if(!stage&&!stillBound(*f))stage=PolicyClosed;
    // Reset while the alias still maps the listener's RST back to the application.
    if(stage){f->release(f->client,true);f->close(stage,error);return;}
    const uint32_t reason=tcpPump(f,accepted,remote,true,error);
    // Anything but a clean two-way EOF is a failure: reset both legs instead of presenting a
    // truncated stream as complete. Keep the alias briefly so FIN/RST still reverse-translate.
    owner.abortive=reason!=Closed;
    if(owner.abortive)f->release(f->client,true);
    else {f->release(f->upstream);drainClient(*f,accepted);}
    f->close(reason,error);
}
// Actual common relay pump, exercised with loopback socket pairs without loading WinDivert.
API uint32_t Core_RelayForTest(SOCKET accepted,SOCKET remote,uint32_t pid,uint64_t birth) {
    auto f=std::make_shared<Flow>();f->rule.pid=pid;f->rule.created=birth;f->key.protocol=6;trace(*f,Captured);
    uint32_t error=0,reason=tcpPump(f,accepted,remote,false,error);f->close(reason,error);return reason;
}
// Tests shorten the no-progress limit; 0 restores the default.
API void Core_SetRelayStallLimitForTest(uint32_t milliseconds){relayStallLimitMs=milliseconds?milliseconds:defaultRelayStallMs;}
API int Core_ReadRelayMetrics(uint64_t* values,uint32_t capacity) {
    if(!values||capacity<5)return 0;
    values[0]=packetMetrics.tcpQueueSamples.load();values[1]=packetMetrics.tcpQueueUs.load();values[2]=packetMetrics.tcpQueueMaxUs.load();
    values[3]=packetMetrics.tcpWouldBlock.load();values[4]=packetMetrics.tcpStallTimeouts.load();return 5;
}
static std::atomic<bool> acceptFailed{false};
static void resetClose(SOCKET s){linger reset{1,0};setsockopt(s,SOL_SOCKET,SO_LINGER,(const char*)&reset,sizeof(reset));closesocket(s);}
// Per-connection accept errors (a peer that reset before accept, a transient resource shortage)
// must never end this loop: that silently stopped every new proxied TCP connection. Only a
// listener that is itself gone ends it, and Core_IsRunning then reports the engine unhealthy.
static void acceptLoop() {
    struct Exit{~Exit(){if(active)acceptFailed=true;}} exitGuard;
    while(active) {
        fd_set ready;FD_ZERO(&ready);FD_SET(listener,&ready);timeval timeout{0,200000};
        int count=select(0,&ready,nullptr,nullptr,&timeout);if(!active)break;if(count==0)continue;
        sockaddr_in peer{};int len=sizeof(peer);SOCKET s=count>0?accept(listener,(sockaddr*)&peer,&len):INVALID_SOCKET;
        if(s==INVALID_SOCKET) {
            const int error=WSAGetLastError();if(count>0&&error==WSAEWOULDBLOCK)continue;
            ++packetMetrics.acceptErrors;packetMetrics.lastAcceptError=(uint32_t)error;rareEvent(acceptErrorLogged,"accept-error");
            if(error==WSAENOTSOCK||error==WSAEINVAL||error==WSANOTINITIALISED){lastError=error;break;}
            // Every other error backs off, so a persistent one (e.g. WSAENETDOWN while select keeps
            // reporting the listener readable) can never spin. A reset peer is a single event.
            Sleep(count>0&&error==WSAECONNRESET?10:100);
            continue;
        }
        u_long blocking=0;ioctlsocket(s,FIONBIO,&blocking);
        std::shared_ptr<Flow> f;
        {std::lock_guard lk(flowMutex);auto it=aliases.find(ntohs(peer.sin_port));if(it!=aliases.end()&&(it->second->tunnel?vpn::peer.load():it->second->gatewayInterface?it->second->key.src:it->second->key.dst)==peer.sin_addr.s_addr)f=it->second;}
        if(!f||!f->alive||!f->claim(f->client,s)){resetClose(s);continue;}
        if(!spawn([f,s](){tcpWorker(f,s);})){rareEvent(spawnFailureLogged,"spawn-failed");f->release(f->client,true);f->close(DialFailed,ERROR_NOT_ENOUGH_MEMORY);}
    }
}
static bool startAcceptThread() { // lifecycleMutex is held
    try {acceptThread=std::thread([](){try{acceptLoop();}catch(...){lastError=ERROR_UNHANDLED_EXCEPTION;}});return true;}
    catch(...){acceptFailed=true;lastError=ERROR_NOT_ENOUGH_MEMORY;return false;}
}
// A listener that is itself gone is replaced on a new port. Established relays keep the port they
// were redirected to (Flow::relay); prune keeps that port a relay port while they use it, and the
// usual 240 s afterwards, so their packets are never mistaken for the service's direct traffic.
static bool replaceListener() { // lifecycleMutex is held, no accept loop is running
    SOCKET next=socket(AF_INET,SOCK_STREAM,IPPROTO_TCP);if(next==INVALID_SOCKET){lastError=WSAGetLastError();return false;}
    sockaddr_in local{};local.sin_family=AF_INET;local.sin_addr.s_addr=vpn::running?vpn::address.load():INADDR_ANY;int size=sizeof(local);u_long nonblocking=1;
    if(bind(next,(sockaddr*)&local,sizeof(local))||listen(next,SOMAXCONN)||ioctlsocket(next,FIONBIO,&nonblocking)||getsockname(next,(sockaddr*)&local,&size)){lastError=WSAGetLastError();closesocket(next);return false;}
    {std::lock_guard lk(listenerPortMutex);if(const uint16_t old=listenPort)retiredListenerPorts[old]=GetTickCount64();}
    listener=next;if(!vpn::running)sandboxFirewall::guardRelay(ntohs(local.sin_port));listenPort=ntohs(local.sin_port);lifecycleEvent("listener-replaced");return true;
}
// Restart a failed accept loop; established relays are unaffected.
static bool restartAccept() { // lifecycleMutex is held
    if(acceptThread.joinable())acceptThread.join(); // the failed loop has already returned
    BOOL listening=FALSE;int size=sizeof(listening);
    const bool valid=listener!=INVALID_SOCKET&&!getsockopt(listener,SOL_SOCKET,SO_ACCEPTCONN,(char*)&listening,&size);
    if(!valid||!listening) {
        if(valid)closesocket(listener); // an open handle that no longer listens; a closed handle is never closed twice
        listener=INVALID_SOCKET;if(!replaceListener())return false;
    }
    acceptFailed=false;if(!startAcceptThread())return false;
    lifecycleEvent("accept-restarted");return true;
}
static void prune(uint64_t now=GetTickCount64()) {
    closeGoneUdpSockets();
    // A closed application socket can disappear from the owner table before its final FIN is captured.
    // Do not leave a relay and its connection counter alive indefinitely when that happens.
    std::set<Key> tcpSockets;bool tableValid=false;DWORD bytes=0;
    if(GetExtendedTcpTable(nullptr,&bytes,FALSE,AF_INET,TCP_TABLE_OWNER_PID_ALL,0)==ERROR_INSUFFICIENT_BUFFER){
        std::vector<uint8_t> data(bytes+4096);bytes=(DWORD)data.size();
        if(GetExtendedTcpTable(data.data(),&bytes,FALSE,AF_INET,TCP_TABLE_OWNER_PID_ALL,0)==NO_ERROR){tableValid=true;
            auto* table=(MIB_TCPTABLE_OWNER_PID*)data.data();for(DWORD i=0;i<table->dwNumEntries;i++){auto&r=table->table[i];
                if(r.dwState!=MIB_TCP_STATE_CLOSED&&r.dwState!=MIB_TCP_STATE_TIME_WAIT&&r.dwState!=MIB_TCP_STATE_DELETE_TCB)
                    tcpSockets.insert({r.dwLocalAddr,r.dwRemoteAddr,ntohs((u_short)r.dwLocalPort),ntohs((u_short)r.dwRemotePort),6});
            }
        }
    }
    if(tableValid)forgetClosedRelays(tcpSockets);
    std::vector<std::shared_ptr<Flow>> snapshot;
    {std::lock_guard lk(flowMutex);for(auto& [key,f]:flows)snapshot.push_back(f);}
    for(auto& f:snapshot) {
        if(f->alive&&!f->gatewayInterface&&f->key.protocol==6&&tableValid&&elapsedSince(now,f->opened)>1000&&!tcpSockets.count(f->key))f->close(SocketGone);
        const uint64_t idle=elapsedSince(now,f->last.load());
        // UDP: answered DNS lingers briefly (the worker itself ends it after 2 s; this is the
        // backstop). TCP with a live relay socket relies on keepalive and the owner table above.
        uint64_t limit=tcpIdleMs;
        if(f->key.protocol==17)limit=f->key.dp==53?(f->received.load()?dnsAnsweredBackstopMs:dnsUnansweredIdleMs):udpIdleMs;
        else if(f->client.load()!=INVALID_SOCKET)limit=tcpRelayIdleMs;
        if(f->alive&&(f->key.protocol==17||f->key.protocol==6)&&idle>limit){f->close(IdleExpired);f->closedAt=now;}
        if(!f->alive) {
            std::lock_guard lk(flowMutex);auto it=flows.find(f->key);
            if(it!=flows.end()&&it->second==f)flows.erase(it);
        }
    }
    // A replaced listener's port stays a relay port while live relays still use it.
    {std::set<uint16_t> relayPorts;for(const auto& f:snapshot)if(f->alive&&f->relay)relayPorts.insert(f->relay);
        if(!relayPorts.empty()){const uint16_t current=listenPort;std::lock_guard lk(listenerPortMutex);for(uint16_t port:relayPorts)if(port!=current)retiredListenerPorts[port]=now;}}
    {std::lock_guard lk(flowMutex);for(auto it=aliases.begin();it!=aliases.end();){
        if(!it->second->alive)it=aliases.erase(it);else ++it;
    }}
    {std::unique_lock lk(quarantineMutex);
        for(auto it=retiredTuples.begin();it!=retiredTuples.end();)if(now>it->second.expiry)it=retiredTuples.erase(it);else ++it;
        for(auto it=retiredAliases.begin();it!=retiredAliases.end();)if(now>it->second)it=retiredAliases.erase(it);else ++it;
        retiredTupleCount=retiredTuples.size();
    }
    {std::lock_guard lk(listenerPortMutex);for(auto it=retiredListenerPorts.begin();it!=retiredListenerPorts.end();)if(elapsedSince(now,it->second)>240000)it=retiredListenerPorts.erase(it);else ++it;}
}
static bool localCommunication(const uint8_t* packet,size_t length) {
    if(!packet||length<20)return false;
    size_t offset=0;uint8_t protocol=0;
    if((packet[0]>>4)==4){offset=(packet[0]&15)*4;if(offset<20||packet[16]!=127)return false;protocol=packet[9];}
    else if((packet[0]>>4)==6){
        if(length<48)return false;
        for(size_t i=24;i<39;i++)if(packet[i])return false;
        if(packet[39]!=1)return false;offset=40;protocol=packet[6];
    }else return false;
    return (protocol==6||protocol==17)&&offset+8<=length&&be16(packet+offset+2)!=53;
}
// Windows answers a datagram for a closed socket with an ICMP error to its sender. What the relay delivers carries the
// address of the server it speaks for, so that answer would leave from the real address, to a server that knows only the
// line. An error about a relayed conversation is dropped; under the global proxy so is every one to an outside address
// (a direct program loses nothing: its peer only learns a little later that the port is closed).
static bool relayErrorAnswer(const uint8_t* packet,size_t length) {
    if(!packet||length<20||(packet[0]>>4)!=4||packet[9]!=1)return false;
    const size_t ip=(packet[0]&15)*4;if(ip<20||ip+8>length)return false;
    const uint8_t type=packet[ip];if(type!=3&&type!=11&&type!=12)return false; // unreachable, time exceeded, parameter problem
    if(ip+8+20<=length) {
        const uint8_t* about=packet+ip+8;const size_t inner=(about[0]&15)*4;
        if((about[0]>>4)==4&&inner>=20&&ip+8+inner+4<=length&&(about[9]==6||about[9]==17)) {
            const Key key{word(about+16),word(about+12),be16(about+inner+2),be16(about+inner),about[9]};
            std::lock_guard lk(flowMutex);if(flows.count(key))return true;
        }
    }
    if(lan4(word(packet+16)))return false;
    std::shared_lock lk(stateMutex);return globalState!=0;
}
API int Core_RelayErrorForTest(const uint8_t* packet,uint32_t length){return relayErrorAnswer(packet,length)?1:0;}
API int Core_LocalCommunicationForTest(const uint8_t* packet,uint32_t length){return localCommunication(packet,length)?1:0;}
API int Core_GlobalBypassForTest(const uint8_t* packet,uint32_t length){return globalLanBypass(packet,length)?1:0;}
static void reverseTcp(Flow& f,std::span<uint8_t> p,WINDIVERT_ADDRESS& addr) {
    int offset=(p[0]&15)*4;memcpy(p.data()+12,&f.key.dst,4);memcpy(p.data()+16,&f.key.src,4);
    put16(p.data()+offset,f.key.dp);put16(p.data()+offset+2,f.key.sp);addr.Outbound=f.gatewayInterface?1:0;
    if(f.gatewayInterface){addr.Network.IfIdx=f.gatewayInterface;addr.Network.SubIfIdx=0;}
}
// Only unchanged packets enter this buffer; modified relay packets still get
// fresh checksums and immediate injection. Storage is reused across receive calls.
struct PassThroughBatch {
    std::vector<uint8_t> bytes;std::vector<WINDIVERT_ADDRESS> addresses;
    PassThroughBatch(){bytes.reserve(256*1024);addresses.reserve(64);}
    void append(std::span<uint8_t> p,WINDIVERT_ADDRESS addr) {
        if(expiredImpostor(p,addr))return;
        checksums(p,addr,false);bytes.insert(bytes.end(),p.begin(),p.end());addresses.push_back(addr);
    }
    bool flush() {
        if(addresses.empty())return true;std::lock_guard lk(sendMutex);
        if(divert==INVALID_HANDLE_VALUE)return false;
        uint64_t begin=qpcUs();bool ok=wdSendEx(divert,bytes.data(),(UINT)bytes.size(),nullptr,0,addresses.data(),(UINT)(addresses.size()*sizeof(WINDIVERT_ADDRESS)),nullptr)!=0;
        uint64_t elapsed=qpcUs()-begin;packetMetrics.sendUs+=elapsed;peak(packetMetrics.sendMaxUs,elapsed);
        bool fatal=!ok&&fatalSendError(GetLastError());
        // SendEx can partially inject before failing. Never replay the buffer:
        // continuing with the next receive avoids duplicate TCP/UDP delivery.
        bytes.clear();addresses.clear();return !fatal;
    }
};
static bool processPacket(std::span<uint8_t> p,WINDIVERT_ADDRESS addr,OwnerBatch& owners,PassThroughBatch* direct=nullptr) {
    UINT length=(UINT)p.size();if(length<20)return true;
    auto pass=[&](){if(direct)direct->append(p,addr);else inject(p,addr,false);};
    // Classify established TCP before consulting possibly vanished process/socket identities.
    // A terminated or unbound relay owns its tuple until TIME_WAIT quarantine expires.
    if((p[0]>>4)==4&&p[9]==6){
        const UINT off=(p[0]&15)*4;
        if(off>=20&&off+20<=length&&!(p[off+13]&2)){
            Key key{word(p.data()+12),word(p.data()+16),be16(p.data()+off),be16(p.data()+off+2),6};
            std::shared_ptr<Flow> existing;if(liveFlowCount.load()){std::lock_guard lk(flowMutex);auto it=flows.find(key);if(it!=flows.end())existing=it->second;}
            if(existing&&existing->alive&&stillBoundCached(*existing)){
                existing->last=GetTickCount64();memcpy(p.data()+12,&key.dst,4);memcpy(p.data()+16,&key.src,4);
                put16(p.data()+off,existing->alias);put16(p.data()+off+2,existing->relay);addr.Outbound=0;addr.Loopback=0;inject(p,addr);return true;
            }
            RetiredTuple retired{};
            if(existing||retiredTuple(key,retired)) {
                // The relay for this tuple is gone or no longer allowed. Decide by who owns the tuple now:
                // - the service itself (e.g. an upstream dial reusing the port): never dropped or reset;
                // - the relay's own process: data it still sends is answered with a reset, so it stops
                //   retransmitting into the void; pure ACK/FIN tails stay silently dropped;
                // - another live process identity reusing the tuple: forget the stale tuple and
                //   classify the packet normally below;
                // - unknown, ambiguous or exited owner: the fail-closed drop.
                const uint32_t relayPid=existing?existing->rule.pid:retired.pid;const uint64_t relayBirth=existing?existing->rule.created:retired.birth;
                // Fresh (per-batch) owner: the 250 ms tuple cache may still name the previous owner.
                uint64_t socketBirth=0;const uint32_t current=owner(key,socketBirth,true,&owners);
                if(current==GetCurrentProcessId()){pass();return true;}
                const uint64_t currentBirth=current&&current!=UINT32_MAX?created(current):0;
                const bool sameOwner=currentBirth&&current==relayPid&&currentBirth==relayBirth;
                if(!(currentBirth&&relayPid&&!sameOwner)){if(sameOwner&&hasTcpPayload(p))resetLocalTcp(p,addr);return true;}
                if(!existing)forgetTuple(key);
            }
        }
    }
    {std::shared_lock lk(stateMutex);
        bool managed=globalState||!guards.empty()||std::any_of(rules.begin(),rules.end(),[](const auto&r){return r.blocked!=2;});
        // Pure inventory/direct rules need no ownership or executable lookup. Keep
        // the listener return path active for the separate VMware gateway.
        bool listenerPacket=(p[0]>>4)==4&&length>=40&&p[9]==6&&(UINT)(p[0]&15)*4+20<=length&&relayPort(be16(p.data()+(p[0]&15)*4));
        if(!managed&&!listenerPacket){lk.unlock();pass();return true;}
    }
    // Emulator control/ADB and application IPC stay on loopback. DNS keeps the managed proxy/block policy.
    if(localCommunication(p.data(),p.size())){pass();return true;}
    if((p[0]>>4)==6) {
        if(length<40)return true;
        uint8_t protocol=p[6];int offset=40;
        while((protocol==0||protocol==43||protocol==60)&&offset+2<(int)length){int n=(p[offset+1]+1)*8;protocol=p[offset];offset+=n;}
        if((protocol!=6&&protocol!=17)||offset+8>(int)length) { // Unsupported IPv6 extensions fail closed while managing targets.
            std::shared_lock lk(stateMutex);if(!globalState&&rules.empty()&&guards.empty()){lk.unlock();pass();}return true;
        }
        uint32_t pid=owner6(p.data(),offset,protocol,&owners);if(!pid)return false;RouteRule r{};int action=policyAction(pid,created(pid),true,r,be16(p.data()+offset));
        if((r.reserved&2)&&globalLanBypass(p.data(),p.size())){pass();return true;}
        if(pid==UINT32_MAX||action==2){count(pid,0,0,length);return true;}
        pass();return true;
    }
    int ipLength=(p[0]&15)*4;if(ipLength<20||ipLength+8>(int)length)return true;
    uint8_t protocol=p[9];if(protocol!=6&&protocol!=17){if(!relayErrorAnswer(p.data(),p.size()))pass();return true;}
    // WinDivert normally reassembles at NETWORK; never forward unclassified fragments in managed mode.
    if(be16(p.data()+6)&0x3fff){std::shared_lock lk(stateMutex);if(!globalState&&rules.empty()&&guards.empty()){lk.unlock();pass();}return true;}
    Key key{word(p.data()+12),word(p.data()+16),be16(p.data()+ipLength),be16(p.data()+ipLength+2),protocol};
    if(gatewayDhcpResponse(key,addr.Network.IfIdx)){pass();return true;}
    if(protocol==6&&relayPort(key.sp)) {
        // A relay answers from the listener port its flow was redirected to (a replaced listener's
        // port remains a relay port while used). Nothing from a relay port is ever passed direct.
        std::shared_ptr<Flow> f;{std::lock_guard lk(flowMutex);auto it=aliases.find(key.dp);if(it!=aliases.end()){auto candidate=it->second;if(candidate->relay==key.sp&&(candidate->gatewayInterface?candidate->key.src==key.dst&&candidate->gatewayHost==key.src:candidate->key.dst==key.dst&&candidate->key.src==key.src))f=candidate;}}
        if(f){if(!stillBoundCached(*f)&&(ipLength+20>(int)length||!(p[ipLength+13]&5)))return true;reverseTcp(*f,p,addr);inject(p,addr);return true;}
        return true; // Never expose a relay's orphan packet through the service's direct exemption.
    }
    bool freshTcp=protocol==6&&ipLength+20<=(int)length&&(p[ipLength+13]&2);
    uint64_t socketBirth=0;uint32_t pid=owner(key,socketBirth,freshTcp,&owners);
    if(!pid)return false;
    if(pid==GetCurrentProcessId()){pass();return true;}
    RouteRule rule{};int action=policyAction(pid,created(pid),false,rule,key.sp);
    const bool relayed=freshTcp&&pid!=UINT32_MAX&&followRelayedClient(key,pid,action,rule,owners);
    if((rule.reserved&2)&&globalLanBypass(p.data(),p.size())){pass();return true;}
    if((rule.reserved&2)&&directDnsQuery(p.data(),p.size())){pass();return true;}
    if(pid==UINT32_MAX){count(pid,0,0,length);return true;}
    // A new direct connection on a quarantined tuple ends that tuple's relay history.
    if(action==0||action==3){if(freshTcp)forgetTuple(key);pass();return true;}
    if(action==2){count(pid,0,0,length);return true;}
    if((ntohl(key.dst)&0xf0000000)==0xe0000000||key.dst==INADDR_BROADCAST){count(pid,0,0,length);return true;}
    std::shared_ptr<Flow> f;bool fresh=false,capped=false,refused=false;
    {std::lock_guard lk(flowMutex);
        auto it=flows.find(key);
        if(it!=flows.end()){
            f=it->second;
            if(f->rule.pid!=rule.pid||f->rule.created!=rule.created||f->rule.proxy!=rule.proxy||f->socketCreated!=socketBirth||(!f->alive&&elapsedSince(GetTickCount64(),f->last.load())>1000)){
                f->close();if(f->alias){f->last=GetTickCount64();}flows.erase(it);f.reset();
            }
        }
        const bool unrelayable=!f&&protocol==6&&(ipLength+20>(int)length||!(p[ipLength+13]&2)); // existing TCP sessions must reconnect
        refused=!f&&!unrelayable&&stopping.load(); // Core_Stop is draining relays
        capped=!f&&!unrelayable&&!refused&&(liveFlowCount.load()>=maxLiveFlows||workers>=maxWorkers);
        if(!f&&!unrelayable&&!capped&&!refused){
            f=std::make_shared<Flow>();f->key=key;f->rule=rule;f->address=addr;f->socketCreated=socketBirth;f->relayed=relayed;
            if(routeOwner.first&&routeOwner.second){f->ownerPid=routeOwner.first;f->ownerBirth=routeOwner.second;}
            if(protocol==6){f->relay=listenPort;for(unsigned n=0;n<40000;n++){if(++nextAlias>60000)nextAlias=20000;if(!aliases.count(nextAlias)&&!aliasRetired(nextAlias)){f->alias=nextAlias;break;}}if(!f->alias)return true;aliases[f->alias]=f;}
            else f->wake=CreateEventW(nullptr,TRUE,FALSE,nullptr); // UDP doorbell; without it the worker polls every 20 ms
            flows[key]=f;trace(*f,Captured);fresh=true;
        }
        if(f)f->last=GetTickCount64();
    }
    if(!f) {
        if(capped){++packetMetrics.flowCapHits;rareEvent(flowCapLogged,"flow-cap");}
        if(capped||refused)count(pid,0,0,length);
        // A TCP session not relayed from its SYN can never be relayed, and a capped SYN must fail
        // fast: reset the application so it reconnects/fails now instead of after its own timeout.
        // This never forwards anything to the network and is never a direct fallback.
        if(protocol==6)resetLocalTcp(p,addr);
        return true;
    }
    if(!f->alive)return true;
    if(protocol==6){memcpy(p.data()+12,&key.dst,4);memcpy(p.data()+16,&key.src,4);put16(p.data()+ipLength,f->alias);put16(p.data()+ipLength+2,f->relay);addr.Outbound=0;addr.Loopback=0;inject(p,addr);}
    else {
        size_t udpLength=be16(p.data()+ipLength+4);if(udpLength<8||ipLength+udpLength>length)return true;
        enqueueDatagram(*f,p.data()+ipLength+8,p.data()+ipLength+udpLength,pid,rule.created,length);
        if(fresh&&!spawn([f](){udpWorker(f);})){rareEvent(spawnFailureLogged,"spawn-failed");f->close(UdpFailed,ERROR_NOT_ENOUGH_MEMORY);}
    }
    return true;
}
struct DeferredPacket { std::vector<uint8_t> bytes;WINDIVERT_ADDRESS address; };
static std::mutex retryMutex;
static std::condition_variable retryWake;
static std::deque<DeferredPacket> deferredPackets;
static void deferPacket(std::span<uint8_t> p,const WINDIVERT_ADDRESS& addr) {
    std::lock_guard lk(retryMutex);
    // Unknown ownership never bypasses a managed policy, even if retries overflow.
    ++packetMetrics.unknown;
    if(deferredPackets.size()<256){deferredPackets.push_back({{p.begin(),p.end()},addr});retryWake.notify_all();}else ++packetMetrics.overflow;
}
static void retryLoop() {
    tcpOwners.clear();
    while(active) {
        DeferredPacket packet;
        {std::unique_lock lk(retryMutex);retryWake.wait(lk,[]{return !active||!deferredPackets.empty();});
            if(!active)break;packet=std::move(deferredPackets.front());deferredPackets.pop_front();}
        for(int attempt=0;attempt<3&&active;attempt++) {
            {std::unique_lock lk(retryMutex);if(retryWake.wait_for(lk,std::chrono::milliseconds(1),[]{return !active;}))break;}
            OwnerBatch fresh;if(processPacket(packet.bytes,packet.address,fresh))break;
        }
    }
}
// Also a connection that no program owns any more.
static bool connectionOnPort(uint16_t port) {
    DWORD size=0;std::vector<uint8_t> data;DWORD rc=ERROR_INSUFFICIENT_BUFFER;
    for(int i=0;i<3&&rc==ERROR_INSUFFICIENT_BUFFER;i++){if(size)size+=4096;data.resize(size);rc=GetExtendedTcpTable(size?data.data():nullptr,&size,FALSE,AF_INET,TCP_TABLE_OWNER_PID_ALL,0);}
    if(rc!=NO_ERROR||data.empty())return true;const auto* t=(const MIB_TCPTABLE_OWNER_PID*)data.data();
    for(DWORD i=0;i<t->dwNumEntries;i++)if(ntohs((u_short)t->table[i].dwLocalPort)==port)return true;
    return false;
}
static void pruneLoop() {
    while(active) {
        {std::unique_lock lk(retryMutex);if(retryWake.wait_for(lk,std::chrono::seconds(1),[]{return !active;}))break;}
        if(active){prune();saveTelemetry();sandboxFirewall::guardPrune(connectionOnPort);}
    }
}
static void captureLoop() {
    tcpOwners.clear();
    std::vector<uint8_t> packets(256*1024);std::array<WINDIVERT_ADDRESS,64> addresses;PassThroughBatch direct;
    while(active) {
        UINT length=0,addrLength=(UINT)sizeof(addresses);
        if(!wdRecvEx(divert,packets.data(),(UINT)packets.size(),&length,0,addresses.data(),&addrLength,nullptr)){
            if(active){lastError=GetLastError();markCaptureFailed();}break;
        }
        OwnerBatch owners;void* current=packets.data();UINT remaining=length;
        ++packetMetrics.batches;
        for(UINT i=0;i<addrLength/sizeof(WINDIVERT_ADDRESS)&&remaining;i++) {
            void* next=nullptr;UINT nextLength=0;
            if(!wdParsePacket(current,remaining,nullptr,nullptr,nullptr,nullptr,nullptr,nullptr,nullptr,nullptr,nullptr,&next,&nextLength)||nextLength>=remaining){
                ++packetMetrics.parseErrors;lastError=ERROR_INVALID_DATA;
                // Only a bounded IP length can locate the next address/packet pair after a parser rejection.
                const auto* bad=(const uint8_t*)current;UINT skip=remaining>=20&&(bad[0]>>4)==4?be16(bad+2):remaining>=40&&(bad[0]>>4)==6?40+be16(bad+4):0;
                if(skip<20||skip>remaining)break;
                current=(uint8_t*)current+skip;remaining-=skip;continue;
            }
            std::span<uint8_t> p((uint8_t*)current,remaining-nextLength);
            ++packetMetrics.packets;packetMetrics.bytes+=p.size();packetMetrics.impostor+=addresses[i].Impostor;packetMetrics.loopback+=addresses[i].Loopback;
            if((p[0]>>4)==4&&p.size()>=20&&p[9]==1)++packetMetrics.icmp;
            LARGE_INTEGER clock,frequency;QueryPerformanceCounter(&clock);QueryPerformanceFrequency(&frequency);
            if(addresses[i].Timestamp>0&&clock.QuadPart>=addresses[i].Timestamp){uint64_t age=(clock.QuadPart-addresses[i].Timestamp)*1000000/frequency.QuadPart;packetMetrics.ageUs+=age;++packetMetrics.ageSamples;peak(packetMetrics.ageMaxUs,age);}
            uint64_t begin=qpcUs();
            if(!processPacket(p,addresses[i],owners,&direct))deferPacket(p,addresses[i]);
            uint64_t elapsed=qpcUs()-begin;packetMetrics.classifyUs+=elapsed;peak(packetMetrics.classifyMaxUs,elapsed);
            current=next;remaining=nextLength;
        }
        if(!direct.flush()){markCaptureFailed();break;}
    }
}

#include "VmwareGateway.h"

API int Core_SetProxy(uint32_t id,const char* host,uint16_t port,const char* user,const char* password) {
    if(!id||!host||strlen(host)>253||!port||!user||!password||strlen(user)>255||strlen(password)>255)return 0;
    PROXY_CONFIG cfg{};cfg.config_id=id;cfg.type=PROXY_TYPE_SOCKS5;strcpy_s(cfg.host,host);cfg.port=port;strcpy_s(cfg.username,user);strcpy_s(cfg.password,password);
    std::unique_lock lk(stateMutex);profiles[id]=cfg;bumpPolicy();return 1;
}
static int replacePolicy(const RouteRule* entries,uint32_t countRules,const wchar_t* paths,bool replaceGuards,uint32_t nextGlobal=0,uint32_t nextState=0,uint32_t bypassLan=1,
    uint32_t bypassRemote=0,const wchar_t* images=nullptr,uint32_t nextRdpPid=0,uint64_t nextRdpCreated=0,uint32_t nextRdpPort=0) {
    if(countRules>1024||(!entries&&countRules))return 0;
    if(nextState>2||bypassLan>1||bypassRemote>1||nextRdpPort>65535||(nextState&&!nextGlobal)||(nextRdpPid&&(!nextRdpCreated||!nextRdpPort)))return 0;
    std::vector<RouteRule> next;
    if(countRules)next.assign(entries,entries+countRules);
    std::sort(next.begin(),next.end(),[](const RouteRule&a,const RouteRule&b){return std::make_pair(a.pid,a.created)<std::make_pair(b.pid,b.created);});
    for(size_t i=0;i<next.size();i++)if(!next[i].pid||!next[i].created||next[i].blocked>3||(next[i].reserved&~13u)||(i&&next[i-1].pid==next[i].pid&&next[i-1].created==next[i].created))return 0;
    std::vector<std::wstring> nextGuards;if(replaceGuards&&paths)for(auto p=paths;*p;p+=wcslen(p)+1)nextGuards.emplace_back(p);
    std::vector<std::wstring> nextImages;if(images)for(auto p=images;*p;p+=wcslen(p)+1){
        size_t length=wcslen(p);if(length<5||length>1024||nextImages.size()>=128||wcspbrk(p,L"*?\r\n")||_wcsicmp(p+length-4,L".exe")!=0)return 0;
        if(wcspbrk(p,L"\\/")&&!(length>3&&p[1]==L':'&&(p[2]==L'\\'||p[2]==L'/')))return 0;
        nextImages.emplace_back(p);
    }
    {std::unique_lock lk(stateMutex);
        if(nextState==1){auto it=profiles.find(nextGlobal);IN_ADDR ip{};if(it==profiles.end()||InetPtonA(AF_INET,it->second.host,&ip)!=1)return 0;}
        bool sameRules=rules.size()==next.size()&&std::equal(rules.begin(),rules.end(),next.begin(),[](const auto&a,const auto&b){return a.pid==b.pid&&a.created==b.created&&a.proxy==b.proxy&&a.blocked==b.blocked&&a.reserved==b.reserved;});
        if(sameRules&&(!replaceGuards||guards==nextGuards)&&globalProxy==nextGlobal&&globalState==nextState&&globalBypassLan==(bypassLan!=0)&&
            globalBypassRemote==(bypassRemote!=0)&&remoteImages==nextImages&&rdpPid==nextRdpPid&&rdpCreated==nextRdpCreated&&rdpPort==nextRdpPort)return 1;
        unrelatedProcesses.clear();
        if(replaceGuards&&guards!=nextGuards)guardResults.clear();
        rules=std::move(next);if(replaceGuards){guards.swap(nextGuards);rebuildSandboxBoxes();}globalProxy=nextGlobal;globalState=nextState;globalBypassLan=bypassLan!=0;
        updateProcessJobs();
        for(const auto& r:rules)if(r.reserved&1) {
            auto key=std::make_pair(r.pid,r.created);
            if(processJobs.find(key)!=processJobs.end())continue;
            if(processLifetimes.find(key)!=processLifetimes.end())continue;
            HANDLE p=OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION,FALSE,r.pid);FILETIME c,e,k,u;
            if(p&&GetProcessTimes(p,&c,&e,&k,&u)&&(((uint64_t)c.dwHighDateTime<<32)|c.dwLowDateTime)==r.created)
                processLifetimes[key]={p,0};
            else if(p)CloseHandle(p);
        }
        for(auto it=processLifetimes.begin();it!=processLifetimes.end();) {
            bool keep=processJobs.find(it->first)==processJobs.end()&&std::any_of(rules.begin(),rules.end(),[&](const auto&r){return r.pid==it->first.first&&r.created==it->first.second&&(r.reserved&1);});
            if(!keep){if(it->second.handle)CloseHandle(it->second.handle);it=processLifetimes.erase(it);}
            else {auto& lifetime=it->second;if(lifetime.handle){FILETIME c,e,k,u;if(GetProcessTimes(lifetime.handle,&c,&e,&k,&u))lifetime.exited=((uint64_t)e.dwHighDateTime<<32)|e.dwLowDateTime;
                if(lifetime.exited){CloseHandle(lifetime.handle);lifetime.handle=nullptr;}}++it;}
        }
        if(remoteImages!=nextImages||globalBypassRemote!=(bypassRemote!=0))++remoteGeneration;
        remoteImages=std::move(nextImages);globalBypassRemote=bypassRemote!=0;rdpPid=nextRdpPid;rdpCreated=nextRdpCreated;rdpPort=nextRdpPort;
        for(auto it=descendants.begin();it!=descendants.end();) {
            bool keep=std::any_of(rules.begin(),rules.end(),[&](const auto&r){return r.pid==it->second.first&&r.created==it->second.second&&(r.reserved&1);});
            if(!keep||birthOf(it->first.first)!=it->first.second)it=descendants.erase(it);else ++it;
        }
        bumpPolicy();
    }
    std::lock_guard lk(flowMutex);for(auto& [key,f]:flows)if(!stillBound(*f))f->close(PolicyClosed);
    return 1;
}
API int Core_ReplaceRules(const RouteRule* entries,uint32_t countRules){return replacePolicy(entries,countRules,nullptr,false);}
API int Core_ReplacePolicy(const RouteRule* entries,uint32_t countRules,const wchar_t* paths){return replacePolicy(entries,countRules,paths,true);}
API int Core_ReplacePolicyEx(const RouteRule* entries,uint32_t countRules,const wchar_t* paths,uint32_t proxy,uint32_t state,uint32_t bypassLan){return replacePolicy(entries,countRules,paths,true,proxy,state,bypassLan);}
API int Core_ReplacePolicyEx2(const RouteRule* entries,uint32_t countRules,const wchar_t* paths,uint32_t proxy,uint32_t state,uint32_t bypassLan,uint32_t bypassRemote,const wchar_t* images,uint32_t remotePid,uint64_t remoteCreated,uint32_t remotePort){return replacePolicy(entries,countRules,paths,true,proxy,state,bypassLan,bypassRemote,images,remotePid,remoteCreated,remotePort);}
API uint32_t Core_GetDescendants(uint32_t pid,uint64_t birth,RouteRule* output,uint32_t capacity){
    if(!output||!capacity)return 0;releaseUnusedProcesses();capacity=(std::min)(capacity,1024u);std::unique_lock lk(stateMutex);uint32_t n=0;
    bool followed=std::any_of(rules.begin(),rules.end(),[&](const auto&r){return r.pid==pid&&r.created==birth&&(r.reserved&1);});
    if(followed)for(const auto& child:jobMembers(pid,birth))if(descendants.size()<4096)descendants.try_emplace(child,std::make_pair(pid,birth));
    for(const auto& [child,parent]:descendants)if(parent==std::make_pair(pid,birth)&&birthOf(child.first)==child.second&&n<capacity)output[n++]={child.first,0,child.second,0,0};return n;
}
API int Core_ProcessHandoffMode(uint32_t pid,uint64_t birth){std::shared_lock lk(stateMutex);return processJobs.find({pid,birth})!=processJobs.end()?2:processLifetimes.find({pid,birth})!=processLifetimes.end()?1:0;}
API int Core_SetOwner(const wchar_t* sid){PSID parsed=nullptr;if(!ConvertStringSidToSidW(sid,&parsed))return 0;DWORD size=GetLengthSid(parsed);std::unique_lock lk(stateMutex);ownerSid.assign((uint8_t*)parsed,(uint8_t*)parsed+size);unrelatedProcesses.clear();guardResults.clear();bumpPolicy();LocalFree(parsed);return 1;}
API int Core_RouteForTest(uint32_t pid,uint64_t birth,int ipv6,uint32_t* proxy) {RouteRule r{};int action=policyAction(pid,birth,ipv6!=0,r);if(proxy)*proxy=r.proxy;return action;}
API int Core_RoutePacketForTest(uint32_t pid,uint64_t birth,int ipv6,uint16_t localPort,uint32_t* proxy) {RouteRule r{};int action=policyAction(pid,birth,ipv6!=0,r,localPort);if(proxy)*proxy=r.proxy;return action;}
API int Core_SupportsSandboxGuards(){return 1;}
API int Core_SupportsP0RoutingSafety(){return 1;}
API int Core_CheckSandboxIdentity(){return checkSandboxDriver();}
API void Core_SandboxIdentityDetail(wchar_t* buffer,int capacity){if(!buffer||capacity<1)return;std::lock_guard lk(sandboxHealthMutex);wcsncpy_s(buffer,capacity,sandboxDriverDetail.c_str(),_TRUNCATE);}
API int Core_SandboxIdentityState(){return sandboxIdentityState;}
API void Core_ClearGuards(){std::unique_lock lk(stateMutex);guards.clear();rebuildSandboxBoxes();guardResults.clear();bumpPolicy();}
API void Core_AddGuard(const wchar_t* path){if(!path)return;std::unique_lock lk(stateMutex);for(const auto& g:guards)if(_wcsicmp(g.c_str(),path)==0)return;guards.emplace_back(path);rebuildSandboxBoxes();guardResults.clear();bumpPolicy();}
API void Core_SetGuards(const wchar_t* paths){std::vector<std::wstring> next;if(paths){for(auto p=paths;*p;p+=wcslen(p)+1)next.emplace_back(p);}std::unique_lock lk(stateMutex);if(guards!=next){guards.swap(next);rebuildSandboxBoxes();guardResults.clear();bumpPolicy();}}
API void Core_GetTraffic(uint32_t pid,Traffic* output){if(!output)return;*output={};std::shared_lock lk(stateMutex);for(const auto& [key,t]:traffic)if(key.first==pid){output->sent+=t.sent;output->received+=t.received;output->dropped+=t.dropped;}}
API void Core_GetProcessStats(uint32_t pid,uint64_t birth,Traffic* output,uint32_t* tcp,uint32_t* udp){
    if(output){std::shared_lock lk(stateMutex);auto it=traffic.find({pid,birth});*output=it==traffic.end()?Traffic{}:it->second;}
    uint32_t t=0,u=0;{std::lock_guard lk(flowMutex);for(const auto& [key,f]:flows)if(f->alive&&f->connected&&(f->ownerPid?f->ownerPid:f->rule.pid)==pid&&(f->ownerPid?f->ownerBirth:f->rule.created)==birth){if(key.protocol==6)++t;else if(key.protocol==17)++u;}}
    if(tcp)*tcp=t;if(udp)*udp=u;
}
API uint32_t Core_GetFlowEvents(FlowEvent* output,uint32_t capacity){
    if(!output||!capacity)return 0;capacity=(std::min)(capacity,1024u);std::lock_guard lk(eventMutex);
    uint32_t n=(uint32_t)(std::min)((size_t)capacity,events.size());std::copy(events.end()-n,events.end(),output);return n;
}
API uint32_t Core_LastError(){return lastError;}
// Healthy only while capture works and new proxied TCP connections are still accepted.
// A failed accept loop is restarted by Core_ReplaceCapture (the service's recovery path).
API int Core_IsRunning(){return active&&!captureFailed&&!acceptFailed;}
// Proxied flows still alive. The service stops an idle capture only when none remain.
API uint32_t Core_LiveFlows(){return liveFlowCount.load();}
// Milliseconds since this node last delivered anything on a connection that is still open; UINT32_MAX without one.
// A line that delivers data needs no separate check.
API uint32_t Core_ProxyHeardMs(uint32_t proxy){
    uint64_t heard=0;{std::lock_guard lk(flowMutex);for(const auto& [key,f]:flows)if(f->alive&&f->rule.proxy==proxy)heard=(std::max)(heard,f->heard.load());}
    return heard?(uint32_t)(std::min)(elapsedSince(GetTickCount64(),heard),(uint64_t)UINT32_MAX-1):UINT32_MAX;
}
// The host's own DHCP client stays out of capture. Reinjected from user mode, its broadcasts from
// 0.0.0.0 never got an address back, so a lost lease stayed lost until xa sk5 was closed. Only
// client-to-server packets that stay on the local network are left out (broadcast, unspecified
// source, private or link-local server, DHCPv6 relay multicast). Port 67/68 to an internet host is
// still captured, so binding those ports is no way around the proxy. Server replies (67 to 68, the
// VMware gateway) are still captured. WinDivert 2.2 cannot negate a group with "!(...)"; the
// "(X? false: true)" ternary is its form of "not X".
static const char captureFilter[]=
    "outbound and (ip or ipv6) and (("
        "(ip and udp.SrcPort == 68 and udp.DstPort == 67 and ("
            "ip.SrcAddr == 0.0.0.0 or ip.DstAddr == 255.255.255.255"
            " or (ip.DstAddr >= 10.0.0.0 and ip.DstAddr <= 10.255.255.255)"
            " or (ip.DstAddr >= 172.16.0.0 and ip.DstAddr <= 172.31.255.255)"
            " or (ip.DstAddr >= 192.168.0.0 and ip.DstAddr <= 192.168.255.255)"
            " or (ip.DstAddr >= 169.254.0.0 and ip.DstAddr <= 169.254.255.255)))"
        " or (ipv6 and udp.SrcPort == 546 and udp.DstPort == 547 and ("
            "ipv6.DstAddr == ff02::1:2"
            " or (ipv6.DstAddr >= fe80:: and ipv6.DstAddr <= febf:ffff:ffff:ffff:ffff:ffff:ffff:ffff)))"
    ")? false: true)";
static INT16 capturePriority=100;
static bool replaceCaptureHandle() { // lifecycleMutex is held, captureFailed is set
    if(DWORD error=sandboxFirewall::withdraw()){lastError=error;return false;}
    // WinDivert higher numeric priorities receive first. Both handles exist
    // throughout the transition; the replacement queues until the old reader ends.
    INT16 nextPriority=capturePriority==100?101:100;
    HANDLE replacement=wdOpen(captureFilter,WINDIVERT_LAYER_NETWORK,nextPriority,0);
    if(replacement==INVALID_HANDLE_VALUE){lastError=GetLastError();return false;}
    HANDLE old=divert;
    wdShutdown(old,WINDIVERT_SHUTDOWN_RECV);
    if(captureThread.joinable())captureThread.join();
    {std::lock_guard send(sendMutex);divert=replacement;wdClose(old);capturePriority=nextPriority;}
    captureFailed=false;
    try { captureThread=std::thread([](){try{captureLoop();}catch(...){lastError=ERROR_UNHANDLED_EXCEPTION;markCaptureFailed();}}); }
    catch(...){markCaptureFailed();lastError=ERROR_NOT_ENOUGH_MEMORY;return false;} // Keep replacement intercepting.
    lifecycleEvent("capture-replaced");return true;
}
#include "VpnCapture.h"
static bool deliverDatagram(Flow& f,const uint8_t* payload,size_t length) {
    if(f.tunnel)return vpn::datagramToProgram(f.key.dst,f.key.dp,f.key.src,f.key.sp,payload,length);
    std::vector<uint8_t> response(28+length);response[0]=0x45;put16(response.data()+2,(uint16_t)response.size());response[8]=64;response[9]=17;
    memcpy(response.data()+12,&f.key.dst,4);memcpy(response.data()+16,&f.key.src,4);
    put16(response.data()+20,f.key.dp);put16(response.data()+22,f.key.sp);put16(response.data()+24,(uint16_t)(8+length));memcpy(response.data()+28,payload,length);
    auto addr=f.address;addr.Outbound=f.gatewayInterface?1:0;addr.Loopback=0;addr.Impostor=0;
    if(f.gatewayInterface){addr.Layer=WINDIVERT_LAYER_NETWORK;addr.Network.IfIdx=f.gatewayInterface;addr.Network.SubIfIdx=0;}
    return inject(response,addr);
}
// The service's recovery call. Capture and the accept loop recover independently: an accept or
// listener problem never keeps a failed capture handle in place, and vice versa. A dead listener
// is replaced, so success means Core_IsRunning is healthy again.
API int Core_ReplaceCapture(){
    std::lock_guard lifecycle(lifecycleMutex);
    // An adapter that is gone needs a new one with a new address for the listener: the service stops and starts again.
    if(vpn::running)return active&&!captureFailed&&(!acceptFailed||restartAccept())?1:0;
    if(!active||!wdOpen||!wdClose||!wdShutdown){lastError=ERROR_INVALID_STATE;return 0;}
    bool healthy=true;
    if(captureFailed&&!replaceCaptureHandle())healthy=false;
    if(acceptFailed&&!restartAccept())healthy=false;
    return healthy?1:0;
}
API int Core_Start(const wchar_t* libraryPath) {
    std::lock_guard lifecycle(lifecycleMutex);if(active)return !vpn::running&&Core_IsRunning();
    lastError=0;captureFailed=false;acceptFailed=false;stopping=false;if(!queryProcessInfo()){lastError=ERROR_PROC_NOT_FOUND;return 0;}
    WSADATA ws{};int startup=WSAStartup(MAKEWORD(2,2),&ws);if(startup){lastError=startup;return 0;}
    auto failed=[&](){if(listener!=INVALID_SOCKET){closesocket(listener);listener=INVALID_SOCKET;}if(driverLibrary){FreeLibrary(driverLibrary);driverLibrary=nullptr;}WSACleanup();return 0;};
    driverLibrary=LoadLibraryExW(libraryPath,nullptr,LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR|LOAD_LIBRARY_SEARCH_SYSTEM32);
    if(!driverLibrary){lastError=GetLastError();return failed();}
#define LOAD(name) wd##name=(decltype(wd##name))GetProcAddress(driverLibrary,"WinDivert" #name);if(!wd##name){lastError=ERROR_PROC_NOT_FOUND;return failed();}
    LOAD(Open) LOAD(Recv) LOAD(RecvEx) LOAD(Send) LOAD(SendEx) LOAD(Close) LOAD(Shutdown)
#undef LOAD
    wdChecksums=(decltype(wdChecksums))GetProcAddress(driverLibrary,"WinDivertHelperCalcChecksums");if(!wdChecksums){lastError=ERROR_PROC_NOT_FOUND;return failed();}
    wdParsePacket=(decltype(wdParsePacket))GetProcAddress(driverLibrary,"WinDivertHelperParsePacket");if(!wdParsePacket){lastError=ERROR_PROC_NOT_FOUND;return failed();}
    listener=socket(AF_INET,SOCK_STREAM,IPPROTO_TCP);sockaddr_in local{};local.sin_family=AF_INET;local.sin_addr.s_addr=INADDR_ANY;
    if(bind(listener,(sockaddr*)&local,sizeof(local))||listen(listener,SOMAXCONN)){lastError=WSAGetLastError();return failed();}
    u_long nonblocking=1;if(ioctlsocket(listener,FIONBIO,&nonblocking)){lastError=WSAGetLastError();return failed();}
    int len=sizeof(local);getsockname(listener,(sockaddr*)&local,&len);sandboxFirewall::guardRelay(ntohs(local.sin_port));listenPort=ntohs(local.sin_port);
    divert=wdOpen(captureFilter,WINDIVERT_LAYER_NETWORK,100,0);
    capturePriority=100;
    if(divert==INVALID_HANDLE_VALUE){lastError=GetLastError();return failed();}
    {std::lock_guard lk(retryMutex);deferredPackets.clear();}
    auto safe=[](auto task,bool capture=false){return std::thread([task,capture](){try{task();}catch(...){lastError=ERROR_UNHANDLED_EXCEPTION;if(capture)markCaptureFailed();}});};
    startTelemetry();active=true;captureThread=safe(captureLoop,true);startAcceptThread();pruneThread=safe(pruneLoop);retryThread=safe(retryLoop);lifecycleEvent("started");return 1;
}
// Which other programs have the packet driver open, as the driver itself lists them: its own way to ask, no program is
// opened or searched. Stopping it under them would keep it from being opened again until the last of them has ended.
// -1 when it cannot be told. A driver that is not loaded is not loaded for the question.
API int Core_DriverUsers(const wchar_t* libraryPath,uint32_t* pids,uint32_t capacity) {
    HMODULE library=LoadLibraryExW(libraryPath,nullptr,LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR|LOAD_LIBRARY_SEARCH_SYSTEM32);if(!library)return -1;
    const auto open=(decltype(wdOpen))GetProcAddress(library,"WinDivertOpen");const auto receive=(decltype(wdRecv))GetProcAddress(library,"WinDivertRecv");
    const auto shutdown=(decltype(wdShutdown))GetProcAddress(library,"WinDivertShutdown");const auto close=(decltype(wdClose))GetProcAddress(library,"WinDivertClose");
    std::vector<uint32_t> users;bool told=false;
    if(open&&receive&&shutdown&&close) {
        const HANDLE handle=open("true",WINDIVERT_LAYER_REFLECT,0,WINDIVERT_FLAG_SNIFF|WINDIVERT_FLAG_RECV_ONLY|WINDIVERT_FLAG_NO_INSTALL);
        if(handle!=INVALID_HANDLE_VALUE) {
            // The handles open now are queued first. With the queue ended at once, reading stops after them.
            std::vector<uint8_t> data(65535);WINDIVERT_ADDRESS event{};UINT size=0;told=shutdown(handle,WINDIVERT_SHUTDOWN_RECV)!=0;
            while(told&&receive(handle,data.data(),(UINT)data.size(),&size,&event))
                if(event.Event==WINDIVERT_EVENT_REFLECT_OPEN&&event.Reflect.ProcessId!=GetCurrentProcessId()&&std::find(users.begin(),users.end(),event.Reflect.ProcessId)==users.end())users.push_back(event.Reflect.ProcessId);
            close(handle);
        }
    }
    FreeLibrary(library);if(!told)return -1;
    for(uint32_t i=0;pids&&i<capacity&&i<users.size();i++)pids[i]=users[i];return (int)users.size();
}
// ---- VPN mode: instead of Core_Start, never next to it. WinDivert is not loaded. ----
API int Core_VpnSupported(){return 1;}
API int Core_VpnStart(const wchar_t* libraryPath) {
    std::lock_guard lifecycle(lifecycleMutex);if(active)return vpn::running&&Core_IsRunning();
    lastError=0;captureFailed=false;acceptFailed=false;stopping=false;
    WSADATA ws{};if(const int startup=WSAStartup(MAKEWORD(2,2),&ws)){lastError=startup;return 0;}
    if(!vpn::load(libraryPath)){WSACleanup();return 0;}
    {std::lock_guard lk(vpn::routeMutex);vpn::removeLanRoutesLocked();} // of a run that was killed
    vpn::running=true;startTelemetry();
    if(!vpn::openAdapter()){
        const uint32_t error=lastError;vpn::closeAdapter();if(listener!=INVALID_SOCKET){closesocket(listener);listener=INVALID_SOCKET;}
        vpn::running=false;vpn::unload();WSACleanup();lastError=error?error:ERROR_GEN_FAILURE;return 0;}
    {std::lock_guard lk(retryMutex);deferredPackets.clear();}
    active=true;vpn::startThreads();startAcceptThread();
    pruneThread=std::thread([](){try{pruneLoop();}catch(...){lastError=ERROR_UNHANDLED_EXCEPTION;}});lifecycleEvent("vpn-started");return 1;
}
// The last step of the start and the first of the end: from here programs use the adapter. The guard comes before it.
API int Core_VpnRoute(int on,int lanDirect) {
    std::lock_guard lifecycle(lifecycleMutex);if(!active||!vpn::running||(on&&captureFailed)){lastError=ERROR_INVALID_STATE;return 0;}
    const bool changed=vpn::routed!=(on!=0);vpn::lanDirect=lanDirect!=0;
    if(const DWORD rc=vpn::setRoutes(on!=0);rc!=NO_ERROR){lastError=rc;return 0;}
    if(!changed)return 1;
    vpn::flushResolverCache();lifecycleEvent(on?"vpn-routed":"vpn-unrouted");return 1;
}
API int Core_VpnRunning(){return vpn::running&&active?1:0;}
// The interface a socket of this process has to use for a destination: 0 while Windows may choose, UINT32_MAX without any.
API uint32_t Core_VpnInterfaceFor(uint32_t destination) {
    if(!vpn::running||(ntohl(destination)>>24)==127)return 0;
    const uint32_t index=vpn::outsideInterface(destination);return index?index:UINT32_MAX;
}
// Routes a killed run left on a real interface. The adapter and its own routes end with the process.
API void Core_VpnCleanup(){if(vpn::running)return;std::lock_guard lk(vpn::routeMutex);vpn::removeLanRoutesLocked();}
// The image Windows names for a process number, without opening the process.
API int Core_ProgramPath(uint32_t pid,wchar_t* buffer,int capacity){if(!buffer||capacity<1)return 0;const auto path=vpn::programPath(pid);wcsncpy_s(buffer,capacity,path.c_str(),_TRUNCATE);return path.empty()?0:1;}
API int Core_VpnMessages(wchar_t* buffer,int capacity) {
    if(!buffer||capacity<1)return 0;std::wstring all;{std::lock_guard lk(vpn::messageMutex);for(const auto& m:vpn::messages)all+=m+L"\n";}
    wcsncpy_s(buffer,capacity,all.c_str(),_TRUNCATE);return (int)all.size();
}
API int Core_VpnInspect(uint64_t* values,uint32_t capacity) {
    if(!values||capacity<14)return 0;NET_LUID luid{};luid.Value=vpn::adapterLuid;NET_IFINDEX index=0;if(luid.Value)ConvertInterfaceLuidToIndex(&luid,&index);auto& m=vpn::metrics;
    size_t direct;{std::lock_guard lk(vpn::directMutex);direct=vpn::directPorts.size();}
    const uint64_t all[14]={vpn::running,vpn::routed,vpn::address,index,vpn::outsideInterface(inet_addr("1.1.1.1")),m.read,m.written,m.writeFailures,m.fragments,m.resets,m.held,m.direct,vpn::dnsOverTcpAnswers,direct};
    memcpy(values,all,sizeof(all));return 14;
}
// The service may have to end while the core still blocks, when a sandbox cannot be closed. Windows has ended these
// threads by then; destroying them as still running would turn that exit into a crash. Declared after all of them.
struct ThreadsAtExit { ~ThreadsAtExit(){for(auto* t:{&captureThread,&acceptThread,&pruneThread,&retryThread,&gatewayForwardThread,&gatewayInboundThread,&vpn::networkThread})if(t->joinable())t->detach();} };
static ThreadsAtExit threadsAtExit;
API void Core_Stop() {
    if(DWORD error=sandboxFirewall::withdraw()){lastError=error;return;}
    lifecycleEvent("stop-requested");
    std::lock_guard lifecycle(lifecycleMutex);stopGateway();if(!active)return;
    // Workers own their sockets and send the relay listener's final RST/FIN when they release them.
    // Let them finish while capture still diverts, so those packets are translated back to the
    // application (or held and dropped) and never reach the real interface after RECV shutdown.
    // No new flow or worker is admitted meanwhile; host traffic keeps flowing.
    stopping=true;
    if(vpn::running){vpn::setRoutes(false);vpn::closeDirectPorts();} // programs return to the real interface first; whether it lets them is the guard's business
    {std::lock_guard lk(flowMutex);for(auto& [k,f]:flows)f->close(EngineStopped);}
    lifecycleEvent("drain-relays");for(int i=0;workers&&i<500;i++)Sleep(10);
    active=false;
    {std::lock_guard lk(listenerPortMutex);if(const uint16_t port=listenPort)retiredListenerPorts[port]=GetTickCount64();}
    closesocket(listener);listener=INVALID_SOCKET;
    {std::lock_guard lk(flowMutex);for(auto& [k,f]:flows)f->close(EngineStopped);}
    sandboxFirewall::guardWithdraw(); // normally cleared before; from here on nothing would hold direct packets
    if(vpn::running)vpn::closeAdapter();else wdShutdown(divert,WINDIVERT_SHUTDOWN_RECV);
    retryWake.notify_all();
    lifecycleEvent("join-capture");if(captureThread.joinable())captureThread.join();lifecycleEvent("join-listener");if(acceptThread.joinable())acceptThread.join();
    if(pruneThread.joinable())pruneThread.join();if(retryThread.joinable())retryThread.join();
    saveTelemetry();telemetryPath.clear();
    {std::lock_guard lk(retryMutex);deferredPackets.clear();}
    while(workers)Sleep(10);
    if(vpn::running){vpn::running=false;vpn::unload();vpn::flushResolverCache();WSACleanup();stopping=false;lifecycleEvent("vpn-stopped");return;}
    {std::lock_guard lk(sendMutex);wdClose(divert);divert=INVALID_HANDLE_VALUE;}
    // Preserve closed tuple/alias quarantine across an in-process restart.
    if(driverLibrary){FreeLibrary(driverLibrary);driverLibrary=nullptr;}WSACleanup();
    stopping=false;lifecycleEvent("stopped");
}
API int Core_Connect(SOCKET socket,const char* destination,uint16_t port,const char* user,const char* password) {
    if(!destination||!user||!password||strlen(user)>255||strlen(password)>255)return -1;
    PROXY_CONFIG cfg{};strcpy_s(cfg.username,user);strcpy_s(cfg.password,password);
    // An address is asked for in the same form a relayed program uses, so that both get the same answer.
    int reply=-1;in_addr address{};const bool literal=inet_pton(AF_INET,destination,&address)==1;WSASetLastError(0);
    const int result=literal?socks5_connect_reply(socket,address.s_addr,port,&cfg,&reply):socks5_connect_domain_reply(socket,destination,port,&cfg,&reply);
    const int error=WSAGetLastError();SecureZeroMemory(&cfg,sizeof(cfg));
    // Positive: the line's RFC 1928 answer. -2: none in time. -1: closed, wrong credentials or an answer that makes no sense.
    return !result?0:reply>0?reply:error==WSAETIMEDOUT?-2:-1;
}
API int Core_Associate(SOCKET socket,const char* user,const char* password,uint32_t* ip,uint16_t* port) {
    if(!user||!password||!ip||!port||strlen(user)>255||strlen(password)>255)return -1;
    PROXY_CONFIG cfg{};strcpy_s(cfg.username,user);strcpy_s(cfg.password,password);sockaddr_in relay{};
    int result=socks5_udp_associate_with_config(socket,&relay,&cfg);*ip=relay.sin_addr.s_addr;*port=ntohs(relay.sin_port);SecureZeroMemory(&cfg,sizeof(cfg));return result;
}
