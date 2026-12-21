/*
 * dswan_http.c -- ds-wan-net Phase 2 最小 HTTP 客户端。
 *
 * Windows: WinHTTP（http / https，超时，query string 原样保留）。
 * Android: BSD socket 原生 HTTP/1.1 实现（Android 没有 curl(1)，也不链接 libcurl）。
 *          仅 http://；https:// 打日志并返回 -1。用 -DDSWAN_HTTP_USE_BSD 可在
 *          Windows/MinGW 主机上编译同一分支做真实 HTTP 测试。
 * 其他 POSIX 平台: libcurl 命令行（popen），避免引入构建期依赖。
 *
 * Android 移植改动（2026-12）：新增 BSD socket 分支，见下方
 * `#elif defined(__ANDROID__) || defined(DSWAN_HTTP_USE_BSD)`。其余分支与上游一致。
 */

#if !defined(_WIN32)
#define _POSIX_C_SOURCE 200809L
#elif defined(DSWAN_HTTP_USE_BSD)
/* 主机测试钩子：MinGW 下强制编译 Android 使用的同一 BSD socket 实现。 */
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef _WIN32_WINNT
#define _WIN32_WINNT 0x0601
#endif
#endif

#include "dswan_http.h"

#include <stdio.h>
#include <stdlib.h>
#include <string.h>

/* DSWAN_HTTP_USE_BSD：主机测试钩子，MinGW 下跳过 WinHTTP 分支，编译 Android 同款 BSD 实现。 */
#if defined(_WIN32) && !defined(DSWAN_HTTP_USE_BSD)

#include <windows.h>
#include <winhttp.h>

typedef struct {
    int secure;
    char host[256];
    unsigned short port;
    char path[2048];
} dswan_url_parts;

static int dswan_parse_url(const char *url, dswan_url_parts *out)
{
    const char *auth;
    const char *slash;
    size_t auth_len;
    char authority[300];
    char *colon;
    long port;

    if (url == NULL || out == NULL) return -1;
    memset(out, 0, sizeof(*out));

    if (strncmp(url, "http://", 7) == 0) {
        out->secure = 0;
        auth = url + 7;
    } else if (strncmp(url, "https://", 8) == 0) {
        out->secure = 1;
        auth = url + 8;
    } else {
        return -1;
    }

    slash = strchr(auth, '/');
    auth_len = (slash != NULL) ? (size_t)(slash - auth) : strlen(auth);
    if (auth_len == 0 || auth_len >= sizeof(authority)) return -1;
    memcpy(authority, auth, auth_len);
    authority[auth_len] = '\0';

    out->port = out->secure ? 443 : 80;
    colon = strrchr(authority, ':');
    if (colon != NULL) {
        *colon = '\0';
        port = strtol(colon + 1, NULL, 10);
        if (port <= 0 || port > 65535) return -1;
        out->port = (unsigned short)port;
    }
    if (authority[0] == '\0' || strlen(authority) >= sizeof(out->host)) return -1;
    strcpy(out->host, authority);

    if (slash != NULL && slash[0] != '\0') {
        if (strlen(slash) >= sizeof(out->path)) return -1;
        strcpy(out->path, slash);
    } else {
        strcpy(out->path, "/");
    }
    return 0;
}

static wchar_t *dswan_to_wide(const char *text)
{
    int need;
    wchar_t *out;

    if (text == NULL) return NULL;
    need = MultiByteToWideChar(CP_UTF8, 0, text, -1, NULL, 0);
    if (need <= 0) return NULL;
    out = (wchar_t *)malloc((size_t)need * sizeof(wchar_t));
    if (out == NULL) return NULL;
    if (MultiByteToWideChar(CP_UTF8, 0, text, -1, out, need) <= 0) {
        free(out);
        return NULL;
    }
    return out;
}

