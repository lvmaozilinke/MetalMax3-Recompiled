/*
 * dswan_transport.c -- ds-wan-net Phase 2 UDP 传输：反射 / 打洞 / 中继兜底。
 *
 * 严格对齐 docs/PROTOCOL.md §3：魔数 "DSWN"，version = 1，网络大端字节序。
 *
 *   0x01 ECHO_REQ  (10B)  -> 0x02 ECHO_RESP (16B)   公网映射
 *   0x10 RELAY_HELLO(22B) -> 0x11 RELAY_ACK (14B)   中继注册
 *   0x12 RELAY_DATA(14+N)                           中继数据
 *   0x20 P2P_PING (16B)    0x21 P2P_PONG (16B)      直连探测 / 保活
 *   0x30 GAME_DATA (8+N)                            业务数据（直连或中继内层）
 *
 * 线程模型：主线程只调用 dswan_poll/dswan_send/dswan_recv；
 * 后台线程只做 HTTP 信令（create/join/heartbeat），共享状态由锁保护。
 */

#if !defined(_WIN32)
#define _POSIX_C_SOURCE 200809L
#else
/* 必须先于任何头文件定义：MinGW 的 _mingw.h 会提前锁定 _WIN32_WINNT。 */
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef _WIN32_WINNT
#define _WIN32_WINNT 0x0601
#endif
#endif

#include "dswan_transport.h"
#include "dswan_signaling.h"

#include <stdarg.h>
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#ifdef _WIN32
#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>
#include <iphlpapi.h>

typedef SOCKET dswan_sock_t;
#define DSWAN_INVALID_SOCK INVALID_SOCKET
#else
#include <sys/types.h>
#include <sys/socket.h>
#include <sys/select.h>
#include <netinet/in.h>
#include <arpa/inet.h>
#include <netdb.h> /* Android 移植：POSIX 分支显式包含 getaddrinfo/freeaddrinfo 声明（bionic 不再间接带入） */
#include <ifaddrs.h>
#include <net/if.h>
#include <fcntl.h>
#include <unistd.h>
#include <errno.h>
#include <time.h>
#include <pthread.h>

typedef int dswan_sock_t;
#define DSWAN_INVALID_SOCK (-1)
#endif

#define DSWAN_MAGIC "DSWN"
#define DSWAN_VERSION_BYTE 1

#define DSWAN_TYPE_ECHO_REQ 0x01
#define DSWAN_TYPE_ECHO_RESP 0x02
#define DSWAN_TYPE_RELAY_HELLO 0x10
#define DSWAN_TYPE_RELAY_ACK 0x11
#define DSWAN_TYPE_RELAY_DATA 0x12
#define DSWAN_TYPE_P2P_PING 0x20
#define DSWAN_TYPE_P2P_PONG 0x21
#define DSWAN_TYPE_GAME_DATA 0x30

#define DSWAN_MAX_PEERS 8
#define DSWAN_MAX_PAYLOAD 1392
#define DSWAN_GAME_HEADER 8
#define DSWAN_RELAY_HEADER 14
#define DSWAN_MAX_FRAME 1414
#define DSWAN_RXQ_CAP 256
#define DSWAN_TXQ_CAP 256
#define DSWAN_CODE_LEN 8
#define DSWAN_TOKEN_LEN 64

#define DSWAN_HELLO_PERIOD_MS 3000u
#define DSWAN_HELLO_RETRY_MS 1000u
#define DSWAN_PROBE_PERIOD_MS 250u
#define DSWAN_KEEPALIVE_MS 1000u
#define DSWAN_RELAY_PROBE_MS 5000u
#define DSWAN_FALLBACK_MS 2500u
#define DSWAN_DIRECT_TIMEOUT_MS 4000u
#define DSWAN_READY_TIMEOUT_MS 8000u

typedef struct {
    int in_use;
    uint8_t peer_id;
    int link;
    int rtt_ms;
    int has_pub;
    int has_loc;
    int has_direct;
    struct sockaddr_storage pub_addr;
    struct sockaddr_storage loc_addr;
    struct sockaddr_storage direct_addr;
    uint64_t probe_start_ms;
    uint64_t last_ping_ms;
    uint64_t last_direct_rx_ms;
} dswan_peer;

typedef struct {
    int used;
    uint64_t due_ms;
    struct sockaddr_storage to;
    uint16_t len;
    uint8_t frame[DSWAN_MAX_FRAME];
} dswan_tx_entry;

struct dswan_ctx {
    dswan_config cfg;
    dswan_sock_t sock;
    int sock_family;
    int server_ok;
    char server_host[128];
    struct sockaddr_storage server_addr;
    int have_pub;
    struct sockaddr_storage self_pub;
    int has_loc;
    char self_loc_ip[40];
    uint16_t self_loc_port;
    uint32_t echo_nonce;

    char code[DSWAN_CODE_LEN];
    char token[DSWAN_TOKEN_LEN];
    uint8_t peer_id;
    int is_host;
    volatile int state;
    volatile int error;
    volatile int stop_thread;
    int started;
    int relay_ready;
    uint64_t last_hello_ms;

#ifdef _WIN32
    HANDLE thread;
    CRITICAL_SECTION lock;
#else
    pthread_t thread;
    pthread_mutex_t lock;
#endif

    dswan_peer peers[DSWAN_MAX_PEERS];

    dswan_packet rxq[DSWAN_RXQ_CAP];
    int rx_head;
    int rx_count;

    dswan_tx_entry txq[DSWAN_TXQ_CAP];

    uint32_t rng;
};

/* ---------------------------------------------------------------- 平台适配 */

static void dswan_lock(dswan_ctx *ctx)
{
#ifdef _WIN32
    EnterCriticalSection(&ctx->lock);
#else
    pthread_mutex_lock(&ctx->lock);
#endif
}

static void dswan_unlock(dswan_ctx *ctx)
{
#ifdef _WIN32
    LeaveCriticalSection(&ctx->lock);
#else
    pthread_mutex_unlock(&ctx->lock);
#endif
}

static void dswan_sleep_ms(int ms)
{
#ifdef _WIN32
    Sleep((DWORD)ms);
#else
    struct timespec ts;
    ts.tv_sec = ms / 1000;
    ts.tv_nsec = (long)(ms % 1000) * 1000000L;
    nanosleep(&ts, NULL);
#endif
}

static void dswan_close_socket(dswan_sock_t sock)
{
#ifdef _WIN32
    closesocket(sock);
#else
    close(sock);
#endif
}

static int dswan_set_nonblocking(dswan_sock_t sock)
{
#ifdef _WIN32
    u_long mode = 1;
    return (ioctlsocket(sock, FIONBIO, &mode) == 0) ? 0 : -1;
#else
    int flags = fcntl(sock, F_GETFL, 0);
    if (flags < 0) return -1;
    return (fcntl(sock, F_SETFL, flags | O_NONBLOCK) == 0) ? 0 : -1;
#endif
}

uint64_t dswan_now_ms(void)
{
#ifdef _WIN32
    return (uint64_t)GetTickCount64();
#else
    struct timespec ts;
    if (clock_gettime(CLOCK_MONOTONIC, &ts) != 0) return 0;
    return (uint64_t)ts.tv_sec * 1000u + (uint64_t)(ts.tv_nsec / 1000000L);
#endif
}

/* --------------------------------------------------------------- 字节序工具 */

static uint16_t dswan_rd16(const uint8_t *p)
{
    return (uint16_t)(((uint16_t)p[0] << 8) | (uint16_t)p[1]);
}

static void dswan_wr32(uint8_t *p, uint32_t v)
{
    p[0] = (uint8_t)(v >> 24);
    p[1] = (uint8_t)(v >> 16);
    p[2] = (uint8_t)(v >> 8);
    p[3] = (uint8_t)v;
}

static uint32_t dswan_rd32(const uint8_t *p)
{
    return ((uint32_t)p[0] << 24) | ((uint32_t)p[1] << 16) |
           ((uint32_t)p[2] << 8) | (uint32_t)p[3];
}

static void dswan_wr64(uint8_t *p, uint64_t v)
{
    int i;
    for (i = 0; i < 8; ++i) {
        p[i] = (uint8_t)(v >> (56 - 8 * i));
    }
}

static uint64_t dswan_rd64(const uint8_t *p)
{
    uint64_t v = 0;
    int i;
    for (i = 0; i < 8; ++i) {
        v = (v << 8) | (uint64_t)p[i];
    }
    return v;
}

/* ------------------------------------------------------------------- 工具 */

