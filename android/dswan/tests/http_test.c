/*
 * http_test.c -- host test harness for the Android BSD-socket HTTP/1.1 client
 * in android/dswan/client/src/dswan_http.c.
 *
 * Build (MinGW-w64 gcc, Windows host):
 *   gcc -O2 -std=c11 -DDSWAN_HTTP_USE_BSD -I..\client\include ..\client\src\dswan_http.c http_test.c -lws2_32 -o http_test.exe
 * Build (Android x86_64 / arm64, run on device/emulator; e.g. against a fixture
 * bound to 0.0.0.0 and reached via http://10.0.2.2:18987):
 *   clang --target=x86_64-linux-android28 -O2 -std=c11 -I..\client\include dswan_http.c http_test.c -llog -o http_test
 *
 * Usage: http_test.exe <local_base_url> [remote_base_url] [ipv6_base_url]
 *   e.g. http_test.exe http://127.0.0.1:18987 http://ffzsws.top:8787 http://[::1]:18988
 *
 * The local fixture server (http_fixture_server.cjs) must be running. Remote
 * tests run only when a remote base URL is given. Exit code 0 iff all fail=0.
 */
#ifdef _WIN32
#define _WIN32_WINNT 0x0601
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#else
#define _POSIX_C_SOURCE 200809L
#include <time.h>
#include <pthread.h>
#include <unistd.h>
#endif

#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <stdint.h>

#include "dswan_http.h"

static int g_pass = 0;
static int g_fail = 0;
static char g_local[256];
static char g_remote[256];
static char g_ipv6[256];
static int g_has_remote = 0;
static int g_has_ipv6 = 0;

static uint64_t now_ms(void)
{
#ifdef _WIN32
    return (uint64_t)GetTickCount64();
#else
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return (uint64_t)ts.tv_sec * 1000u + (uint64_t)(ts.tv_nsec / 1000000);
#endif
}

static void check(const char *name, int cond, const char *detail)
{
    if (cond) {
        g_pass++;
        printf("PASS  %s\n", name);
    } else {
        g_fail++;
        printf("FAIL  %s  %s\n", name, detail != NULL ? detail : "");
    }
}

/* Escape a body for one-line diagnostics. */
static const char *show(const char *s, char *tmp, size_t cap)
{
    size_t i = 0, o = 0;
    if (cap == 0) return "";
    for (; s[i] != '\0' && o + 5 < cap; ++i) {
        unsigned char c = (unsigned char)s[i];
        if (c >= 0x20 && c < 0x7f) {
            tmp[o++] = (char)c;
        } else {
            o += (size_t)snprintf(tmp + o, cap - o, "\\x%02x", c);
        }
    }
    tmp[o] = '\0';
    return tmp;
}

static void expect_body(const char *name, int rc, int want_rc, const char *buf, const char *want)
{
    char msg[600];
    char tmp[300];
    if (rc == want_rc && strcmp(buf, want) == 0) {
        check(name, 1, NULL);
    } else {
        snprintf(msg, sizeof(msg), "rc=%d (want %d) body=\"%s\" (want \"%s\")",
                 rc, want_rc, show(buf, tmp, sizeof(tmp)), want);
        check(name, 0, msg);
    }
}

/* ------------------------------------------------------------------ tests */