int dswan_http_request(const char *method, const char *url, char *resp_buf, int resp_cap, int timeout_ms)
{
    dswan_url_parts parts;
    wchar_t *w_host = NULL;
    wchar_t *w_path = NULL;
    wchar_t *w_method = NULL;
    HINTERNET session = NULL;
    HINTERNET conn = NULL;
    HINTERNET req = NULL;
    DWORD status = 0;
    DWORD status_len = (DWORD)sizeof(status);
    DWORD timeout;
    int result = -1;

    if (resp_buf != NULL && resp_cap > 0) resp_buf[0] = '\0';
    if (method == NULL || method[0] == '\0') method = "GET";
    if (dswan_parse_url(url, &parts) != 0) return -1;

    timeout = (timeout_ms > 0) ? (DWORD)timeout_ms : 10000u;

    w_host = dswan_to_wide(parts.host);
    w_path = dswan_to_wide(parts.path);
    w_method = dswan_to_wide(method);
    if (w_host == NULL || w_path == NULL || w_method == NULL) goto cleanup;

    session = WinHttpOpen(L"dswan-client/2.0", WINHTTP_ACCESS_TYPE_DEFAULT_PROXY,
                          WINHTTP_NO_PROXY_NAME, WINHTTP_NO_PROXY_BYPASS, 0);
    if (session == NULL) goto cleanup;
    WinHttpSetTimeouts(session, (int)timeout, (int)timeout, (int)timeout, (int)timeout);

    conn = WinHttpConnect(session, w_host, (INTERNET_PORT)parts.port, 0);
    if (conn == NULL) goto cleanup;

    req = WinHttpOpenRequest(conn, w_method, w_path, NULL, WINHTTP_NO_REFERER,
                             WINHTTP_DEFAULT_ACCEPT_TYPES,
                             parts.secure ? WINHTTP_FLAG_SECURE : 0);
    if (req == NULL) goto cleanup;
    WinHttpSetTimeouts(req, (int)timeout, (int)timeout, (int)timeout, (int)timeout);

    if (!WinHttpSendRequest(req, WINHTTP_NO_ADDITIONAL_HEADERS, 0,
                            WINHTTP_NO_REQUEST_DATA, 0, 0, 0)) {
        goto cleanup;
    }
    if (!WinHttpReceiveResponse(req, NULL)) goto cleanup;

    if (!WinHttpQueryHeaders(req, WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
                             WINHTTP_HEADER_NAME_BY_INDEX, &status, &status_len,
                             WINHTTP_NO_HEADER_INDEX)) {
        goto cleanup;
    }

    if (resp_buf != NULL && resp_cap > 1) {
        DWORD total = 0;
        for (;;) {
            DWORD got = 0;
            DWORD room = (DWORD)(resp_cap - 1) - total;
            if (room == 0) break;
            if (!WinHttpReadData(req, resp_buf + total, room, &got)) break;
            if (got == 0) break;
            total += got;
        }
        resp_buf[total] = '\0';
    }

    result = (int)status;

cleanup:
    if (req != NULL) WinHttpCloseHandle(req);
    if (conn != NULL) WinHttpCloseHandle(conn);
    if (session != NULL) WinHttpCloseHandle(session);
    free(w_host);
    free(w_path);
    free(w_method);
    return result;
}

#elif defined(__ANDROID__) || defined(DSWAN_HTTP_USE_BSD)

/*
 * ---------------------------------------------------------------------------
 * Android / BSD socket HTTP/1.1 客户端
 * ---------------------------------------------------------------------------
 * ds-wan-net 的信令只需要很小的 HTTP 子集，这里不引入 libcurl / curl(1)：
 *   - 内置客户端仅 http://；https:// 交给托管层通过 dswan_http_set_request_hook
 *     注册的钩子（Android 用系统网络栈），未注册钩子时记录日志并返回 -1
 *   - getaddrinfo 解析 DNS（IPv4 优先，再试 IPv6）
 *   - 连接/发送/接收共用一个总截止时间（timeout_ms，<=0 时默认 10000ms）
 *   - 支持 Content-Length、Transfer-Encoding: chunked、读到关闭三种响应体
 *   - 返回 HTTP 状态码；响应体写入 resp_buf 并以 NUL 结尾，超出 resp_cap-1 截断
 *   - 无法得到 HTTP 响应（DNS/连接/发送/解析状态行失败）返回 -1
 *   - 无任何共享可变状态：transport 信令线程与主线程可并发调用
 *   - send 使用 MSG_NOSIGNAL（并尝试 SO_NOSIGPIPE）避免 SIGPIPE 杀进程
 *   - 线程栈上不分配大缓冲区（reader 2KB + 请求 4.6KB + 行 1KB），其余用堆
 *
 * 注意：getaddrinfo 本身是阻塞调用，其耗时不受 timeout_ms 约束（Android 解析器
 * 有自己的超时）；timeout_ms 约束 connect 之后的全部网络 I/O。
 * ---------------------------------------------------------------------------
 */

#include <errno.h>
#include <limits.h>
#include <stdarg.h>
#include <stdint.h>