static uint32_t dswan_rng_next(dswan_ctx *ctx)
{
    uint32_t x = ctx->rng;
    x ^= x << 13;
    x ^= x >> 17;
    x ^= x << 5;
    if (x == 0) x = 0x9e3779b9u;
    ctx->rng = x;
    return x;
}

static void dswan_ipv4_text(uint32_t net_addr, char *out)
{
    uint32_t host = ntohl(net_addr);
    snprintf(out, 40, "%u.%u.%u.%u",
             (unsigned)((host >> 24) & 0xffu), (unsigned)((host >> 16) & 0xffu),
             (unsigned)((host >> 8) & 0xffu), (unsigned)(host & 0xffu));
}

/* --------------------------------------------------------- 失败原因记录 */

static char g_last_create_error[256];

static int dswan_last_net_error(void)
{
#ifdef _WIN32
    return (int)WSAGetLastError();
#else
    return errno;
#endif
}

static void set_create_error(const char *fmt, ...)
{
    va_list ap;

    if (fmt == NULL) {
        g_last_create_error[0] = '\0';
        return;
    }
    va_start(ap, fmt);
    vsnprintf(g_last_create_error, sizeof(g_last_create_error), fmt, ap);
    va_end(ap);
}

const char *dswan_last_create_error(void)
{
    return g_last_create_error;
}

/* -------------------------------------------------------- 双栈地址抽象 */

/* IPv4-mapped IPv6: ::ffff:a.b.c.d == 前 10 字节 0，随后 0xff 0xff。 */
static int dswan_addr_is_v4_mapped(const uint8_t addr[16])
{
    int i;

    for (i = 0; i < 10; ++i) {
        if (addr[i] != 0) return 0;
    }
    return (addr[10] == 0xff && addr[11] == 0xff) ? 1 : 0;
}

/* 计算 sendto/recvfrom 需要的长度：由 ss_family 推导，绝不硬编码 sizeof。 */
static socklen_t dswan_sa_len(const struct sockaddr_storage *sa)
{
    if (sa->ss_family == AF_INET6) return (socklen_t)sizeof(struct sockaddr_in6);
    return (socklen_t)sizeof(struct sockaddr_in);
}

static uint16_t dswan_sa_port(const struct sockaddr_storage *sa)
{
    if (sa == NULL) return 0;
    if (sa->ss_family == AF_INET6) {
        const struct sockaddr_in6 *sin6 = (const struct sockaddr_in6 *)(const void *)sa;
        return ntohs(sin6->sin6_port);
    }
    if (sa->ss_family == AF_INET) {
        const struct sockaddr_in *sin = (const struct sockaddr_in *)(const void *)sa;
        return ntohs(sin->sin_port);
    }
    return 0;
}

static void dswan_sa_set_port(struct sockaddr_storage *sa, uint16_t port)
{
    if (sa == NULL) return;
    if (sa->ss_family == AF_INET6) {
        struct sockaddr_in6 *sin6 = (struct sockaddr_in6 *)(void *)sa;
        sin6->sin6_port = htons(port);
    } else if (sa->ss_family == AF_INET) {
        struct sockaddr_in *sin = (struct sockaddr_in *)(void *)sa;
        sin->sin_port = htons(port);
    }
}

static void dswan_sa_set4(struct sockaddr_storage *out, const uint8_t ip[4], uint16_t port)
{
    struct sockaddr_in *sin = (struct sockaddr_in *)(void *)out;

    memset(out, 0, sizeof(*out));
    sin->sin_family = AF_INET;
    memcpy(&sin->sin_addr, ip, 4);
    sin->sin_port = htons(port);
}

static void dswan_sa_set4_mapped(struct sockaddr_storage *out, const uint8_t ip[4], uint16_t port)
{
    struct sockaddr_in6 *sin6 = (struct sockaddr_in6 *)(void *)out;
    uint8_t *raw;

    memset(out, 0, sizeof(*out));
    sin6->sin6_family = AF_INET6;
    raw = (uint8_t *)(void *)&sin6->sin6_addr;
    raw[10] = 0xff;
    raw[11] = 0xff;
    memcpy(raw + 12, ip, 4);
    sin6->sin6_port = htons(port);
}

static void dswan_sa_set6(struct sockaddr_storage *out, const uint8_t ip[16], uint16_t port)
{
    struct sockaddr_in6 *sin6 = (struct sockaddr_in6 *)(void *)out;

    memset(out, 0, sizeof(*out));
    sin6->sin6_family = AF_INET6;
    memcpy(&sin6->sin6_addr, ip, 16);
    sin6->sin6_port = htons(port);
}

/* 把 sockaddr_storage 归一化为 4 或 16 字节地址：IPv4 与 IPv4-mapped IPv6
 * 都归一为 4 字节，便于跨族比较。返回字节数，未知返回 0。 */
static int dswan_sa_ip_bytes(const struct sockaddr_storage *sa, uint8_t out[16])
{
    if (sa == NULL) return 0;
    if (sa->ss_family == AF_INET) {
        const struct sockaddr_in *sin = (const struct sockaddr_in *)(const void *)sa;
        memcpy(out, &sin->sin_addr, 4);
        return 4;
    }
    if (sa->ss_family == AF_INET6) {
        const struct sockaddr_in6 *sin6 = (const struct sockaddr_in6 *)(const void *)sa;
        memcpy(out, &sin6->sin6_addr, 16);
        if (dswan_addr_is_v4_mapped(out)) {
            memmove(out, out + 12, 4);
            return 4;
        }
        return 16;
    }
    return 0;
}

/* 由线缆原始地址字节（4B IPv4 / 16B IPv6）填充 storage。
 * 本 socket 为双栈 IPv6 时自动把 IPv4 封装成 IPv4-mapped IPv6，
 * 保证后续 sendto 永远兼容；反之 v4 socket 无法直达纯 IPv6，返回 -1。 */
static int dswan_store_raw(dswan_ctx *ctx, struct sockaddr_storage *out,
                           const uint8_t *raw, int raw_len, uint16_t port)
{
    int v6sock = (ctx != NULL && ctx->sock_family == AF_INET6);

    if (out == NULL || raw == NULL) return -1;
    if (raw_len == 4) {
        if (v6sock) dswan_sa_set4_mapped(out, raw, port);
        else dswan_sa_set4(out, raw, port);
        return 0;
    }
    if (raw_len == 16) {
        if (dswan_addr_is_v4_mapped(raw)) {
            uint8_t v4[4];
            memcpy(v4, raw + 12, 4);
            if (v6sock) dswan_sa_set4_mapped(out, v4, port);
            else dswan_sa_set4(out, v4, port);
            return 0;
        }
        if (!v6sock) return -1;
        dswan_sa_set6(out, raw, port);
        return 0;
    }
    return -1;
}

/* 文本地址 -> storage：先试 IPv4，再试 IPv6；双栈 socket 下 IPv4 自动映射。 */
static int dswan_make_sockaddr(dswan_ctx *ctx, struct sockaddr_storage *out,
                               const char *ip, uint16_t port)
{
    uint8_t v4[4];
    uint8_t v6[16];

    if (out == NULL || ip == NULL || ip[0] == '\0') return -1;
    if (inet_pton(AF_INET, ip, v4) == 1) {
        return dswan_store_raw(ctx, out, v4, 4, port);
    }
    if (inet_pton(AF_INET6, ip, v6) == 1) {
        return dswan_store_raw(ctx, out, v6, 16, port);
    }
    return -1;
}

/* storage -> 可读文本：IPv4 点分（含 ::ffff:a.b.c.d 的解包）、IPv6 走 inet_ntop。 */
static int dswan_addr_text(const struct sockaddr_storage *sa, char *out, size_t cap)
{
    char text[INET6_ADDRSTRLEN];

    if (out == NULL || cap == 0) return -1;
    out[0] = '\0';
    if (sa == NULL) return -1;

    if (sa->ss_family == AF_INET) {
        const struct sockaddr_in *sin = (const struct sockaddr_in *)(const void *)sa;
        if (inet_ntop(AF_INET, &sin->sin_addr, text, (socklen_t)sizeof(text)) == NULL) return -1;
    } else if (sa->ss_family == AF_INET6) {
        const struct sockaddr_in6 *sin6 = (const struct sockaddr_in6 *)(const void *)sa;
        uint8_t raw[16];

        memcpy(raw, &sin6->sin6_addr, 16);
        if (dswan_addr_is_v4_mapped(raw)) {
            int n = snprintf(text, sizeof(text), "%u.%u.%u.%u",
                             (unsigned)raw[12], (unsigned)raw[13],
                             (unsigned)raw[14], (unsigned)raw[15]);
            if (n < 0) return -1;
        } else if (inet_ntop(AF_INET6, raw, text, (socklen_t)sizeof(text)) == NULL) {
            return -1;
        }
    } else {
        return -1;
    }

    if (strlen(text) >= cap) return -1;   /* 目标缓冲区装不下完整地址文本 */
    snprintf(out, cap, "%s", text);
    return 0;
}