static void test_local(void)
{
    char url[512];
    char buf[16384];
    char msg[700];
    int rc, i;
    uint64_t t0, el;

    /* simple Content-Length */
    memset(buf, 0, sizeof(buf));
    snprintf(url, sizeof(url), "%s/length", g_local);
    t0 = now_ms();
    rc = dswan_http_request("GET", url, buf, sizeof(buf), 3000);
    el = now_ms() - t0;
    expect_body("length: 200 + body", rc, 200, buf, "hello world");
    check("length: elapsed < 2000ms", el < 2000, "too slow");

    /* chunked with chunk extension and trailer */
    snprintf(url, sizeof(url), "%s/chunked", g_local);
    rc = dswan_http_request("GET", url, buf, sizeof(buf), 3000);
    expect_body("chunked: 3 chunks + ext + trailer", rc, 200, buf, "hello chunked world");

    /* close-delimited body */
    snprintf(url, sizeof(url), "%s/close", g_local);
    rc = dswan_http_request("GET", url, buf, sizeof(buf), 3000);
    expect_body("close-delimited: read to EOF", rc, 200, buf, "close-delimited body");

    /* HTTP/1.0, no Content-Length */
    snprintf(url, sizeof(url), "%s/http10", g_local);
    rc = dswan_http_request("GET", url, buf, sizeof(buf), 3000);
    expect_body("http/1.0: body to EOF", rc, 200, buf, "old school");

    /* 204 no body */
    snprintf(url, sizeof(url), "%s/204", g_local);
    rc = dswan_http_request("GET", url, buf, sizeof(buf), 3000);
    expect_body("204: no body", rc, 204, buf, "");

    /* HEAD must not wait for the announced Content-Length body */
    snprintf(url, sizeof(url), "%s/head", g_local);
    t0 = now_ms();
    rc = dswan_http_request("HEAD", url, buf, sizeof(buf), 1500);
    el = now_ms() - t0;
    expect_body("HEAD: 200 empty body", rc, 200, buf, "");
    snprintf(msg, sizeof(msg), "elapsed=%llums", (unsigned long long)el);
    check("HEAD: returns without waiting for body (<800ms)", el < 800, msg);

    /* Content-Length body complete; server keeps socket open 3s */
    snprintf(url, sizeof(url), "%s/keepopen-length", g_local);
    t0 = now_ms();
    rc = dswan_http_request("GET", url, buf, sizeof(buf), 1500);
    el = now_ms() - t0;
    expect_body("keepopen-length: body complete", rc, 200, buf, "keepalive-length-body");
    snprintf(msg, sizeof(msg), "elapsed=%llums", (unsigned long long)el);
    check("keepopen-length: returns once Content-Length read (<800ms)", el < 800, msg);

    /* terminal chunk received; server keeps socket open 3s */
    snprintf(url, sizeof(url), "%s/keepopen-chunked", g_local);
    t0 = now_ms();
    rc = dswan_http_request("GET", url, buf, sizeof(buf), 1500);
    el = now_ms() - t0;
    expect_body("keepopen-chunked: body complete", rc, 200, buf, "keep-open");
    snprintf(msg, sizeof(msg), "elapsed=%llums", (unsigned long long)el);
    check("keepopen-chunked: returns at terminal chunk (<800ms)", el < 800, msg);

    /* body drip-fed one byte every 20ms */
    snprintf(url, sizeof(url), "%s/drip", g_local);
    t0 = now_ms();
    rc = dswan_http_request("GET", url, buf, sizeof(buf), 3000);
    el = now_ms() - t0;
    expect_body("drip: byte-by-byte body", rc, 200, buf, "drip body!!");
    snprintf(msg, sizeof(msg), "elapsed=%llums", (unsigned long long)el);
    check("drip: waited for slow body (>=150ms, <3000ms)", el >= 150 && el < 3000, msg);

    /* server never answers inside the 500ms budget */
    snprintf(url, sizeof(url), "%s/slow", g_local);
    t0 = now_ms();
    rc = dswan_http_request("GET", url, buf, sizeof(buf), 500);
    el = now_ms() - t0;
    snprintf(msg, sizeof(msg), "rc=%d elapsed=%llums", rc, (unsigned long long)el);
    check("timeout: slow server -> -1", rc == -1, msg);
    check("timeout: returns near 500ms budget (400..1600ms)", el >= 400 && el < 1600, msg);

    /* malformed status line */
    snprintf(url, sizeof(url), "%s/garbage", g_local);
    rc = dswan_http_request("GET", url, buf, sizeof(buf), 3000);
    snprintf(msg, sizeof(msg), "rc=%d", rc);
    check("garbage: non-HTTP response -> -1", rc == -1, msg);

    /* Content-Length promises 100, only 10 bytes then EOF -> 200 with partial */
    snprintf(url, sizeof(url), "%s/truncated", g_local);
    rc = dswan_http_request("GET", url, buf, sizeof(buf), 3000);
    expect_body("truncated body: 200 + received prefix", rc, 200, buf, "0123456789");

    /* body larger than caller buffer: truncate + NUL, no overrun */
    {
        struct { char b[32]; unsigned char guard[8]; } tb;
        int guard_ok = 1;
        memset(&tb, 0x5A, sizeof(tb));
        snprintf(url, sizeof(url), "%s/big", g_local);
        rc = dswan_http_request("GET", url, tb.b, 32, 3000);
        for (i = 0; i < 8; ++i) if (tb.guard[i] != 0x5A) guard_ok = 0;
        snprintf(msg, sizeof(msg), "rc=%d strlen=%u guard_ok=%d", rc, (unsigned)strlen(tb.b), guard_ok);
        check("big body: rc=200", rc == 200, msg);
        check("big body: truncated to cap-1 and NUL-terminated", strlen(tb.b) == 31 && tb.b[31] == '\0', msg);
        check("big body: all stored bytes are 'A'", tb.b[0] == 'A' && tb.b[15] == 'A' && tb.b[30] == 'A', msg);
        check("big body: no write past resp_cap (guard intact)", guard_ok, msg);
    }

    /* resp_cap == 1: only NUL, guard intact */
    {
        struct { char b[1]; unsigned char guard[8]; } tb;
        int guard_ok = 1;
        memset(&tb, 0x5A, sizeof(tb));
        snprintf(url, sizeof(url), "%s/length", g_local);
        rc = dswan_http_request("GET", url, tb.b, 1, 3000);
        for (i = 0; i < 8; ++i) if (tb.guard[i] != 0x5A) guard_ok = 0;
        snprintf(msg, sizeof(msg), "rc=%d b0=%d guard_ok=%d", rc, (int)tb.b[0], guard_ok);
        check("resp_cap=1: rc=200, buf[0]=NUL, no overrun", rc == 200 && tb.b[0] == '\0' && guard_ok, msg);
    }

    /* resp_cap == 0: buffer untouched */
    {
        char b[4];
        unsigned char guard[8];
        int guard_ok = 1;
        memset(b, 'Z', sizeof(b));
        memset(guard, 0x5A, sizeof(guard));
        snprintf(url, sizeof(url), "%s/length", g_local);
        rc = dswan_http_request("GET", url, b, 0, 3000);
        for (i = 0; i < 8; ++i) if (guard[i] != 0x5A) guard_ok = 0;
        snprintf(msg, sizeof(msg), "rc=%d b0=%d guard_ok=%d", rc, (int)b[0], guard_ok);
        check("resp_cap=0: rc=200, buffer untouched", rc == 200 && b[0] == 'Z' && guard_ok, msg);
    }

    /* resp_buf == NULL, cap 0: body discarded, status still returned */
    snprintf(url, sizeof(url), "%s/length", g_local);
    rc = dswan_http_request("GET", url, NULL, 0, 3000);
    snprintf(msg, sizeof(msg), "rc=%d", rc);
    check("resp_buf=NULL: rc=200 (body discarded)", rc == 200, msg);

    /* POST with query string preserved verbatim */
    snprintf(url, sizeof(url), "%s/echo-method?x=9&y=two%%20words", g_local);
    rc = dswan_http_request("POST", url, buf, sizeof(buf), 3000);
    expect_body("POST: method + query preserved", rc, 200, buf, "method=POST path=/echo-method?x=9&y=two%20words");

    /* GET echo */
    snprintf(url, sizeof(url), "%s/echo-method?a=1&b=two", g_local);
    rc = dswan_http_request("GET", url, buf, sizeof(buf), 3000);
    expect_body("GET: path + query preserved", rc, 200, buf, "method=GET path=/echo-method?a=1&b=two");

    /* lowercase method is not a valid HTTP token per method_ok -> falls back to GET */
    snprintf(url, sizeof(url), "%s/echo-method?lower=1", g_local);
    rc = dswan_http_request("post", url, buf, sizeof(buf), 3000);
    expect_body("lowercase method: falls back to GET", rc, 200, buf, "method=GET path=/echo-method?lower=1");

    /* NULL / empty method -> GET */
    snprintf(url, sizeof(url), "%s/echo-method?m=null", g_local);
    rc = dswan_http_request(NULL, url, buf, sizeof(buf), 3000);
    expect_body("NULL method: defaults to GET", rc, 200, buf, "method=GET path=/echo-method?m=null");

    /* unknown method token: uppercased and sent as-is */
    snprintf(url, sizeof(url), "%s/echo-method?m=opt", g_local);
    rc = dswan_http_request("OPTIONS", url, buf, sizeof(buf), 3000);
    expect_body("OPTIONS: method passed through", rc, 200, buf, "method=OPTIONS path=/echo-method?m=opt");

    /* 418 + 302 + 404 status codes */
    snprintf(url, sizeof(url), "%s/418", g_local);
    rc = dswan_http_request("GET", url, buf, sizeof(buf), 3000);
    expect_body("418: status + body", rc, 418, buf, "teapot");

    snprintf(url, sizeof(url), "%s/redirect", g_local);
    rc = dswan_http_request("GET", url, buf, sizeof(buf), 3000);
    expect_body("302: returned, not followed", rc, 302, buf, "");

    snprintf(url, sizeof(url), "%s/does-not-exist", g_local);
    rc = dswan_http_request("GET", url, buf, sizeof(buf), 3000);
    expect_body("404: local missing route", rc, 404, buf, "notfound");

    /* 1xx intermediate response skipped */
    snprintf(url, sizeof(url), "%s/100", g_local);
    rc = dswan_http_request("GET", url, buf, sizeof(buf), 3000);
    expect_body("100 Continue: skipped, final 200 parsed", rc, 200, buf, "after continue");

    /* invalid chunk size: reader stops, status kept (documented degraded case) */
    snprintf(url, sizeof(url), "%s/chunk-bad", g_local);
    rc = dswan_http_request("GET", url, buf, sizeof(buf), 3000);
    expect_body("bad chunk size: 200 with empty body", rc, 200, buf, "");

    /* fragment stripped from request-target */
    snprintf(url, sizeof(url), "%s/echo-method?f=1#frag", g_local);
    rc = dswan_http_request("GET", url, buf, sizeof(buf), 3000);
    expect_body("fragment: stripped from request path", rc, 200, buf, "method=GET path=/echo-method?f=1");

    /* URL without path -> "/" */
    snprintf(url, sizeof(url), "%s", g_local);
    rc = dswan_http_request("GET", url, buf, sizeof(buf), 3000);
    expect_body("empty path: uses /", rc, 404, buf, "notfound");

    /* ---- URL / argument validation ---- */
    rc = dswan_http_request("GET", "ftp://127.0.0.1:18987/length", buf, sizeof(buf), 1500);
    snprintf(msg, sizeof(msg), "rc=%d", rc);
    check("bad scheme ftp: -1", rc == -1, msg);

    t0 = now_ms();
    rc = dswan_http_request("GET", "https://127.0.0.1:18987/length", buf, sizeof(buf), 1500);
    el = now_ms() - t0;
    snprintf(msg, sizeof(msg), "rc=%d elapsed=%llums", rc, (unsigned long long)el);
    check("https: -1 immediately (unsupported on Android)", rc == -1 && el < 500, msg);

    rc = dswan_http_request("GET", "http://127.0.0.1:18987/length\r\nX-Injected: 1", buf, sizeof(buf), 1500);
    check("CRLF in URL: -1 (header injection rejected)", rc == -1, msg);
    snprintf(msg, sizeof(msg), "rc=%d", rc);

    rc = dswan_http_request("GET", "http://127.0.0.1:99999/length", buf, sizeof(buf), 1500);
    snprintf(msg, sizeof(msg), "rc=%d", rc);
    check("port 99999: -1", rc == -1, msg);

    rc = dswan_http_request("GET", "http://127.0.0.1:abc/length", buf, sizeof(buf), 1500);
    snprintf(msg, sizeof(msg), "rc=%d", rc);
    check("non-numeric port: -1", rc == -1, msg);

    rc = dswan_http_request("GET", "http://127.0.0.1:/length", buf, sizeof(buf), 1500);
    snprintf(msg, sizeof(msg), "rc=%d", rc);
    check("empty port: -1", rc == -1, msg);

    rc = dswan_http_request("GET", "http://::1:18988/length", buf, sizeof(buf), 1500);
    snprintf(msg, sizeof(msg), "rc=%d", rc);
    check("unbracketed IPv6 literal: -1", rc == -1, msg);

    rc = dswan_http_request("GET", "", buf, sizeof(buf), 1500);
    snprintf(msg, sizeof(msg), "rc=%d", rc);
    check("empty URL: -1", rc == -1, msg);

    rc = dswan_http_request("GET", NULL, buf, sizeof(buf), 1500);
    snprintf(msg, sizeof(msg), "rc=%d", rc);
    check("NULL URL: -1", rc == -1, msg);

    /* connection refused */
    t0 = now_ms();
    rc = dswan_http_request("GET", "http://127.0.0.1:1/length", buf, sizeof(buf), 1000);
    el = now_ms() - t0;
    snprintf(msg, sizeof(msg), "rc=%d elapsed=%llums", rc, (unsigned long long)el);
    check("connection refused: -1 quickly", rc == -1 && el < 1800, msg);

    /* DNS failure (.invalid is guaranteed NXDOMAIN) */
    t0 = now_ms();
    rc = dswan_http_request("GET", "http://dswan-http-test.invalid/health", buf, sizeof(buf), 3000);
    el = now_ms() - t0;
    snprintf(msg, sizeof(msg), "rc=%d elapsed=%llums", rc, (unsigned long long)el);
    check("DNS failure: -1", rc == -1 && el < 15000, msg);

    /* IPv6 literal (optional, fixture server binds ::1:port+1) */
    if (g_has_ipv6) {
        snprintf(url, sizeof(url), "%s/length", g_ipv6);
        t0 = now_ms();
        rc = dswan_http_request("GET", url, buf, sizeof(buf), 3000);
        el = now_ms() - t0;
        expect_body("IPv6 literal: [::1] GET /length", rc, 200, buf, "hello world");
        snprintf(url, sizeof(url), "%s/echo-method?v6=1", g_ipv6);
        rc = dswan_http_request("GET", url, buf, sizeof(buf), 3000);
        expect_body("IPv6 literal: query path", rc, 200, buf, "method=GET path=/echo-method?v6=1");
    }
}