#ifdef _WIN32
#include <winsock2.h>
#include <ws2tcpip.h>
#include <windows.h>
typedef SOCKET dswan_http_sock_t;
#define DSWAN_HTTP_INVALID_SOCK INVALID_SOCKET
#define dswan_http_close_sock closesocket
#define dswan_http_sock_error() ((int)WSAGetLastError())
#define DSWAN_HTTP_RETRY(e) ((e) == WSAEWOULDBLOCK || (e) == WSAEINPROGRESS || (e) == WSAEINTR)
#else
#include <sys/types.h>
#include <sys/socket.h>
#include <sys/select.h>
#include <netinet/in.h>
#include <netdb.h>
#include <fcntl.h>
#include <unistd.h>
#include <time.h>
typedef int dswan_http_sock_t;
#define DSWAN_HTTP_INVALID_SOCK (-1)
#define dswan_http_close_sock close
#define dswan_http_sock_error() errno
/* A non-blocking connect() reports EINPROGRESS on Linux/Android.  On Winsock
 * WSAEINPROGRESS == WSAEWOULDBLOCK so the old test happened to work on the
 * MinGW host only; bionic's EINPROGRESS (115) is distinct and must be retried
 * via select() + SO_ERROR like EAGAIN. */
#define DSWAN_HTTP_RETRY(e) ((e) == EAGAIN || (e) == EWOULDBLOCK || (e) == EINPROGRESS || (e) == EINTR)
#endif

#ifndef MSG_NOSIGNAL
#define MSG_NOSIGNAL 0
#endif
#define DSWAN_HTTP_SEND_FLAGS MSG_NOSIGNAL

#ifdef __ANDROID__
#include <android/log.h>
#endif

static void dswan_http_log(const char *fmt, ...)
{
    char msg[384];
    va_list ap;

    va_start(ap, fmt);
    vsnprintf(msg, sizeof(msg), fmt, ap);
    va_end(ap);
#ifdef __ANDROID__
    __android_log_print(ANDROID_LOG_WARN, "dswan_http", "%s", msg);
#else
    fprintf(stderr, "[dswan_http] %s\n", msg);
#endif
}

static uint64_t dswan_http_now_ms(void)
{
#ifdef _WIN32
    return (uint64_t)GetTickCount64();
#else
    struct timespec ts;
    if (clock_gettime(CLOCK_MONOTONIC, &ts) != 0) {
        return (uint64_t)time(NULL) * 1000u;
    }
    return (uint64_t)ts.tv_sec * 1000u + (uint64_t)(ts.tv_nsec / 1000000L);
#endif
}

typedef struct {
    int secure;
    char host[256];
    int ipv6_literal;
    unsigned short port;
    char path[2048];
} dswan_http_url;

static int dswan_http_parse_url(const char *url, dswan_http_url *out)
{
    const char *auth;
    const char *slash;
    const char *hash;
    const char *at;
    const char *p;
    size_t auth_len;
    char authority[300];
    char *colon;

    if (url == NULL || out == NULL) return -1;
    memset(out, 0, sizeof(*out));

    if (strncmp(url, "http://", 7) == 0) {
        out->secure = 0;
        auth = url + 7;
    } else if (strncmp(url, "https://", 8) == 0) {
        out->secure = 1;
        auth = url + 8;
    } else {
        return -1;
    }

    slash = strchr(auth, '/');
    hash = strchr(auth, '#');
    if (hash != NULL && (slash == NULL || hash < slash)) slash = hash;
    auth_len = (slash != NULL) ? (size_t)(slash - auth) : strlen(auth);
    if (auth_len == 0 || auth_len >= sizeof(authority)) return -1;
    memcpy(authority, auth, auth_len);
    authority[auth_len] = '\0';

    /* 拒绝 authority 中的空白/控制字符，避免请求头注入。 */
    for (p = authority; *p != '\0'; ++p) {
        unsigned char c = (unsigned char)*p;
        if (c <= 0x20 || c == 0x7f) return -1;
    }
    /* 可选 userinfo：ds-wan-net 不用，但保持与 WinHTTP 分支相近的容错。 */
    at = strrchr(authority, '@');
    if (at != NULL) {
        memmove(authority, at + 1, strlen(at + 1) + 1);
    }

    out->port = out->secure ? 443 : 80;
    if (authority[0] == '[') {
        char *close = strchr(authority, ']');
        if (close == NULL || close == authority + 1) return -1;
        *close = '\0';
        if (close[1] == ':') {
            char *endp = NULL;
            long port = strtol(close + 2, &endp, 10);
            if (endp == close + 2 || *endp != '\0' || port <= 0 || port > 65535) return -1;
            out->port = (unsigned short)port;
        } else if (close[1] != '\0') {
            return -1;
        }
        out->ipv6_literal = 1;
        if (strlen(authority + 1) >= sizeof(out->host)) return -1;
        strcpy(out->host, authority + 1);
    } else {
        colon = strrchr(authority, ':');
        if (colon != NULL) {
            char *endp = NULL;
            long port;
            if (strchr(authority, ':') != colon) return -1; /* 未加方括号的 IPv6 字面量 */
            *colon = '\0';
            port = strtol(colon + 1, &endp, 10);
            if (endp == colon + 1 || *endp != '\0' || port <= 0 || port > 65535) return -1;
            out->port = (unsigned short)port;
        }
        if (authority[0] == '\0' || strlen(authority) >= sizeof(out->host)) return -1;
        strcpy(out->host, authority);
    }

    if (slash != NULL && slash[0] == '/') {
        size_t len;
        const char *h = strchr(slash, '#');
        len = (h != NULL) ? (size_t)(h - slash) : strlen(slash);
        if (len == 0) {
            strcpy(out->path, "/");
        } else {
            if (len >= sizeof(out->path)) return -1;
            memcpy(out->path, slash, len);
            out->path[len] = '\0';
        }
    } else {
        strcpy(out->path, "/");
    }
    /* 请求行里不能出现控制字符。 */
    for (p = out->path; *p != '\0'; ++p) {
        unsigned char c = (unsigned char)*p;
        if (c < 0x20 || c == 0x7f) return -1;
    }
    return 0;
}