static int dswan_same_addr(const struct sockaddr_storage *a,
                           const struct sockaddr_storage *b)
{
    uint8_t ba[16];
    uint8_t bb[16];
    int la = dswan_sa_ip_bytes(a, ba);
    int lb = dswan_sa_ip_bytes(b, bb);

    if (la == 0 || la != lb) return 0;
    if (dswan_sa_port(a) != dswan_sa_port(b)) return 0;
    return (memcmp(ba, bb, (size_t)la) == 0) ? 1 : 0;
}

static int dswan_is_loopback_host(const char *host)
{
    if (host == NULL) return 0;
    if (strcmp(host, "localhost") == 0) return 1;
    if (strncmp(host, "127.", 4) == 0) return 1;
    if (strcmp(host, "::1") == 0) return 1;
    return (strcmp(host, "0:0:0:0:0:0:0:1") == 0) ? 1 : 0;
}

static int dswan_parse_server_host(const char *url, char *host, size_t cap)
{
    const char *p = url;
    const char *end;
    size_t len;

    if (url == NULL || host == NULL || cap == 0) return -1;
    if (strncmp(p, "http://", 7) == 0) {
        p += 7;
    } else if (strncmp(p, "https://", 8) == 0) {
        p += 8;
    }

    /* 方括号 IPv6 字面量：http://[::1]:8787 -- 括号内即主机名。 */
    if (*p == '[') {
        p += 1;
        end = strchr(p, ']');
        if (end == NULL) return -1;
        len = (size_t)(end - p);
        if (len == 0 || len >= cap) return -1;
        memcpy(host, p, len);
        host[len] = '\0';
        end += 1;
        if (*end != '\0' && *end != ':' && *end != '/' && *end != '?') return -1;
        return 0;
    }

    end = p;
    while (*end != '\0' && *end != '/' && *end != ':' && *end != '?') end += 1;
    len = (size_t)(end - p);
    if (len == 0 || len >= cap) return -1;
    memcpy(host, p, len);
    host[len] = '\0';
    return 0;
}

static int dswan_resolve_server(dswan_ctx *ctx)
{
    struct addrinfo hints;
    struct addrinfo *result = NULL;
    struct addrinfo *item;
    struct addrinfo *chosen = NULL;
    char port_text[16];
    int rc;

    memset(&hints, 0, sizeof(hints));
    /* 双栈解析：ffzsws.top 这类只有 AAAA 记录的主机也能连上。 */
    hints.ai_family = AF_UNSPEC;
    hints.ai_socktype = SOCK_DGRAM;
    hints.ai_protocol = IPPROTO_UDP;
    snprintf(port_text, sizeof(port_text), "%u", (unsigned)ctx->cfg.udp_port);

    rc = getaddrinfo(ctx->server_host, port_text, &hints, &result);
    if (rc != 0 || result == NULL) {
        set_create_error("resolve_server failed: host=%s port=%u err=%d",
                         ctx->server_host, (unsigned)ctx->cfg.udp_port, rc);
        if (result != NULL) freeaddrinfo(result);
        return -1;
    }

    /* 优先 IPv4：家庭 NAT 环境最稳；没有 IPv4 才退到 IPv6。 */
    for (item = result; item != NULL; item = item->ai_next) {
        if (item->ai_family == AF_INET && item->ai_addr != NULL) {
            chosen = item;
            break;
        }
    }
    if (chosen == NULL) {
        for (item = result; item != NULL; item = item->ai_next) {
            if (item->ai_family == AF_INET6 && item->ai_addr != NULL) {
                chosen = item;
                break;
            }
        }
    }
    if (chosen == NULL || chosen->ai_addr == NULL ||
        (size_t)chosen->ai_addrlen > sizeof(ctx->server_addr)) {
        set_create_error("resolve_server failed: host=%s port=%u no usable address (err=%d)",
                         ctx->server_host, (unsigned)ctx->cfg.udp_port, rc);
        freeaddrinfo(result);
        return -1;
    }

    memset(&ctx->server_addr, 0, sizeof(ctx->server_addr));
    memcpy(&ctx->server_addr, chosen->ai_addr, (size_t)chosen->ai_addrlen);
    freeaddrinfo(result);
    ctx->server_ok = 1;
    return 0;
}

static int dswan_wait_readable(dswan_sock_t sock, int ms)
{
    fd_set set;
    struct timeval tv;

    FD_ZERO(&set);
    FD_SET(sock, &set);
    tv.tv_sec = ms / 1000;
    tv.tv_usec = (ms % 1000) * 1000;
#ifdef _WIN32
    return select(0, &set, NULL, NULL, &tv) > 0;
#else
    return select((int)sock + 1, &set, NULL, NULL, &tv) > 0;
#endif
}

static int dswan_udp_send(dswan_ctx *ctx, const uint8_t *data, int len,
                          const struct sockaddr_storage *to)
{
    int sent;

    if (len <= 0 || len > DSWAN_MAX_FRAME) return -1;
    if (to == NULL) return -1;
    sent = (int)sendto(ctx->sock, (const char *)data, len, 0,
                       (const struct sockaddr *)to, dswan_sa_len(to));
    return (sent == len) ? 0 : -1;
}

/* --------------------------------------------------------------- 本机地址 */

#ifdef _WIN32
static int dswan_collect_local_ipv4(char *out)
{
    ULONG size = 16u * 1024u;
    ULONG flags = GAA_FLAG_SKIP_ANYCAST | GAA_FLAG_SKIP_MULTICAST | GAA_FLAG_SKIP_DNS_SERVER;
    IP_ADAPTER_ADDRESSES *list = NULL;
    IP_ADAPTER_ADDRESSES *adapter;
    DWORD rc;
    int found_loopback = 0;

    for (;;) {
        list = (IP_ADAPTER_ADDRESSES *)malloc((size_t)size);
        if (list == NULL) return -1;
        rc = GetAdaptersAddresses(AF_INET, flags, NULL, list, &size);
        if (rc == ERROR_BUFFER_OVERFLOW) {
            free(list);
            list = NULL;
            if (size > 1024u * 1024u) return -1;
            continue;
        }
        break;
    }
    if (rc != NO_ERROR) {
        free(list);
        return -1;
    }

    for (adapter = list; adapter != NULL; adapter = adapter->Next) {
        IP_ADAPTER_UNICAST_ADDRESS *unicast;
        for (unicast = adapter->FirstUnicastAddress; unicast != NULL;
             unicast = unicast->Next) {
            const struct sockaddr_in *sa;
            uint32_t ip;
            if (unicast->Address.lpSockaddr == NULL) continue;
            if (unicast->Address.lpSockaddr->sa_family != AF_INET) continue;
            sa = (const struct sockaddr_in *)(const void *)unicast->Address.lpSockaddr;
            ip = ntohl(sa->sin_addr.s_addr);
            if (ip == 0) continue;
            if ((ip >> 24) == 127u) {
                found_loopback = 1;
                continue;
            }
            if ((ip & 0xffff0000u) == 0xa9fe0000u) continue;
            dswan_ipv4_text(sa->sin_addr.s_addr, out);
            free(list);
            return 0;
        }
    }

    free(list);
    if (found_loopback) {
        strcpy(out, "127.0.0.1");
        return 0;
    }
    return -1;
}
#else
static int dswan_collect_local_ipv4(char *out)
{
    struct ifaddrs *list = NULL;
    struct ifaddrs *item;
    int found_loopback = 0;

    if (getifaddrs(&list) != 0) return -1;
    for (item = list; item != NULL; item = item->ifa_next) {
        const struct sockaddr_in *sa;
        uint32_t ip;
        if (item->ifa_addr == NULL || item->ifa_addr->sa_family != AF_INET) continue;
        if ((item->ifa_flags & IFF_UP) == 0) continue;
        sa = (const struct sockaddr_in *)(const void *)item->ifa_addr;
        ip = ntohl(sa->sin_addr.s_addr);
        if (ip == 0) continue;
        if ((item->ifa_flags & IFF_LOOPBACK) != 0) {
            found_loopback = 1;
            continue;
        }
        if ((ip & 0xffff0000u) == 0xa9fe0000u) continue;
        dswan_ipv4_text(sa->sin_addr.s_addr, out);
        freeifaddrs(list);
        return 0;
    }
    freeifaddrs(list);
    if (found_loopback) {
        strcpy(out, "127.0.0.1");
        return 0;
    }
    return -1;
}
#endif