/* ------------------------------- concurrency ------------------------------- */

typedef struct {
    int tid;
    int ok;
    int bad;
    int bad_length;
    int bad_chunked;
    int bad_post;
    char first_err[200];
} thread_arg;

#ifdef _WIN32
static DWORD WINAPI worker(LPVOID param)
#else
static void *worker(void *param)
#endif
{
    thread_arg *a = (thread_arg *)param;
    char url[512];
    char buf[2048];
    char exp[256];
    int i;

    for (i = 0; i < 15; ++i) {
        int rc = -999;
        int good = 0;
        if (i % 3 == 0) {
            snprintf(url, sizeof(url), "%s/length", g_local);
            rc = dswan_http_request("GET", url, buf, sizeof(buf), 4000);
            good = (rc == 200 && strcmp(buf, "hello world") == 0);
        } else if (i % 3 == 1) {
            snprintf(url, sizeof(url), "%s/chunked", g_local);
            rc = dswan_http_request("GET", url, buf, sizeof(buf), 4000);
            good = (rc == 200 && strcmp(buf, "hello chunked world") == 0);
        } else {
            snprintf(url, sizeof(url), "%s/echo-method?t=%d&i=%d", g_local, a->tid, i);
            snprintf(exp, sizeof(exp), "method=POST path=/echo-method?t=%d&i=%d", a->tid, i);
            rc = dswan_http_request("POST", url, buf, sizeof(buf), 4000);
            good = (rc == 200 && strcmp(buf, exp) == 0);
        }
        if (good) {
            a->ok++;
        } else {
            a->bad++;
            if (a->first_err[0] == '\0') {
            if (i % 3 == 0) a->bad_length++;
            else if (i % 3 == 1) a->bad_chunked++;
            else a->bad_post++;
            if (a->first_err[0] == '\0') {
                snprintf(a->first_err, sizeof(a->first_err),
                         "tid=%d i=%d kind=%s rc=%d len=%d body=\"%.120s\"",
                         a->tid, i, (i % 3 == 0) ? "length" : ((i % 3 == 1) ? "chunked" : "post"),
                         rc, (int)strlen(buf), buf);
            }
        }
        }
    }
    return
#ifdef _WIN32
        0;
#else
        NULL;
#endif
}