static int dswan_http_method_ok(const char *m)
{
    if (m == NULL || m[0] == '\0') return 0;
    for (; *m != '\0'; ++m) {
        if (*m < 'A' || *m > 'Z') return 0;
    }
    return 1;
}

static int dswan_http_ieq(const char *a, const char *b)
{
    while (*a != '\0' && *b != '\0') {
        unsigned char ca = (unsigned char)*a++;
        unsigned char cb = (unsigned char)*b++;
        if (ca >= 'A' && ca <= 'Z') ca = (unsigned char)(ca - 'A' + 'a');
        if (cb >= 'A' && cb <= 'Z') cb = (unsigned char)(cb - 'A' + 'a');
        if (ca != cb) return 0;
    }
    return (*a == '\0' && *b == '\0') ? 1 : 0;
}

static int dswan_http_contains_ci(const char *haystack, const char *needle)
{
    size_t nl = strlen(needle);
    if (nl == 0) return 1;
    for (; *haystack != '\0'; ++haystack) {
        size_t i;
        for (i = 0; i < nl; ++i) {
            unsigned char a = (unsigned char)haystack[i];
            unsigned char b = (unsigned char)needle[i];
            if (a >= 'A' && a <= 'Z') a = (unsigned char)(a - 'A' + 'a');
            if (b >= 'A' && b <= 'Z') b = (unsigned char)(b - 'A' + 'a');
            if (a != b) break;
        }
        if (i == nl) return 1;
    }
    return 0;
}

static int dswan_http_set_nonblocking(dswan_http_sock_t sock)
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

/* 返回 1=就绪，0=截止时间到，-1=select 错误。 */
static int dswan_http_wait(dswan_http_sock_t sock, int for_write, uint64_t deadline_ms)
{
    for (;;) {
        uint64_t now = dswan_http_now_ms();
        int64_t remain;
        fd_set set;
        struct timeval tv;
        int rc;

        if (now >= deadline_ms) return 0;
        remain = (int64_t)(deadline_ms - now);
        if (remain > 3600000) remain = 3600000;
        FD_ZERO(&set);
        FD_SET(sock, &set);
        tv.tv_sec = (long)(remain / 1000);
        tv.tv_usec = (long)((remain % 1000) * 1000);
#ifdef _WIN32
        rc = select(0, for_write ? NULL : &set, for_write ? &set : NULL, NULL, &tv);
#else
        rc = select((int)sock + 1, for_write ? NULL : &set, for_write ? &set : NULL, NULL, &tv);
#endif
        if (rc > 0) return 1;
        if (rc == 0) return 0;
        {
            int e = dswan_http_sock_error();
#ifdef _WIN32
            if (e == WSAEINTR) continue;
#else
            if (e == EINTR) continue;
#endif
            (void)e;
            return -1;
        }
    }
}