/* --------------------------------------------------------------- 反射探测 */

static int dswan_discover_public(dswan_ctx *ctx)
{
    uint8_t request[10];
    uint8_t response[64];
    int attempt;
    int send_failed = 0;
    int send_err = 0;

    memset(request, 0, sizeof(request));
    memcpy(request, DSWAN_MAGIC, 4);
    request[4] = DSWAN_TYPE_ECHO_REQ;
    request[5] = DSWAN_VERSION_BYTE;
    ctx->echo_nonce = dswan_rng_next(ctx);
    dswan_wr32(request + 6, ctx->echo_nonce);

    for (attempt = 0; attempt < 3; ++attempt) {
        struct sockaddr_storage from;
        socklen_t from_len;
        long received;

        if (dswan_udp_send(ctx, request, (int)sizeof(request), &ctx->server_addr) != 0) {
            send_failed = 1;
            send_err = dswan_last_net_error();
            break;
        }
        if (!dswan_wait_readable(ctx->sock, 300)) continue;

        from_len = (socklen_t)sizeof(from);
        received = (long)recvfrom(ctx->sock, (char *)response, (int)sizeof(response), 0,
                                  (struct sockaddr *)&from, &from_len);
        if (received < 16) continue;
        if (memcmp(response, DSWAN_MAGIC, 4) != 0) continue;
        if (response[4] != DSWAN_TYPE_ECHO_RESP || response[5] != DSWAN_VERSION_BYTE) continue;
        if (dswan_rd32(response + 6) != ctx->echo_nonce) continue;

        if (received >= 28) {
            /* 新格式：10..25 为 16 字节 IPv6，26..27 为端口。 */
            if (dswan_store_raw(ctx, &ctx->self_pub, response + 10, 16,
                                dswan_rd16(response + 26)) != 0) {
                continue;
            }
        } else if (dswan_store_raw(ctx, &ctx->self_pub, response + 10, 4,
                                   dswan_rd16(response + 14)) != 0) {
            /* 旧格式：10..13 为 IPv4，14..15 为端口。 */
            continue;
        }
        ctx->have_pub = 1;
        return 0;
    }

    if (dswan_is_loopback_host(ctx->server_host)) {
        /* 本地回环联调：服务器看不到可路由公网地址，直接用自己的 loopback。 */
        if (ctx->sock_family == AF_INET6) {
            uint8_t lo6[16];
            memset(lo6, 0, sizeof(lo6));
            lo6[15] = 1u;
            dswan_sa_set6(&ctx->self_pub, lo6, ctx->self_loc_port);
        } else {
            uint8_t lo4[4] = {127u, 0u, 0u, 1u};
            dswan_sa_set4(&ctx->self_pub, lo4, ctx->self_loc_port);
        }
        ctx->have_pub = 1;
        return 0;
    }

    if (send_failed) {
        set_create_error("echo_discover sendto failed (server=%s, port=%u, err=%d)",
                         ctx->server_host, (unsigned)ctx->cfg.udp_port, send_err);
    } else {
        set_create_error("echo_discover timeout (server=%s, port=%u)",
                         ctx->server_host, (unsigned)ctx->cfg.udp_port);
    }
    return -1;
}

/* --------------------------------------------------------------- 队列操作 */

static void dswan_rx_push(dswan_ctx *ctx, uint8_t src, uint8_t channel,
                          const uint8_t *data, int len)
{
    dswan_packet *slot;

    if (len < 0 || len > DSWAN_MAX_PAYLOAD) return;
    if (ctx->rx_count >= DSWAN_RXQ_CAP) return;

    slot = &ctx->rxq[(ctx->rx_head + ctx->rx_count) % DSWAN_RXQ_CAP];
    memset(slot, 0, sizeof(*slot));
    slot->src_peer_id = src;
    slot->channel = channel;
    slot->len = (uint16_t)len;
    if (len > 0) memcpy(slot->data, data, (size_t)len);
    ctx->rx_count += 1;
}

static void dswan_flush_tx(dswan_ctx *ctx, uint64_t now_ms)
{
    int i;
    for (i = 0; i < DSWAN_TXQ_CAP; ++i) {
        dswan_tx_entry *entry = &ctx->txq[i];
        if (!entry->used) continue;
        if (now_ms < entry->due_ms) continue;
        dswan_udp_send(ctx, entry->frame, (int)entry->len, &entry->to);
        entry->used = 0;
    }
}

static int dswan_tx_enqueue(dswan_ctx *ctx, const uint8_t *frame, int len,
                            const struct sockaddr_storage *to, uint64_t due_ms)
{
    int i;

    if (len <= 0 || len > DSWAN_MAX_FRAME) return -1;
    for (i = 0; i < DSWAN_TXQ_CAP; ++i) {
        dswan_tx_entry *entry = &ctx->txq[i];
        if (entry->used) continue;
        entry->used = 1;
        entry->due_ms = due_ms;
        entry->to = *to;
        entry->len = (uint16_t)len;
        memcpy(entry->frame, frame, (size_t)len);
        return 0;
    }
    return -1;
}

/* --------------------------------------------------------------- 对端状态 */

static void dswan_apply_endpoint(dswan_ctx *ctx, dswan_peer *peer, const dswan_endpoint *ep)
{
    peer->has_pub = 0;
    peer->has_loc = 0;
    if (dswan_make_sockaddr(ctx, &peer->pub_addr, ep->pub_ip, ep->pub_port) == 0) {
        peer->has_pub = 1;
    }
    if (ep->has_loc && dswan_make_sockaddr(ctx, &peer->loc_addr, ep->loc_ip, ep->loc_port) == 0) {
        peer->has_loc = 1;
    }
}

static dswan_peer *dswan_ensure_peer(dswan_ctx *ctx, uint8_t peer_id, uint64_t now_ms)
{
    dswan_peer *peer;

    if (peer_id >= DSWAN_MAX_PEERS || peer_id == ctx->peer_id) return NULL;
    peer = &ctx->peers[peer_id];
    if (!peer->in_use) {
        memset(peer, 0, sizeof(*peer));
        peer->in_use = 1;
        peer->peer_id = peer_id;
        peer->link = DSWAN_LINK_PROBING;
        peer->rtt_ms = -1;
        peer->probe_start_ms = now_ms;
    }
    return peer;
}

static void dswan_note_direct(dswan_ctx *ctx, dswan_peer *peer,
                              const struct sockaddr_storage *from, uint64_t now_ms)
{
    int is_lan;

    (void)ctx;
    is_lan = peer->has_loc && dswan_same_addr(from, &peer->loc_addr);
    peer->direct_addr = *from;
    peer->has_direct = 1;
    peer->last_direct_rx_ms = now_ms;

    if (is_lan) {
        peer->link = DSWAN_LINK_LAN_DIRECT;
    } else if (peer->link != DSWAN_LINK_LAN_DIRECT) {
        peer->link = DSWAN_LINK_P2P_DIRECT;
    }
}

static void dswan_merge_peers(dswan_ctx *ctx, const dswan_peer_info *infos, int count,
                              uint64_t now_ms)
{
    unsigned char present[DSWAN_MAX_PEERS];
    int i;

    memset(present, 0, sizeof(present));
    for (i = 0; i < count && i < DSWAN_MAX_PEERS; ++i) {
        uint8_t id = infos[i].peer_id;
        dswan_peer *peer;
        if (id >= DSWAN_MAX_PEERS || id == ctx->peer_id) continue;
        peer = dswan_ensure_peer(ctx, id, now_ms);
        if (peer == NULL) continue;
        dswan_apply_endpoint(ctx, peer, &infos[i].ep);
        present[id] = 1;
    }

    if (!ctx->is_host) return;
    for (i = 0; i < DSWAN_MAX_PEERS; ++i) {
        if (i == ctx->peer_id) continue;
        if (!ctx->peers[i].in_use || present[i]) continue;
        if (ctx->peers[i].link == DSWAN_LINK_NONE) continue;
        /* 客机已不在 guests 列表里（自己调了 /leave 或心跳超时被服务端摘除）：
         * 彻底复位槽位（地址、直连探测状态、链路等级），保证即使 UDP LEAVE
         * 丢包，房主侧也能在一个心跳周期内识别客机已离开。 */
        memset(&ctx->peers[i], 0, sizeof(ctx->peers[i]));
        ctx->peers[i].peer_id = (uint8_t)i;
        ctx->peers[i].link = DSWAN_LINK_NONE;
        ctx->peers[i].rtt_ms = -1;
    }
}