static void test_concurrency(void)
{
    enum { NTHREAD = 8, REQ_PER_THREAD = 15 };
#ifdef _WIN32
    HANDLE th[NTHREAD];
#else
    pthread_t th[NTHREAD];
#endif
    thread_arg args[NTHREAD];
    int i;
    int ok = 0, bad = 0;
    int bad_length = 0, bad_chunked = 0, bad_post = 0;
    const char *first_err = "-";
    char msg[400];

    memset(args, 0, sizeof(args));
    for (i = 0; i < NTHREAD; ++i) {
        args[i].tid = i;
#ifdef _WIN32
        th[i] = CreateThread(NULL, 0, worker, &args[i], 0, NULL);
        if (th[i] == NULL) {
            snprintf(msg, sizeof(msg), "CreateThread(%d) failed", i);
            check("concurrency: spawn threads", 0, msg);
            return;
        }
#else
        if (pthread_create(&th[i], NULL, worker, &args[i]) != 0) {
            snprintf(msg, sizeof(msg), "pthread_create(%d) failed", i);
            check("concurrency: spawn threads", 0, msg);
            return;
        }
#endif
    }
#ifdef _WIN32
    WaitForMultipleObjects(NTHREAD, th, TRUE, 60000);
#endif
    for (i = 0; i < NTHREAD; ++i) {
#ifdef _WIN32
        CloseHandle(th[i]);
#else
        pthread_join(th[i], NULL);
#endif
        ok += args[i].ok;
        bad += args[i].bad;
        bad_length += args[i].bad_length;
        bad_chunked += args[i].bad_chunked;
        bad_post += args[i].bad_post;
        if (first_err[0] == '-' && args[i].first_err[0] != '\0') first_err = args[i].first_err;
    }
    snprintf(msg, sizeof(msg),
             "ok=%d bad=%d of %d (bad_length=%d bad_chunked=%d bad_post=%d); first_err: %s",
             ok, bad, NTHREAD * REQ_PER_THREAD, bad_length, bad_chunked, bad_post, first_err);
    check("concurrency: 8 threads x 15 mixed requests all OK", ok == NTHREAD * REQ_PER_THREAD && bad == 0, msg);
    (void)show;
}