static dswan_http_sock_t dswan_http_connect(const dswan_http_url *u, uint64_t deadline_ms)
{
    struct addrinfo hints;
    struct addrinfo *result = NULL;
    struct addrinfo *ai;
    char port_text[16];
    int rc;
    int pass;
    int last_err = 0;
    dswan_http_sock_t sock = DSWAN_HTTP_INVALID_SOCK;

    memset(&hints, 0, sizeof(hints));
    hints.ai_family = AF_UNSPEC;
    hints.ai_socktype = SOCK_STREAM;
    hints.ai_protocol = IPPROTO_TCP;
    snprintf(port_text, sizeof(port_text), "%u", (unsigned)u->port);

    rc = getaddrinfo(u->host, port_text, &hints, &result);
    if (rc != 0 || result == NULL) {
        dswan_http_log("DNS resolve failed for host \"%s\" (getaddrinfo=%d)", u->host, rc);
        if (result != NULL) freeaddrinfo(result);
        return DSWAN_HTTP_INVALID_SOCK;
    }

    /* 先试 IPv4 再试 IPv6：移动网络下 IPv6 常不可达，避免把整个超时耗在 v6 上。 */
    for (pass = 0; pass < 2 && sock == DSWAN_HTTP_INVALID_SOCK; ++pass) {
        for (ai = result; ai != NULL; ai = ai->ai_next) {
            int so_err = 0;
            socklen_t so_len = (socklen_t)sizeof(so_err);
            int connected = 0;

            if (pass == 0 && ai->ai_family != AF_INET) continue;
            if (pass == 1 && ai->ai_family == AF_INET) continue;

            sock = socket(ai->ai_family, ai->ai_socktype, ai->ai_protocol);
            if (sock == DSWAN_HTTP_INVALID_SOCK) {
                last_err = dswan_http_sock_error();
                continue;
            }
#ifdef SO_NOSIGPIPE
            {
                int one = 1;
                (void)setsockopt(sock, SOL_SOCKET, SO_NOSIGPIPE,
                                 (const char *)&one, (socklen_t)sizeof(one));
            }
#endif
            if (dswan_http_set_nonblocking(sock) != 0) {
                last_err = dswan_http_sock_error();
                dswan_http_close_sock(sock);
                sock = DSWAN_HTTP_INVALID_SOCK;
                continue;
            }
            rc = connect(sock, ai->ai_addr, (int)ai->ai_addrlen);
            if (rc == 0) {
                connected = 1;
            } else {
                int e = dswan_http_sock_error();
                if (DSWAN_HTTP_RETRY(e)) {
                    int w = dswan_http_wait(sock, 1, deadline_ms);
                    if (w == 1) {
                        so_err = 0;
                        so_len = (socklen_t)sizeof(so_err);
                        if (getsockopt(sock, SOL_SOCKET, SO_ERROR, (char *)&so_err, &so_len) == 0 &&
                            so_err == 0) {
                            connected = 1;
                        } else {
                            last_err = so_err;
                        }
                    } else {
                        last_err = (w == 0) ? -1 : dswan_http_sock_error();
                    }
                } else {
                    last_err = e;
                }
            }
            if (connected) break;
            dswan_http_close_sock(sock);
            sock = DSWAN_HTTP_INVALID_SOCK;
            if (dswan_http_now_ms() >= deadline_ms) break;
        }
    }
    freeaddrinfo(result);
    if (sock == DSWAN_HTTP_INVALID_SOCK) {
        dswan_http_log("connect failed for host \"%s\" port %u (err=%d)",
                       u->host, (unsigned)u->port, last_err);
    }
    return sock;
}

static int dswan_http_send_all(dswan_http_sock_t sock, const char *data, size_t len,
                               uint64_t deadline_ms)
{
    size_t sent_total = 0;

    while (sent_total < len) {
        size_t remain = len - sent_total;
        int n = (remain > 65536u) ? 65536 : (int)remain;
        int sent = send(sock, data + sent_total, n, DSWAN_HTTP_SEND_FLAGS);
        if (sent > 0) {
            sent_total += (size_t)sent;
            continue;
        }
        if (sent < 0) {
            int e = dswan_http_sock_error();
            if (DSWAN_HTTP_RETRY(e)) {
                if (dswan_http_wait(sock, 1, deadline_ms) == 1) continue;
                return -1;
            }
            return -1;
        }
        if (dswan_http_wait(sock, 1, deadline_ms) != 1) return -1;
    }
    return 0;
}

/* 带缓冲的响应读取器：2KB 内部缓冲 + 非阻塞 recv + select 超时。 */
typedef struct {
    dswan_http_sock_t sock;
    uint64_t deadline_ms;
    unsigned char buf[2048];
    size_t pos;
    size_t len;
    int eof;
    int error;
} dswan_http_reader;

/* 返回 1=有新数据，0=对端关闭，-1=超时/错误。 */
static int dswan_http_reader_fill(dswan_http_reader *r)
{
    if (r->pos < r->len) return 1;
    for (;;) {
        int n;
        int w = dswan_http_wait(r->sock, 0, r->deadline_ms);
        if (w != 1) {
            r->error = 1;
            return -1;
        }
        n = recv(r->sock, (char *)r->buf, (int)sizeof(r->buf), 0);
        if (n > 0) {
            r->pos = 0;
            r->len = (size_t)n;
            return 1;
        }
        if (n == 0) {
            r->eof = 1;
            return 0;
        }
        {
            int e = dswan_http_sock_error();
            if (DSWAN_HTTP_RETRY(e)) continue;
            r->error = 1;
            return -1;
        }
    }
}