static void dswan_update_host(dswan_ctx *ctx, const dswan_endpoint *ep, uint64_t now_ms)
{
    dswan_peer *peer = dswan_ensure_peer(ctx, 0, now_ms);
    if (peer != NULL) dswan_apply_endpoint(ctx, peer, ep);
}

/* --------------------------------------------------------------- 报文构造 */

static void dswan_send_relay_hello(dswan_ctx *ctx)
{
    uint8_t hello[22];
    size_t prefix = strlen(ctx->token);

    if (prefix > 8) prefix = 8;
    memset(hello, 0, sizeof(hello));
    memcpy(hello, DSWAN_MAGIC, 4);
    hello[4] = DSWAN_TYPE_RELAY_HELLO;
    hello[5] = DSWAN_VERSION_BYTE;
    memcpy(hello + 6, ctx->code, 6);
    hello[12] = ctx->peer_id;
    hello[13] = 0;
    memcpy(hello + 14, ctx->token, prefix);
    dswan_udp_send(ctx, hello, (int)sizeof(hello), &ctx->server_addr);
}

static void dswan_send_p2p_ping(dswan_ctx *ctx, dswan_peer *peer, uint64_t now_ms)
{
    uint8_t ping[16];

    memset(ping, 0, sizeof(ping));
    memcpy(ping, DSWAN_MAGIC, 4);
    ping[4] = DSWAN_TYPE_P2P_PING;
    ping[5] = DSWAN_VERSION_BYTE;
    dswan_wr64(ping + 6, now_ms);
    ping[14] = ctx->peer_id;
    ping[15] = 0;

    /* 同时刷新所有已知路径，避免从 LAN 回退后只探测已失效的地址。 */
    if (peer->has_pub) {
        dswan_udp_send(ctx, ping, (int)sizeof(ping), &peer->pub_addr);
    }
    if (peer->has_loc && !ctx->cfg.block_lan &&
        (!peer->has_pub || !dswan_same_addr(&peer->loc_addr, &peer->pub_addr))) {
        dswan_udp_send(ctx, ping, (int)sizeof(ping), &peer->loc_addr);
    }
    if (peer->has_direct &&
        (!peer->has_pub || !dswan_same_addr(&peer->direct_addr, &peer->pub_addr)) &&
        (!peer->has_loc || !dswan_same_addr(&peer->direct_addr, &peer->loc_addr))) {
        dswan_udp_send(ctx, ping, (int)sizeof(ping), &peer->direct_addr);
    }
}

static int dswan_send_one(dswan_ctx *ctx, dswan_peer *peer, uint8_t channel,
                          const uint8_t *data, uint16_t len, uint64_t now_ms)
{
    uint8_t game[DSWAN_GAME_HEADER + DSWAN_MAX_PAYLOAD];
    uint8_t frame[DSWAN_MAX_FRAME];
    int game_len = DSWAN_GAME_HEADER + (int)len;
    int frame_len;
    struct sockaddr_storage to;
    int use_relay;

    memcpy(game, DSWAN_MAGIC, 4);
    game[4] = DSWAN_TYPE_GAME_DATA;
    game[5] = DSWAN_VERSION_BYTE;
    game[6] = ctx->peer_id;
    game[7] = channel;
    if (len > 0) memcpy(game + DSWAN_GAME_HEADER, data, (size_t)len);

    if (ctx->cfg.force_relay) {
        use_relay = 1;
    } else if (peer->link == DSWAN_LINK_RELAY) {
        use_relay = 1;
    } else if (peer->link == DSWAN_LINK_LAN_DIRECT || peer->link == DSWAN_LINK_P2P_DIRECT) {
        use_relay = 0;
    } else if (peer->has_direct) {
        use_relay = 0;
    } else if (ctx->relay_ready) {
        use_relay = 1;
    } else {
        return -1;
    }

    if (use_relay) {
        if (!ctx->relay_ready) return -1;
        if (game_len + DSWAN_RELAY_HEADER > DSWAN_MAX_FRAME) return -1;
        memcpy(frame, DSWAN_MAGIC, 4);
        frame[4] = DSWAN_TYPE_RELAY_DATA;
        frame[5] = DSWAN_VERSION_BYTE;
        memcpy(frame + 6, ctx->code, 6);
        frame[12] = ctx->peer_id;
        frame[13] = peer->peer_id;
        memcpy(frame + DSWAN_RELAY_HEADER, game, (size_t)game_len);
        frame_len = DSWAN_RELAY_HEADER + game_len;
        to = ctx->server_addr;
    } else {
        if (peer->has_direct) {
            to = peer->direct_addr;
        } else if (peer->has_pub) {
            to = peer->pub_addr;
        } else {
            return -1;
        }
        memcpy(frame, game, (size_t)game_len);
        frame_len = game_len;
    }

    if (ctx->cfg.sim_delay_ms > 0) {
        uint64_t due = now_ms + (uint64_t)ctx->cfg.sim_delay_ms;
        return dswan_tx_enqueue(ctx, frame, frame_len, &to, due);
    }
    return dswan_udp_send(ctx, frame, frame_len, &to);
}

/* --------------------------------------------------------------- 收包处理 */

static void dswan_handle_ping(dswan_ctx *ctx, const uint8_t *buf, int len,
                              const struct sockaddr_storage *from, uint64_t now_ms)
{
    uint8_t pong[16];
    uint8_t src;
    uint64_t stamp;

    if (len < 16) return;
    if (ctx->cfg.force_relay) return;

    stamp = dswan_rd64(buf + 6);
    src = buf[14];
    if (src >= DSWAN_MAX_PEERS) return;

    memset(pong, 0, sizeof(pong));
    memcpy(pong, DSWAN_MAGIC, 4);
    pong[4] = DSWAN_TYPE_P2P_PONG;
    pong[5] = DSWAN_VERSION_BYTE;
    dswan_wr64(pong + 6, stamp);
    pong[14] = ctx->peer_id;
    pong[15] = 0;
    dswan_udp_send(ctx, pong, (int)sizeof(pong), from);

    if (src != ctx->peer_id) {
        dswan_peer *peer = dswan_ensure_peer(ctx, src, now_ms);
        if (peer != NULL) dswan_note_direct(ctx, peer, from, now_ms);
    }
}

static void dswan_handle_pong(dswan_ctx *ctx, const uint8_t *buf, int len,
                              const struct sockaddr_storage *from, uint64_t now_ms)
{
    uint8_t src;
    uint64_t stamp;
    dswan_peer *peer;

    if (len < 16) return;
    if (ctx->cfg.force_relay) return;

    stamp = dswan_rd64(buf + 6);
    src = buf[14];
    if (src >= DSWAN_MAX_PEERS || src == ctx->peer_id) return;

    peer = dswan_ensure_peer(ctx, src, now_ms);
    if (peer == NULL) return;

    if (now_ms >= stamp) {
        uint64_t rtt = now_ms - stamp;
        peer->rtt_ms = (rtt > 60000u) ? 60000 : (int)rtt;
    } else {
        peer->rtt_ms = 0;
    }
    dswan_note_direct(ctx, peer, from, now_ms);
}

static void dswan_handle_game(dswan_ctx *ctx, const uint8_t *buf, int len,
                              const struct sockaddr_storage *from, uint64_t now_ms)
{
    uint8_t src;
    uint8_t channel;
    int payload_len;

    if (len < DSWAN_GAME_HEADER) return;
    src = buf[6];
    channel = buf[7];
    payload_len = len - DSWAN_GAME_HEADER;
    if (payload_len > DSWAN_MAX_PAYLOAD) return;

    dswan_rx_push(ctx, src, channel, buf + DSWAN_GAME_HEADER, payload_len);

    if (!ctx->cfg.force_relay && src != ctx->peer_id) {
        dswan_peer *peer = dswan_ensure_peer(ctx, src, now_ms);
        if (peer != NULL) dswan_note_direct(ctx, peer, from, now_ms);
    }
}