/* --------------------------------- remote ---------------------------------- */

static void test_remote(void)
{
    char url[512];
    char buf[16384];
    char tmp[300];
    char msg[700];
    int rc, i;
    uint64_t t0, el;

    snprintf(url, sizeof(url), "%s/health", g_remote);
    t0 = now_ms();
    rc = dswan_http_request("GET", url, buf, sizeof(buf), 5000);
    el = now_ms() - t0;
    snprintf(msg, sizeof(msg), "rc=%d elapsed=%llums body=\"%s\"", rc, (unsigned long long)el,
             show(buf, tmp, sizeof(tmp)));
    check("remote /health: rc=200 body starts with \"ok\"", rc == 200 && strncmp(buf, "ok", 2) == 0, msg);
    printf("      remote /health -> %d \"%s\" (%llums)\n", rc, buf, (unsigned long long)el);

    snprintf(url, sizeof(url), "%s/rooms?v=mm3-ntrmodern-1.0", g_remote);
    rc = dswan_http_request("GET", url, buf, sizeof(buf), 5000);
    snprintf(msg, sizeof(msg), "rc=%d body=\"%s\"", rc, show(buf, tmp, sizeof(tmp)));
    check("remote /rooms?v=mm3-ntrmodern-1.0: rc=200", rc == 200, msg);
    printf("      remote /rooms -> %d \"%s\"\n", rc, tmp);

    snprintf(url, sizeof(url), "%s/definitely-not-a-route-dswan-test", g_remote);
    rc = dswan_http_request("GET", url, buf, sizeof(buf), 5000);
    snprintf(msg, sizeof(msg), "rc=%d body=\"%s\"", rc, show(buf, tmp, sizeof(tmp)));
    check("remote unknown route: rc=404", rc == 404, msg);

    /* POST with empty body (the method used by all signaling calls) */
    snprintf(url, sizeof(url), "%s/join?code=ZZZZZZ", g_remote);
    rc = dswan_http_request("POST", url, buf, sizeof(buf), 5000);
    snprintf(msg, sizeof(msg), "rc=%d body=\"%s\"", rc, show(buf, tmp, sizeof(tmp)));
    check("remote POST /join?code=ZZZZZZ: valid HTTP status (not -1)", rc >= 100 && rc <= 599, msg);
    printf("      remote POST /join?code=ZZZZZZ -> %d \"%s\"\n", rc, tmp);
    /* The live server is method-strict: GET /join is rejected with 405. */
    rc = dswan_http_request("GET", url, buf, sizeof(buf), 5000);
    snprintf(msg, sizeof(msg), "rc=%d body=\"%s\"", rc, show(buf, tmp, sizeof(tmp)));
    check("remote GET /join?code=ZZZZZZ: rc=405 (method-strict server)", rc == 405, msg);
    printf("      remote GET /join?code=ZZZZZZ -> %d \"%s\"\n", rc, tmp);

    snprintf(url, sizeof(url), "%s/heartbeat?code=ZZZZZZ&token=bad", g_remote);
    rc = dswan_http_request("POST", url, buf, sizeof(buf), 5000);
    snprintf(msg, sizeof(msg), "rc=%d body=\"%s\"", rc, show(buf, tmp, sizeof(tmp)));
    check("remote POST /heartbeat (invalid room): valid HTTP status", rc >= 100 && rc <= 599, msg);
    printf("      remote POST /heartbeat?code=ZZZZZZ&token=bad -> %d \"%s\"\n", rc, tmp);

    snprintf(url, sizeof(url), "%s/health", g_remote);
    {
        int all_ok = 1;
        uint64_t total = 0;
        printf("      remote /health x5 latency:");
        for (i = 0; i < 5; ++i) {
            t0 = now_ms();
            rc = dswan_http_request("GET", url, buf, sizeof(buf), 5000);
            el = now_ms() - t0;
            total += el;
            printf(" %llums", (unsigned long long)el);
            if (rc != 200 || strncmp(buf, "ok", 2) != 0) all_ok = 0;
        }
        printf(" (avg %llums)\n", (unsigned long long)(total / 5));
        snprintf(msg, sizeof(msg), "avg=%llums", (unsigned long long)(total / 5));
        check("remote /health x5: all 200", all_ok, msg);
    }
}