/* 返回读到的字节数（1..max），0=EOF，-1=超时/错误。 */
static int dswan_http_reader_read(dswan_http_reader *r, unsigned char *dst, size_t max)
{
    size_t n;

    if (max == 0) return 0;
    if (r->pos >= r->len) {
        int f = dswan_http_reader_fill(r);
        if (f <= 0) return f;
    }
    n = r->len - r->pos;
    if (n > max) n = max;
    memcpy(dst, r->buf + r->pos, n);
    r->pos += n;
    return (int)n;
}

/* 读取一行（去掉 CRLF/LF）；返回长度（>=0），-1=EOF/超时/行过长。 */
static int dswan_http_reader_line(dswan_http_reader *r, char *out, size_t cap)
{
    size_t n = 0;

    if (cap == 0) return -1;
    for (;;) {
        int c;
        if (r->pos >= r->len) {
            int f = dswan_http_reader_fill(r);
            if (f <= 0) return -1;
        }
        c = (int)r->buf[r->pos++];
        if (c == '\n') break;
        if (n + 1 >= cap) return -1;
        out[n++] = (char)c;
    }
    if (n > 0 && out[n - 1] == '\r') n -= 1;
    out[n] = '\0';
    return (int)n;
}

typedef struct {
    char *buf;
    int cap;
    size_t stored;
} dswan_http_sink;

static void dswan_http_sink_write(dswan_http_sink *s, const unsigned char *data, size_t len)
{
    size_t room;

    if (s->buf == NULL || s->cap <= 1 || s->stored >= (size_t)(s->cap - 1)) return;
    room = (size_t)(s->cap - 1) - s->stored;
    if (room > len) room = len;
    memcpy(s->buf + s->stored, data, room);
    s->stored += room;
}

/* 读取并丢弃/保存 `remaining` 字节；返回实际消费的字节数（EOF/超时可能提前结束）。 */
static uint64_t dswan_http_read_fixed(dswan_http_reader *r, dswan_http_sink *sink,
                                      uint64_t remaining)
{
    unsigned char chunk[2048];
    uint64_t done = 0;

    while (remaining > 0) {
        size_t want = (remaining > (uint64_t)sizeof(chunk)) ? sizeof(chunk) : (size_t)remaining;
        int n = dswan_http_reader_read(r, chunk, want);
        if (n <= 0) break;
        dswan_http_sink_write(sink, chunk, (size_t)n);
        remaining -= (uint64_t)n;
        done += (uint64_t)n;
    }
    return done;
}

static void dswan_http_read_to_eof(dswan_http_reader *r, dswan_http_sink *sink)
{
    unsigned char chunk[2048];
    int n;

    while ((n = dswan_http_reader_read(r, chunk, sizeof(chunk))) > 0) {
        dswan_http_sink_write(sink, chunk, (size_t)n);
    }
}

static void dswan_http_read_chunked(dswan_http_reader *r, dswan_http_sink *sink)
{
    char line[512];

    for (;;) {
        int len = dswan_http_reader_line(r, line, sizeof(line));
        char *endp = NULL;
        char *semi;
        char *p;
        unsigned long long chunk_size;
        int i;

        if (len < 0) return;
        p = line;
        while (*p == ' ' || *p == '\t') p++;
        if (*p == '\0') return;
        semi = strchr(p, ';'); /* 忽略 chunk extension */
        if (semi != NULL) *semi = '\0';
        chunk_size = strtoull(p, &endp, 16);
        if (endp == p) return;
        while (*endp == ' ' || *endp == '\t') endp++;
        if (*endp != '\0') return;
        if (chunk_size == 0) {
            /* trailer 段：读到空行为止（有上限，避免异常服务器拖死）。 */
            for (i = 0; i < 64; ++i) {
                int tl = dswan_http_reader_line(r, line, sizeof(line));
                if (tl <= 0) break;
            }
            return;
        }
        if (chunk_size > 0x7fffffffULL) return;
        if (dswan_http_read_fixed(r, sink, (uint64_t)chunk_size) < (uint64_t)chunk_size) return;
        /* chunk 数据后面跟着 CRLF。 */
        if (dswan_http_reader_line(r, line, sizeof(line)) < 0) return;
    }
}

/*
 * 托管层 HTTP 钩子：dswan_http_request 遇到 https:// 时同步调用。
 * 指针赋值在目标平台上对齐且原子；读一次到局部变量后再调用，避免并发修改。
 */
static dswan_http_request_fn g_dswan_http_hook = NULL;

void dswan_http_set_request_hook(dswan_http_request_fn hook)
{
    g_dswan_http_hook = hook;
}