static void dswan_handle_relay_data(dswan_ctx *ctx, const uint8_t *buf, int len,
                                    uint64_t now_ms)
{
    const uint8_t *inner;
    int inner_len;
    uint8_t src;
    uint8_t channel;
    int payload_len;

    if (len < DSWAN_RELAY_HEADER + DSWAN_GAME_HEADER) return;
    if (len > DSWAN_MAX_FRAME) return;
    if (memcmp(buf + 6, ctx->code, 6) != 0) return;

    inner = buf + DSWAN_RELAY_HEADER;
    inner_len = len - DSWAN_RELAY_HEADER;
    if (memcmp(inner, DSWAN_MAGIC, 4) != 0) return;
    if (inner[4] != DSWAN_TYPE_GAME_DATA) return;

    src = inner[6];
    channel = inner[7];
    payload_len = inner_len - DSWAN_GAME_HEADER;
    if (payload_len < 0 || payload_len > DSWAN_MAX_PAYLOAD) return;

    dswan_rx_push(ctx, src, channel, inner + DSWAN_GAME_HEADER, payload_len);

    if (src != ctx->peer_id) {
        dswan_peer *peer = dswan_ensure_peer(ctx, src, now_ms);
        if (peer != NULL && peer->link == DSWAN_LINK_PROBING) {
            peer->link = DSWAN_LINK_RELAY;
        }
    }
}

static void dswan_handle_packet(dswan_ctx *ctx, const uint8_t *buf, int len,
                                const struct sockaddr_storage *from, uint64_t now_ms)
{
    if (len < 6) return;
    if (memcmp(buf, DSWAN_MAGIC, 4) != 0) return;
    if (buf[5] != DSWAN_VERSION_BYTE) return;

    switch (buf[4]) {
    case DSWAN_TYPE_ECHO_RESP:
        if (len >= 28) {
            /* 新格式：16 字节 IPv6（10..25）+ 端口（26..27）。 */
            if (dswan_store_raw(ctx, &ctx->self_pub, buf + 10, 16, dswan_rd16(buf + 26)) == 0) {
                ctx->have_pub = 1;
            }
        } else if (len >= 16) {
            /* 旧格式：4 字节 IPv4（10..13）+ 端口（14..15）。 */
            if (dswan_store_raw(ctx, &ctx->self_pub, buf + 10, 4, dswan_rd16(buf + 14)) == 0) {
                ctx->have_pub = 1;
            }
        }
        break;
    case DSWAN_TYPE_RELAY_ACK:
        if (len >= 14 && memcmp(buf + 6, ctx->code, 6) == 0 && buf[13] == 0) {
            ctx->relay_ready = 1;
        }
        break;
    case DSWAN_TYPE_P2P_PING:
        dswan_handle_ping(ctx, buf, len, from, now_ms);
        break;
    case DSWAN_TYPE_P2P_PONG:
        dswan_handle_pong(ctx, buf, len, from, now_ms);
        break;
    case DSWAN_TYPE_GAME_DATA:
        dswan_handle_game(ctx, buf, len, from, now_ms);
        break;
    case DSWAN_TYPE_RELAY_DATA:
        dswan_handle_relay_data(ctx, buf, len, now_ms);
        break;
    default:
        break;
    }
}

static void dswan_drain_udp(dswan_ctx *ctx, uint64_t now_ms)
{
    uint8_t buffer[2048];

    for (;;) {
        struct sockaddr_storage from;
        socklen_t from_len = (socklen_t)sizeof(from);
        long received = (long)recvfrom(ctx->sock, (char *)buffer, (int)sizeof(buffer), 0,
                                       (struct sockaddr *)&from, &from_len);
        if (received <= 0) break;
        if (received > (long)sizeof(buffer)) break;
        dswan_handle_packet(ctx, buffer, (int)received, &from, now_ms);
    }
}

/* --------------------------------------------------------------- 轮询调度 */

static void dswan_poll_peers(dswan_ctx *ctx, uint64_t now_ms)
{
    int i;

    for (i = 0; i < DSWAN_MAX_PEERS; ++i) {
        dswan_peer *peer = &ctx->peers[i];
        uint64_t interval;

        if (!peer->in_use || i == ctx->peer_id) continue;

        if (ctx->cfg.force_relay) {
            if (ctx->relay_ready) peer->link = DSWAN_LINK_RELAY;
            continue;
        }

        if (peer->link == DSWAN_LINK_LAN_DIRECT || peer->link == DSWAN_LINK_P2P_DIRECT) {
            interval = DSWAN_KEEPALIVE_MS;
        } else if (peer->link == DSWAN_LINK_RELAY) {
            interval = DSWAN_RELAY_PROBE_MS;
        } else {
            interval = DSWAN_PROBE_PERIOD_MS;
        }

        if (peer->last_ping_ms == 0 || now_ms - peer->last_ping_ms >= interval) {
            dswan_send_p2p_ping(ctx, peer, now_ms);
            peer->last_ping_ms = now_ms;
        }

        if (peer->link == DSWAN_LINK_PROBING) {
            if (ctx->relay_ready && now_ms - peer->probe_start_ms >= DSWAN_FALLBACK_MS) {
                peer->link = DSWAN_LINK_RELAY;
            }
        } else if (peer->link == DSWAN_LINK_LAN_DIRECT || peer->link == DSWAN_LINK_P2P_DIRECT) {
            if (ctx->relay_ready && peer->last_direct_rx_ms != 0 &&
                now_ms - peer->last_direct_rx_ms >= DSWAN_DIRECT_TIMEOUT_MS) {
                peer->link = DSWAN_LINK_RELAY;
                peer->last_ping_ms = now_ms;
            }
        }
    }
}

void dswan_poll(dswan_ctx *ctx, uint64_t now_ms)
{
    if (ctx == NULL) return;

    dswan_lock(ctx);
    dswan_flush_tx(ctx, now_ms);

    if (ctx->state == DSWAN_STATE_READY) {
        uint64_t interval = ctx->relay_ready ? DSWAN_HELLO_PERIOD_MS : DSWAN_HELLO_RETRY_MS;
        if (ctx->last_hello_ms == 0 || now_ms - ctx->last_hello_ms >= interval) {
            dswan_send_relay_hello(ctx);
            ctx->last_hello_ms = now_ms;
        }
        dswan_poll_peers(ctx, now_ms);
    }

    dswan_drain_udp(ctx, now_ms);
    dswan_unlock(ctx);
}

/* --------------------------------------------------------------- 信令线程 */

static void dswan_build_self_endpoint(dswan_ctx *ctx, dswan_endpoint *ep)
{
    size_t len;

    memset(ep, 0, sizeof(*ep));
    if (dswan_addr_text(&ctx->self_pub, ep->pub_ip, sizeof(ep->pub_ip)) != 0) {
        snprintf(ep->pub_ip, sizeof(ep->pub_ip), "%s", "0.0.0.0");
    }
    ep->pub_port = dswan_sa_port(&ctx->self_pub);

    if (ctx->has_loc) {
        len = strlen(ctx->self_loc_ip);
        if (len >= sizeof(ep->loc_ip)) len = sizeof(ep->loc_ip) - 1;
        memcpy(ep->loc_ip, ctx->self_loc_ip, len);
        ep->loc_ip[len] = '\0';
        ep->loc_port = ctx->self_loc_port;
        ep->has_loc = 1;
    }
}

static void dswan_update_relay_port(dswan_ctx *ctx, uint16_t relay_port)
{
    if (relay_port == 0 || relay_port == ctx->cfg.udp_port) return;
    ctx->cfg.udp_port = relay_port;
    dswan_sa_set_port(&ctx->server_addr, relay_port);
    ctx->relay_ready = 0;
}

static void dswan_signal_create(dswan_ctx *ctx)
{
    dswan_endpoint self;
    char code[8] = {0};
    char token[64] = {0};
    uint8_t peer_id = 0;
    uint16_t relay_port = 0;
    int rc;

    dswan_build_self_endpoint(ctx, &self);
    rc = dswan_sig_create(ctx->cfg.server_url, &self, ctx->cfg.version,
                          code, token, &peer_id, &relay_port);

    dswan_lock(ctx);
    if (rc == DSWAN_OK) {
        memcpy(ctx->code, code, sizeof(code));
        memcpy(ctx->token, token, sizeof(token));
        ctx->peer_id = peer_id;
        dswan_update_relay_port(ctx, relay_port);
        ctx->error = 0;
        ctx->state = DSWAN_STATE_READY;
    } else {
        ctx->error = rc;
        ctx->state = DSWAN_STATE_ERROR;
    }
    dswan_unlock(ctx);
}

static void dswan_signal_join(dswan_ctx *ctx)
{
    dswan_endpoint self;
    dswan_endpoint host;
    char token[64] = {0};
    uint8_t peer_id = 0;
    uint16_t relay_port = 0;
    int rc;

    dswan_build_self_endpoint(ctx, &self);
    rc = dswan_sig_join(ctx->cfg.server_url, ctx->code, &self, ctx->cfg.version,
                        token, &peer_id, &relay_port, &host);

    dswan_lock(ctx);
    if (rc == DSWAN_OK) {
        memcpy(ctx->token, token, sizeof(token));
        ctx->peer_id = peer_id;
        dswan_update_relay_port(ctx, relay_port);
        dswan_update_host(ctx, &host, dswan_now_ms());
        ctx->error = 0;
        ctx->state = DSWAN_STATE_READY;
    } else {
        ctx->error = rc;
        ctx->state = DSWAN_STATE_ERROR;
    }
    dswan_unlock(ctx);
}