int main(int argc, char **argv)
{
    setvbuf(stdout, NULL, _IONBF, 0);
    if (argc < 2) {
        printf("usage: %s <local_base_url> [remote_base_url] [ipv6_base_url]\n", argv[0]);
        return 2;
    }
    snprintf(g_local, sizeof(g_local), "%s", argv[1]);
    if (argc >= 3 && argv[2][0] != '\0' && strcmp(argv[2], "-") != 0) {
        snprintf(g_remote, sizeof(g_remote), "%s", argv[2]);
        g_has_remote = 1;
    }
    if (argc >= 4 && argv[3][0] != '\0' && strcmp(argv[3], "-") != 0) {
        snprintf(g_ipv6, sizeof(g_ipv6), "%s", argv[3]);
        g_has_ipv6 = 1;
    }

    printf("== ds-wan-net BSD HTTP client host test ==\n");
    printf("local  = %s\n", g_local);
    if (g_has_remote) printf("remote = %s\n", g_remote);
    if (g_has_ipv6) printf("ipv6   = %s\n", g_ipv6);
    printf("\n-- local fixture server --\n");
    test_local();
    printf("\n-- concurrency --\n");
    test_concurrency();
    if (g_has_remote) {
        printf("\n-- live server (%s) --\n", g_remote);
        test_remote();
    } else {
        printf("\n-- live server tests skipped (no remote URL) --\n");
    }
    printf("\nSUMMARY pass=%d fail=%d\n", g_pass, g_fail);
    return (g_fail == 0) ? 0 : 1;
}