int dswan_http_request(const char *method, const char *url, char *resp_buf, int resp_cap,
                       int timeout_ms)
{
    dswan_http_url u;
    dswan_http_sock_t sock = DSWAN_HTTP_INVALID_SOCK;
    dswan_http_reader reader;
    dswan_http_sink sink;
    uint64_t deadline_ms;
    char request[4608];
    char line[1024];
    char host_header[300];
    int status = -1;
    int result = -1;
    int chunked = 0;
    int has_length = 0;
    unsigned long long content_length = 0;
    int is_head;
    int n;

    if (resp_buf != NULL && resp_cap > 0) resp_buf[0] = '\0';
    if (method == NULL || method[0] == '\0') method = "GET";
    if (!dswan_http_method_ok(method)) method = "GET";
    if (url == NULL || url[0] == '\0') return -1;
    if (dswan_http_parse_url(url, &u) != 0) {
        dswan_http_log("unsupported or malformed URL (only http:// is supported)");
        return -1;
    }
    if (u.secure) {
        dswan_http_request_fn hook = g_dswan_http_hook;
        if (hook != NULL) {
            dswan_http_log("https:// request delegated to host HTTP hook (host \"%s\")", u.host);
            return hook(method, url, resp_buf, resp_cap, timeout_ms);
        }
        dswan_http_log("https:// is not supported by the built-in Android HTTP client "
                       "(host \"%s\"); use http://", u.host);
        return -1;
    }

    if (u.ipv6_literal) {
        if (u.port == 80) {
            snprintf(host_header, sizeof(host_header), "[%s]", u.host);
        } else {
            snprintf(host_header, sizeof(host_header), "[%s]:%u", u.host, (unsigned)u.port);
        }
    } else if (u.port == 80) {
        snprintf(host_header, sizeof(host_header), "%s", u.host);
    } else {
        snprintf(host_header, sizeof(host_header), "%s:%u", u.host, (unsigned)u.port);
    }

    /* 信令请求均无请求体；Content-Length: 0 让 Node/HTTP 服务器明确结束请求。 */
    n = snprintf(request, sizeof(request),
                 "%s %s HTTP/1.1\r\n"
                 "Host: %s\r\n"
                 "User-Agent: dswan-client/2.0\r\n"
                 "Accept: */*\r\n"
                 "Accept-Encoding: identity\r\n"
                 "Connection: close\r\n"
                 "Content-Length: 0\r\n"
                 "\r\n",
                 method, u.path, host_header);
    if (n <= 0 || (size_t)n >= sizeof(request)) {
        dswan_http_log("request header too large");
        return -1;
    }

#ifdef _WIN32
    {
        WSADATA wsa;
        if (WSAStartup(MAKEWORD(2, 2), &wsa) != 0) {
            dswan_http_log("WSAStartup failed");
            return -1;
        }
    }
#endif

    deadline_ms = dswan_http_now_ms() + (uint64_t)((timeout_ms > 0) ? timeout_ms : 10000);

    sock = dswan_http_connect(&u, deadline_ms);
    if (sock == DSWAN_HTTP_INVALID_SOCK) goto cleanup;

    if (dswan_http_send_all(sock, request, (size_t)n, deadline_ms) != 0) {
        dswan_http_log("send request failed for host \"%s\" (err=%d)",
                       u.host, dswan_http_sock_error());
        goto cleanup;
    }

    memset(&reader, 0, sizeof(reader));
    reader.sock = sock;
    reader.deadline_ms = deadline_ms;

    /* 状态行 + 响应头；跳过 100/102/103 中间响应。 */
    for (;;) {
        int len;
        int header_count = 0;
        char *p;
        char *colon;
        char *name;
        char *value;

        chunked = 0;
        has_length = 0;
        content_length = 0;

        len = dswan_http_reader_line(&reader, line, sizeof(line));
        if (len < 0) {
            dswan_http_log("timed out or connection closed while reading response from \"%s\"",
                           u.host);
            goto cleanup;
        }
        if (strncmp(line, "HTTP/", 5) != 0) {
            dswan_http_log("malformed HTTP status line from \"%s\"", u.host);
            goto cleanup;
        }
        p = strchr(line, ' ');
        if (p == NULL) {
            dswan_http_log("malformed HTTP status line from \"%s\"", u.host);
            goto cleanup;
        }
        while (*p == ' ' || *p == '\t') p++;
        {
            char *endp = NULL;
            long code = strtol(p, &endp, 10);
            if (endp == p || code < 100 || code > 599) {
                dswan_http_log("malformed HTTP status code from \"%s\"", u.host);
                goto cleanup;
            }
            status = (int)code;
        }

        for (;;) {
            len = dswan_http_reader_line(&reader, line, sizeof(line));
            if (len < 0) {
                dswan_http_log("timed out or connection closed while reading headers from \"%s\"",
                               u.host);
                goto cleanup;
            }
            if (len == 0) break;
            if (++header_count > 128) {
                dswan_http_log("too many response headers from \"%s\"", u.host);
                goto cleanup;
            }
            colon = strchr(line, ':');
            if (colon == NULL) continue;
            *colon = '\0';
            name = line;
            value = colon + 1;
            while (*value == ' ' || *value == '\t') value++;
            if (dswan_http_ieq(name, "Transfer-Encoding")) {
                if (dswan_http_contains_ci(value, "chunked")) chunked = 1;
            } else if (dswan_http_ieq(name, "Content-Length")) {
                char *endp = NULL;
                unsigned long long v = strtoull(value, &endp, 10);
                if (endp != value && v <= 0x7fffffffULL) {
                    has_length = 1;
                    content_length = v;
                }
            }
        }
        if (status == 100 || status == 102 || status == 103) continue;
        break;
    }

    is_head = dswan_http_ieq(method, "HEAD");
    sink.buf = resp_buf;
    sink.cap = resp_cap;
    sink.stored = 0;

    if (!is_head && status != 204 && status != 304 && !(status >= 100 && status < 200)) {
        if (chunked) {
            dswan_http_read_chunked(&reader, &sink);
        } else if (has_length) {
            (void)dswan_http_read_fixed(&reader, &sink, (uint64_t)content_length);
        } else {
            dswan_http_read_to_eof(&reader, &sink);
        }
    }
    if (resp_buf != NULL && resp_cap > 0) resp_buf[sink.stored] = '\0';
    result = status;

cleanup:
    if (sock != DSWAN_HTTP_INVALID_SOCK) dswan_http_close_sock(sock);
#ifdef _WIN32
    WSACleanup();
#endif
    return result;
}