static void dswan_signal_heartbeat_host(dswan_ctx *ctx)
{
    dswan_peer_info infos[DSWAN_MAX_PEERS];
    int count = 0;
    int rc;

    rc = dswan_sig_heartbeat_host(ctx->cfg.server_url, ctx->code, ctx->token,
                                  infos, DSWAN_MAX_PEERS, &count);
    if (rc == DSWAN_OK) {
        dswan_lock(ctx);
        dswan_merge_peers(ctx, infos, count, dswan_now_ms());
        dswan_unlock(ctx);
    } else if (rc == DSWAN_ERR_ROOM || rc == DSWAN_ERR_AUTH) {
        dswan_lock(ctx);
        ctx->error = rc;
        ctx->state = DSWAN_STATE_ERROR;
        dswan_unlock(ctx);
    }
}

static void dswan_signal_heartbeat_guest(dswan_ctx *ctx)
{
    dswan_endpoint host;
    int rc;

    rc = dswan_sig_heartbeat_guest(ctx->cfg.server_url, ctx->code, ctx->token, &host);
    if (rc == DSWAN_OK) {
        dswan_lock(ctx);
        dswan_update_host(ctx, &host, dswan_now_ms());
        dswan_unlock(ctx);
    } else if (rc == DSWAN_ERR_ROOM || rc == DSWAN_ERR_AUTH) {
        dswan_lock(ctx);
        ctx->error = rc;
        ctx->state = DSWAN_STATE_ERROR;
        dswan_unlock(ctx);
    }
}

static void dswan_signal_loop(dswan_ctx *ctx)
{
    uint64_t last_beat = 0;
    int first = 1;

    while (!ctx->stop_thread) {
        uint64_t now = dswan_now_ms();
        uint64_t interval = ctx->is_host ? 1000u : 3000u;

        if (first || now - last_beat >= interval) {
            if (first) {
                if (ctx->is_host) {
                    dswan_signal_create(ctx);
                } else {
                    dswan_signal_join(ctx);
                }
                first = 0;
            } else if (ctx->is_host) {
                dswan_signal_heartbeat_host(ctx);
            } else {
                dswan_signal_heartbeat_guest(ctx);
            }
            last_beat = now;
            if (ctx->state == DSWAN_STATE_ERROR) break;
        }
        dswan_sleep_ms(50);
    }
}

#ifdef _WIN32
static DWORD WINAPI dswan_thread_entry(LPVOID arg)
{
    dswan_signal_loop((dswan_ctx *)arg);
    return 0;
}
#else
static void *dswan_thread_entry(void *arg)
{
    dswan_signal_loop((dswan_ctx *)arg);
    return NULL;
}
#endif

static int dswan_start_thread(dswan_ctx *ctx)
{
    if (ctx->started) return -1;
#ifdef _WIN32
    ctx->thread = CreateThread(NULL, 0, dswan_thread_entry, ctx, 0, NULL);
    if (ctx->thread == NULL) return -1;
#else
    if (pthread_create(&ctx->thread, NULL, dswan_thread_entry, ctx) != 0) return -1;
#endif
    ctx->started = 1;
    return 0;
}

static void dswan_join_thread(dswan_ctx *ctx)
{
    if (!ctx->started) return;
#ifdef _WIN32
    WaitForSingleObject(ctx->thread, INFINITE);
    CloseHandle(ctx->thread);
    ctx->thread = NULL;
#else
    pthread_join(ctx->thread, NULL);
#endif
    ctx->started = 0;
}

static int dswan_wait_ready(dswan_ctx *ctx)
{
    uint64_t start = dswan_now_ms();

    while (dswan_now_ms() - start < DSWAN_READY_TIMEOUT_MS) {
        if (ctx->state == DSWAN_STATE_READY) return 0;
        if (ctx->state == DSWAN_STATE_ERROR) return -1;
        dswan_sleep_ms(5);
    }

    dswan_lock(ctx);
    ctx->error = DSWAN_ERR_NET;
    ctx->state = DSWAN_STATE_ERROR;
    dswan_unlock(ctx);
    ctx->stop_thread = 1;
    return -1;
}

/* --------------------------------------------------------------- 生命周期 */

static dswan_sock_t dswan_open_udp(dswan_ctx *ctx)
{
    dswan_sock_t sock;
    int family = (ctx->server_addr.ss_family == AF_INET6) ? AF_INET6 : AF_INET;

    sock = socket(family, SOCK_DGRAM, IPPROTO_UDP);
    if (sock == DSWAN_INVALID_SOCK) {
        set_create_error("open_udp failed: socket(AF_INET%s) err=%d",
                         (family == AF_INET6) ? "6" : "", dswan_last_net_error());
        return sock;
    }
    ctx->sock_family = family;

    if (dswan_set_nonblocking(sock) != 0) {
        set_create_error("open_udp failed: set_nonblocking err=%d", dswan_last_net_error());
        dswan_close_socket(sock);
        return DSWAN_INVALID_SOCK;
    }

    if (family == AF_INET6) {
        struct sockaddr_in6 local;
        socklen_t local_len;
        int v6only = 0;

        /* 双栈：既能收发原生 IPv6，也能收发 IPv4-mapped IPv6。 */
        (void)setsockopt(sock, IPPROTO_IPV6, IPV6_V6ONLY,
                         (const char *)&v6only, (socklen_t)sizeof(v6only));

        memset(&local, 0, sizeof(local));
        local.sin6_family = AF_INET6;
        local.sin6_addr = in6addr_any;
        local.sin6_port = 0;
        if (bind(sock, (const struct sockaddr *)&local, (socklen_t)sizeof(local)) != 0) {
            set_create_error("open_udp failed: bind(AF_INET6) err=%d", dswan_last_net_error());
            dswan_close_socket(sock);
            return DSWAN_INVALID_SOCK;
        }

        local_len = (socklen_t)sizeof(local);
        if (getsockname(sock, (struct sockaddr *)&local, &local_len) == 0) {
            ctx->self_loc_port = ntohs(local.sin6_port);
        }
    } else {
        struct sockaddr_in local;
        socklen_t local_len;

        memset(&local, 0, sizeof(local));
        local.sin_family = AF_INET;
        local.sin_addr.s_addr = htonl(INADDR_ANY);
        local.sin_port = 0;
        if (bind(sock, (const struct sockaddr *)&local, (socklen_t)sizeof(local)) != 0) {
            set_create_error("open_udp failed: bind(AF_INET) err=%d", dswan_last_net_error());
            dswan_close_socket(sock);
            return DSWAN_INVALID_SOCK;
        }

        local_len = (socklen_t)sizeof(local);
        if (getsockname(sock, (struct sockaddr *)&local, &local_len) == 0) {
            ctx->self_loc_port = ntohs(local.sin_port);
        }
    }
    return sock;
}