#else /* !_WIN32 && !__ANDROID__ && !DSWAN_HTTP_USE_BSD: generic POSIX curl(1) fallback */

#include <unistd.h>

/* 单引号包裹并转义，避免 query 中的 shell 元字符被解释。 */
static void dswan_shell_quote(const char *in, char *out, size_t cap)
{
    size_t used = 0;
    const unsigned char *p = (const unsigned char *)in;

    if (cap < 3) {
        if (cap > 0) out[0] = '\0';
        return;
    }
    out[used++] = '\'';
    while (*p != '\0' && used + 5 < cap) {
        if (*p == '\'') {
            memcpy(out + used, "'\\''", 4);
            used += 4;
        } else {
            out[used++] = (char)*p;
        }
        p += 1;
    }
    out[used++] = '\'';
    out[used] = '\0';
}

int dswan_http_request(const char *method, const char *url, char *resp_buf, int resp_cap, int timeout_ms)
{
    char body_path[] = "/tmp/dswan_http_XXXXXX";
    char cmd[8192];
    char quoted[4096];
    char status_text[32];
    FILE *pipe = NULL;
    FILE *body = NULL;
    int fd;
    int status;
    int http_code;
    int rc = -1;
    int timeout_sec;

    if (resp_buf != NULL && resp_cap > 0) resp_buf[0] = '\0';
    if (url == NULL || url[0] == '\0') return -1;
    if (method == NULL || method[0] == '\0') method = "GET";
    /* 只接受纯大写字母方法名，杜绝命令拼接。 */
    if (strspn(method, "ABCDEFGHIJKLMNOPQRSTUVWXYZ") != strlen(method)) method = "GET";

    timeout_sec = (timeout_ms > 0) ? (timeout_ms + 999) / 1000 : 10;

    fd = mkstemp(body_path);
    if (fd < 0) return -1;
    close(fd);

    dswan_shell_quote(url, quoted, sizeof(quoted));
    status = snprintf(cmd, sizeof(cmd),
                      "curl -sS -X %s -m %d -o %s -w '%%{http_code}' %s 2>/dev/null",
                      method, timeout_sec, body_path, quoted);
    if (status <= 0 || (size_t)status >= sizeof(cmd)) {
        unlink(body_path);
        return -1;
    }

    pipe = popen(cmd, "r");
    if (pipe == NULL) {
        unlink(body_path);
        return -1;
    }

    status_text[0] = '\0';
    if (fgets(status_text, (int)sizeof(status_text), pipe) == NULL) status_text[0] = '\0';
    if (pclose(pipe) != 0) {
        unlink(body_path);
        return -1;
    }

    http_code = atoi(status_text);
    if (http_code <= 0) {
        unlink(body_path);
        return -1;
    }

    body = fopen(body_path, "rb");
    if (body != NULL) {
        if (resp_buf != NULL && resp_cap > 1) {
            size_t got = fread(resp_buf, 1, (size_t)(resp_cap - 1), body);
            resp_buf[got] = '\0';
        }
        fclose(body);
    }

    unlink(body_path);
    rc = http_code;
    return rc;
}

#endif /* _WIN32 (WinHTTP) / __ANDROID__||DSWAN_HTTP_USE_BSD (BSD sockets) / POSIX (curl) */