dswan_ctx *dswan_create(const dswan_config *cfg)
{
    dswan_ctx *ctx;

    /* 每次创建先清空，失败时由具体步骤写入可读原因。 */
    set_create_error(NULL);

    if (cfg == NULL) {
        set_create_error("cfg is NULL");
        return NULL;
    }

#ifdef _WIN32
    {
        WSADATA wsa;
        int rc = WSAStartup(MAKEWORD(2, 2), &wsa);
        if (rc != 0) {
            set_create_error("WSAStartup failed: err=%d", rc);
            return NULL;
        }
    }
#endif

    ctx = (dswan_ctx *)calloc(1, sizeof(*ctx));
    if (ctx == NULL) {
        set_create_error("calloc(%u bytes) failed: err=%d",
                         (unsigned)sizeof(*ctx), dswan_last_net_error());
#ifdef _WIN32
        WSACleanup();
#endif
        return NULL;
    }

#ifdef _WIN32
    InitializeCriticalSection(&ctx->lock);
#else
    {
        int rc = pthread_mutex_init(&ctx->lock, NULL);
        if (rc != 0) {
            set_create_error("pthread_mutex_init failed: err=%d", rc);
            free(ctx);
            return NULL;
        }
    }
#endif

    ctx->sock = DSWAN_INVALID_SOCK;
    ctx->cfg = *cfg;
    ctx->cfg.server_url[sizeof(ctx->cfg.server_url) - 1] = '\0';
    ctx->cfg.version[sizeof(ctx->cfg.version) - 1] = '\0';
    if (ctx->cfg.udp_port == 0) ctx->cfg.udp_port = 8788;
    if (ctx->cfg.sim_delay_ms < 0) ctx->cfg.sim_delay_ms = 0;
    if (ctx->cfg.sim_delay_ms > 60000) ctx->cfg.sim_delay_ms = 60000;
    if (ctx->cfg.sim_loss_pct < 0) ctx->cfg.sim_loss_pct = 0;
    if (ctx->cfg.sim_loss_pct > 100) ctx->cfg.sim_loss_pct = 100;

    ctx->rng = (uint32_t)(dswan_now_ms() ^ (uint64_t)(uintptr_t)ctx);
    if (ctx->rng == 0) ctx->rng = 0x9e3779b9u;

    if (dswan_parse_server_host(ctx->cfg.server_url, ctx->server_host,
                                sizeof(ctx->server_host)) != 0) {
        set_create_error("parse_server_host failed: url=\"%s\"", ctx->cfg.server_url);
        goto fail;
    }
    /* resolve_server / open_udp / discover_public 失败时已写入具体原因。 */
    if (dswan_resolve_server(ctx) != 0) goto fail;

    ctx->sock = dswan_open_udp(ctx);
    if (ctx->sock == DSWAN_INVALID_SOCK) goto fail;

    if (dswan_discover_public(ctx) != 0) goto fail;

    if (!ctx->cfg.block_lan && dswan_collect_local_ipv4(ctx->self_loc_ip) == 0) {
        ctx->has_loc = 1;
    } else {
        ctx->has_loc = 0;
        ctx->self_loc_ip[0] = '\0';
    }

    ctx->state = DSWAN_STATE_IDLE;
    return ctx;

fail:
    if (g_last_create_error[0] == '\0') {
        set_create_error("dswan_create failed (server=%s, port=%u, err=%d)",
                         ctx->cfg.server_url, (unsigned)ctx->cfg.udp_port,
                         dswan_last_net_error());
    }
    if (ctx->sock != DSWAN_INVALID_SOCK) dswan_close_socket(ctx->sock);
#ifdef _WIN32
    DeleteCriticalSection(&ctx->lock);
    WSACleanup();
#else
    pthread_mutex_destroy(&ctx->lock);
#endif
    free(ctx);
    return NULL;
}

int dswan_host_start(dswan_ctx *ctx)
{
    if (ctx == NULL || ctx->started) return -1;

    ctx->is_host = 1;
    ctx->peer_id = 0;
    ctx->error = 0;
    ctx->state = DSWAN_STATE_CONNECTING;

    if (dswan_start_thread(ctx) != 0) {
        ctx->error = DSWAN_ERR_NET;
        ctx->state = DSWAN_STATE_ERROR;
        return -1;
    }
    return dswan_wait_ready(ctx);
}

int dswan_guest_join(dswan_ctx *ctx, const char *code)
{
    if (ctx == NULL || ctx->started || code == NULL) return -1;
    if (strlen(code) != 6) return -1;

    memset(ctx->code, 0, sizeof(ctx->code));
    memcpy(ctx->code, code, 6);
    ctx->is_host = 0;
    ctx->error = 0;
    ctx->state = DSWAN_STATE_CONNECTING;

    if (dswan_start_thread(ctx) != 0) {
        ctx->error = DSWAN_ERR_NET;
        ctx->state = DSWAN_STATE_ERROR;
        return -1;
    }
    return dswan_wait_ready(ctx);
}

void dswan_destroy(dswan_ctx *ctx)
{
    if (ctx == NULL) return;

    ctx->stop_thread = 1;
    dswan_join_thread(ctx);

    if (ctx->code[0] != '\0' && ctx->token[0] != '\0') {
        dswan_sig_leave(ctx->cfg.server_url, ctx->code, ctx->token);
    }

    if (ctx->sock != DSWAN_INVALID_SOCK) {
        dswan_close_socket(ctx->sock);
        ctx->sock = DSWAN_INVALID_SOCK;
    }

#ifdef _WIN32
    DeleteCriticalSection(&ctx->lock);
    WSACleanup();
#else
    pthread_mutex_destroy(&ctx->lock);
#endif
    free(ctx);
}

/* ----------------------------------------------------------------- 发送 API */

int dswan_send(dswan_ctx *ctx, uint8_t dst_peer_id, uint8_t channel,
               const uint8_t *data, uint16_t len)
{
    int rc = -1;

    if (ctx == NULL || data == NULL) return -1;
    if (len > DSWAN_MAX_PAYLOAD) return -1;

    dswan_lock(ctx);
    if (ctx->state != DSWAN_STATE_READY) {
        dswan_unlock(ctx);
        return -1;
    }

    if (ctx->cfg.sim_loss_pct > 0) {
        uint32_t roll = dswan_rng_next(ctx) % 100u;
        if ((int)roll < ctx->cfg.sim_loss_pct) {
            dswan_unlock(ctx);
            return 0;
        }
    }

    if (dst_peer_id == 0xFF) {
        int i;
        int any = 0;
        uint64_t now = dswan_now_ms();
        for (i = 0; i < DSWAN_MAX_PEERS; ++i) {
            if (!ctx->peers[i].in_use || i == ctx->peer_id) continue;
            if (dswan_send_one(ctx, &ctx->peers[i], channel, data, len, now) == 0) any = 1;
        }
        rc = any ? 0 : -1;
    } else if (dst_peer_id < DSWAN_MAX_PEERS && dst_peer_id != ctx->peer_id &&
               ctx->peers[dst_peer_id].in_use) {
        rc = dswan_send_one(ctx, &ctx->peers[dst_peer_id], channel, data, len,
                            dswan_now_ms());
    }

    dswan_unlock(ctx);
    return rc;
}

int dswan_recv(dswan_ctx *ctx, dswan_packet *out_pkt)
{
    if (ctx == NULL || out_pkt == NULL) return -1;
    if (ctx->rx_count <= 0) return -1;

    *out_pkt = ctx->rxq[ctx->rx_head];
    ctx->rx_head = (ctx->rx_head + 1) % DSWAN_RXQ_CAP;
    ctx->rx_count -= 1;
    return 0;
}

/* ----------------------------------------------------------------- 查询 API */

int dswan_get_state(const dswan_ctx *ctx)
{
    return (ctx != NULL) ? (int)ctx->state : DSWAN_STATE_ERROR;
}

int dswan_get_error(const dswan_ctx *ctx)
{
    return (ctx != NULL) ? (int)ctx->error : DSWAN_ERR_NET;
}

const char *dswan_get_code(const dswan_ctx *ctx)
{
    return (ctx != NULL) ? ctx->code : "";
}

uint8_t dswan_get_peer_id(const dswan_ctx *ctx)
{
    return (ctx != NULL) ? ctx->peer_id : 0;
}

int dswan_get_peer_link(const dswan_ctx *ctx, uint8_t peer_id)
{
    dswan_ctx *mutable_ctx;
    int link;

    if (ctx == NULL || peer_id >= DSWAN_MAX_PEERS) return DSWAN_LINK_NONE;
    mutable_ctx = (dswan_ctx *)(void *)ctx;

    dswan_lock(mutable_ctx);
    link = mutable_ctx->peers[peer_id].in_use ? mutable_ctx->peers[peer_id].link
                                              : DSWAN_LINK_NONE;
    dswan_unlock(mutable_ctx);
    return link;
}

int dswan_get_peer_rtt(const dswan_ctx *ctx, uint8_t peer_id)
{
    dswan_ctx *mutable_ctx;
    int rtt;

    if (ctx == NULL || peer_id >= DSWAN_MAX_PEERS) return -1;
    mutable_ctx = (dswan_ctx *)(void *)ctx;

    dswan_lock(mutable_ctx);
    rtt = mutable_ctx->peers[peer_id].in_use ? mutable_ctx->peers[peer_id].rtt_ms : -1;
    dswan_unlock(mutable_ctx);
    return rtt;
}

const char *dswan_link_name(int link)
{
    switch (link) {
    case DSWAN_LINK_PROBING:
        return "PROBING";
    case DSWAN_LINK_LAN_DIRECT:
        return "LAN_DIRECT";
    case DSWAN_LINK_P2P_DIRECT:
        return "P2P_DIRECT";
    case DSWAN_LINK_RELAY:
        return "RELAY";
    case DSWAN_LINK_NONE:
    default:
        return "NONE";
    }
}
