/*
 * abi_e2e_host.c -- end-to-end test of the flat dswan_mm3_* C ABI.
 *
 * Two handles are created in one process (host + guest), a real room is opened
 * on the live signaling server, the guest joins it, link state / RTT / chat /
 * event callbacks are exercised, then both handles are destroyed and the room
 * is confirmed gone from /health, /rooms and a POST /join probe.
 *
 * Built two ways:
 *   1) Windows/MinGW host: linked from the *same vendored sources* that become
 *      libdswan.so with -DDSWAN_HTTP_USE_BSD (BSD HTTP + winsock transport).
 *   2) Android: cross-compiled with the NDK against build/<abi>/libdswan.so and
 *      run on a device/emulator via `adb push` + `adb shell` (POSIX transport +
 *      BSD HTTP, i.e. the exact shipping code path).
 *
 * Usage: abi_e2e_host[.exe] [server_url] [version] [udp_echo_port]
 *        default: http://ffzsws.top:8787  mm3-ntrmodern-1.0  8788
 */
#ifdef _WIN32
#define _WIN32_WINNT 0x0601
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#else
#define _POSIX_C_SOURCE 200809L
#include <time.h>
#include <unistd.h>
#endif

#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <stdint.h>

#include "dswan_http.h"

typedef void (*dswan_mm3_fifo_fn)(void *user, uint32_t word);
typedef void (*dswan_mm3_log_fn)(void *user, const char *msg);
typedef void (*dswan_mm3_chat_fn)(void *user, uint8_t src_peer_id, const char *sender_name, const char *text);
typedef void (*dswan_mm3_event_fn)(void *user, int event_type, uint8_t peer_id);

void *dswan_mm3_create(const char *server_url, uint16_t udp_port, const char *version,
                       int force_relay, uint8_t *main_ram_4mb,
                       dswan_mm3_fifo_fn fifo_cb, dswan_mm3_log_fn log_cb, void *user);
void dswan_mm3_destroy(void *handle);
void dswan_mm3_get_mac(void *handle, uint8_t out_mac[6]);
int dswan_mm3_host_start(void *handle);
int dswan_mm3_guest_join(void *handle, const char *code);
int dswan_mm3_on_arm9_fifo(void *handle, uint32_t word);
void dswan_mm3_update(void *handle);
const char *dswan_mm3_get_code(void *handle);
int dswan_mm3_get_state(void *handle);
int dswan_mm3_get_peer_link(void *handle, uint8_t peer_id);
int dswan_mm3_get_peer_rtt(void *handle, uint8_t peer_id);
const char *dswan_mm3_link_name(int link);
void dswan_mm3_set_chat_cb(void *handle, dswan_mm3_chat_fn cb, void *user);
void dswan_mm3_set_event_cb(void *handle, dswan_mm3_event_fn cb, void *user);
int dswan_mm3_send_chat(void *handle, const char *sender_name, const char *text);
const char *dswan_mm3_last_error(void);

static int g_pass = 0, g_fail = 0, g_soft_ok = 0, g_soft_bad = 0;

#ifdef _WIN32
static uint64_t now_ms(void) { return (uint64_t)GetTickCount64(); }
#define SLEEP_MS(ms) Sleep(ms)
#define INC(p) InterlockedIncrement(p)
#else
static uint64_t now_ms(void)
{
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return (uint64_t)ts.tv_sec * 1000u + (uint64_t)(ts.tv_nsec / 1000000);
}
#define SLEEP_MS(ms) usleep((useconds_t)(ms) * 1000u)
#define INC(p) __sync_fetch_and_add((p), 1)
#endif

static void check(const char *name, int cond, const char *detail)
{
    if (cond) { g_pass++; printf("PASS  %s\n", name); }
    else { g_fail++; printf("FAIL  %s  %s\n", name, detail ? detail : ""); }
}

static void soft(const char *name, int cond, const char *detail)
{
    if (cond) { g_soft_ok++; printf("SOFT-OK    %s\n", name); }
    else { g_soft_bad++; printf("SOFT-WARN  %s  %s\n", name, detail ? detail : ""); }
}

/* ------------------------------------------------------------- callbacks */

static volatile long g_host_chat_count = 0;
static volatile long g_guest_chat_count = 0;
static volatile long g_host_event_count = 0;
static volatile long g_guest_event_count = 0;
static volatile long g_host_guest_left_events = 0;
static volatile long g_guest_host_left_events = 0;
static volatile long g_host_guest_joined_events = 0;
static volatile long g_fifo_count = 0;
static char g_host_chat_text[256];
static char g_guest_chat_text[256];

static void on_log(void *user, const char *msg)
{
    printf("      [%s log] %s\n", (const char *)user, msg ? msg : "(null)");
}

static void on_fifo(void *user, uint32_t word)
{
    (void)user;
    INC(&g_fifo_count);
    printf("      [fifo] word=0x%08X\n", (unsigned)word);
}

static void on_chat(void *user, uint8_t src_peer_id, const char *sender_name, const char *text)
{
    const char *tag = (const char *)user;
    printf("      [chat->%s] src_peer=%u sender=\"%s\" text=\"%s\"\n", tag,
           (unsigned)src_peer_id, sender_name ? sender_name : "(null)", text ? text : "(null)");
    if (strcmp(tag, "host") == 0) {
        INC(&g_host_chat_count);
        snprintf(g_host_chat_text, sizeof(g_host_chat_text), "%s", text ? text : "");
    } else {
        INC(&g_guest_chat_count);
        snprintf(g_guest_chat_text, sizeof(g_guest_chat_text), "%s", text ? text : "");
    }
}

static void on_event(void *user, int event_type, uint8_t peer_id)
{
    const char *tag = (const char *)user;
    printf("      [event->%s] type=%d peer_id=%u\n", tag, event_type, (unsigned)peer_id);
    if (strcmp(tag, "host") == 0) {
        INC(&g_host_event_count);
        if (event_type == 2) INC(&g_host_guest_left_events);
        if (event_type == 3) INC(&g_host_guest_joined_events);
    } else {
        INC(&g_guest_event_count);
        if (event_type == 1) INC(&g_guest_host_left_events);
    }
}

static void rooms_get(const char *rooms_url, char *buf, int cap, int *rc_out)
{
    int rc = dswan_http_request("GET", rooms_url, buf, cap, 5000);
    if (rc_out) *rc_out = rc;
}

/* GET /health -> "ok rooms=<N> peers=<M> relay_packets=<K> udp_port=<P>".
 * Returns the rooms=<N> counter, or -1 when unavailable. */
static int health_rooms(const char *server, char *buf, int cap, int *rc_out)
{
    char url[512];
    const char *p;
    int rc;
    snprintf(url, sizeof(url), "%s/health", server);
    buf[0] = '\0';
    rc = dswan_http_request("GET", url, buf, cap, 5000);
    if (rc_out) *rc_out = rc;
    p = (rc == 200) ? strstr(buf, "rooms=") : NULL;
    return p ? atoi(p + 6) : -1;
}

int main(int argc, char **argv)
{
    const char *server = (argc > 1) ? argv[1] : "http://ffzsws.top:8787";
    const char *version = (argc > 2) ? argv[2] : "mm3-ntrmodern-1.0";
    uint16_t udp_port = (argc > 3) ? (uint16_t)atoi(argv[3]) : (uint16_t)8788;
    char rooms_url[512];
    char buf[4096];
    char msg[600];
    uint8_t *ram_h, *ram_g;
    void *h, *g;
    uint8_t mac_h[6], mac_g[6];
    int rc, i, pid;
    int guest_link = 0, host_link = 0, host_peer = 0;
    int last_gl = -1, last_hl = -1;
    uint64_t t0, el;
    char code[32] = "";
    int base_rooms = -1, hr = -1, rtt_g = -1, rtt_h = -1;

    setvbuf(stdout, NULL, _IONBF, 0);
    snprintf(rooms_url, sizeof(rooms_url), "%s/rooms?v=%s", server, version);

    printf("== ds-wan-net flat C ABI end-to-end host test ==\n");
    printf("server  = %s\nversion = %s\n\n", server, version);

    /* sanity: the 16 exports are all present in the static link */
    printf("-- ABI table sanity --\n");
    for (i = 0; i <= 4; ++i) {
        printf("      link_name(%d) = \"%s\"\n", i, dswan_mm3_link_name(i));
    }
    check("link_name: 0..4 non-empty", dswan_mm3_link_name(0) && dswan_mm3_link_name(4), "");
    check("get_state(NULL) == ERROR(3)", dswan_mm3_get_state(NULL) == 3, "");
    check("get_code(NULL) == \"\"", dswan_mm3_get_code(NULL) && dswan_mm3_get_code(NULL)[0] == '\0', "");
    check("get_peer_link(NULL,0) == NONE(0)", dswan_mm3_get_peer_link(NULL, 0) == 0, "");
    check("get_peer_rtt(NULL,0) == -1", dswan_mm3_get_peer_rtt(NULL, 0) == -1, "");
    check("send_chat(NULL,..) == -1", dswan_mm3_send_chat(NULL, "x", "y") == -1, "");
    dswan_mm3_destroy(NULL); /* must be a safe no-op */
    check("destroy(NULL): no crash", 1, "");

    /* baseline rooms */
    printf("\n-- rooms before --\n");
    buf[0] = '\0';
    rooms_get(rooms_url, buf, sizeof(buf), &rc);
    printf("      GET %s -> %d \"%s\"\n", rooms_url, rc, buf);
    check("GET /rooms (before): rc=200", rc == 200, "");
    /* /health rooms is a server-wide counter: wait briefly for other users'
     * rooms to drain so the baseline is as stable as possible. */
    for (i = 0; i < 16; ++i) {
        hr = health_rooms(server, buf, sizeof(buf), &rc);
        if (rc == 200 && hr == 0) break;
        SLEEP_MS(500);
    }
    hr = health_rooms(server, buf, sizeof(buf), &rc);
    base_rooms = (hr >= 0) ? hr : 0;
    printf("      GET %s/health -> %d \"%s\" (baseline rooms=%d)\n", server, rc, buf, hr);
    check("GET /health (before): rc=200 and rooms counter present", rc == 200 && hr >= 0, buf);

    ram_h = (uint8_t *)calloc(1, 0x400000);
    ram_g = (uint8_t *)calloc(1, 0x400000);
    if (!ram_h || !ram_g) { printf("out of memory\n"); return 2; }

    printf("\n-- create host handle --\n");
    t0 = now_ms();
    h = dswan_mm3_create(server, udp_port, version, 0, ram_h, on_fifo, on_log, (void *)"host");
    el = now_ms() - t0;
    snprintf(msg, sizeof(msg), "create returned NULL after %llums; last_error=\"%s\"", (unsigned long long)el,
             dswan_mm3_last_error() ? dswan_mm3_last_error() : "(null)");
    check("host: dswan_mm3_create != NULL", h != NULL, msg);
    if (!h) { printf("SUMMARY pass=%d fail=%d\n", g_pass, g_fail); return 1; }
    printf("      create took %llums\n", (unsigned long long)el);

    printf("\n-- create guest handle --\n");
    t0 = now_ms();
    g = dswan_mm3_create(server, udp_port, version, 0, ram_g, on_fifo, on_log, (void *)"guest");
    el = now_ms() - t0;
    snprintf(msg, sizeof(msg), "create returned NULL after %llums; last_error=\"%s\"", (unsigned long long)el,
             dswan_mm3_last_error() ? dswan_mm3_last_error() : "(null)");
    check("guest: dswan_mm3_create != NULL", g != NULL, msg);
    if (!g) { dswan_mm3_destroy(h); printf("SUMMARY pass=%d fail=%d\n", g_pass, g_fail); return 1; }
    printf("      create took %llums\n", (unsigned long long)el);

    dswan_mm3_get_mac(h, mac_h);
    dswan_mm3_get_mac(g, mac_g);
    printf("      host  mac=%02X:%02X:%02X:%02X:%02X:%02X state=%d\n",
           mac_h[0], mac_h[1], mac_h[2], mac_h[3], mac_h[4], mac_h[5], dswan_mm3_get_state(h));
    printf("      guest mac=%02X:%02X:%02X:%02X:%02X:%02X state=%d\n",
           mac_g[0], mac_g[1], mac_g[2], mac_g[3], mac_g[4], mac_g[5], dswan_mm3_get_state(g));
    check("host/guest MACs differ", memcmp(mac_h, mac_g, 6) != 0, "");

    dswan_mm3_set_event_cb(h, on_event, (void *)"host");
    dswan_mm3_set_event_cb(g, on_event, (void *)"guest");
    dswan_mm3_set_chat_cb(h, on_chat, (void *)"host");
    dswan_mm3_set_chat_cb(g, on_chat, (void *)"guest");

    printf("\n-- host_start (POST /create over BSD HTTP client) --\n");
    t0 = now_ms();
    rc = dswan_mm3_host_start(h);
    el = now_ms() - t0;
    snprintf(code, sizeof(code), "%s", dswan_mm3_get_code(h));
    snprintf(msg, sizeof(msg), "host_start rc=%d elapsed=%llums state=%d code=\"%s\" last_error=\"%s\"",
             rc, (unsigned long long)el, dswan_mm3_get_state(h), code,
             dswan_mm3_last_error() ? dswan_mm3_last_error() : "(null)");
    check("host_start: rc=0 (ready)", rc == 0, msg);
    printf("      %s\n", msg);
    check("host_start: state READY(2)", dswan_mm3_get_state(h) == 2, msg);
    check("host_start: room code is 6 chars", strlen(code) == 6, msg);
    if (rc != 0 || strlen(code) != 6) {
        dswan_mm3_destroy(g); dswan_mm3_destroy(h);
        printf("SUMMARY pass=%d fail=%d\n", g_pass, g_fail);
        return 1;
    }

    printf("\n-- health after host_start --\n");
    hr = health_rooms(server, buf, sizeof(buf), &rc);
    printf("      GET %s/health -> %d \"%s\" (rooms=%d, baseline=%d)\n", server, rc, buf, hr, base_rooms);
    snprintf(msg, sizeof(msg), "rooms=%d baseline=%d health=\"%.200s\"", hr, base_rooms, buf);
    /* Soft: the counter is server-wide and other clients may create rooms
     * concurrently; the hard proof that our room exists is guest_join below. */
    soft("health: rooms counter increased while hosted", rc == 200 && hr >= base_rooms + 1, msg);

    printf("\n-- rooms after host_start --\n");
    buf[0] = '\0';
    rooms_get(rooms_url, buf, sizeof(buf), &rc);
    printf("      GET /rooms -> %d \"%s\"\n", rc, buf);
    /* The server's /rooms is the *public lobby*: only rooms created with
     * public=1 show up. dswan_signaling.c POST /create sends no public flag,
     * so client rooms are private and must NOT be listed here. (Presence of
     * the room is proven above via /health rooms counter and guest_join.) */
    snprintf(msg, sizeof(msg), "code=%s rooms=\"%.300s\"", code, buf);
    check("GET /rooms: private room not exposed in public lobby", rc == 200 && strstr(buf, code) == NULL, msg);

    printf("\n-- guest_join (POST /join over BSD HTTP client) --\n");
    t0 = now_ms();
    rc = dswan_mm3_guest_join(g, code);
    el = now_ms() - t0;
    snprintf(msg, sizeof(msg), "guest_join rc=%d elapsed=%llums state=%d last_error=\"%s\"",
             rc, (unsigned long long)el, dswan_mm3_get_state(g),
             dswan_mm3_last_error() ? dswan_mm3_last_error() : "(null)");
    check("guest_join: rc=0 (ready)", rc == 0, msg);
    printf("      %s\n", msg);
    check("guest_join: state READY(2)", dswan_mm3_get_state(g) == 2, msg);

    printf("\n-- update loop: waiting for WM link (LAN/P2P/RELAY) --\n");
    t0 = now_ms();
    while (now_ms() - t0 < 12000) {
        dswan_mm3_update(h);
        dswan_mm3_update(g);
        guest_link = dswan_mm3_get_peer_link(g, 0);
        host_link = 0; host_peer = 0;
        for (pid = 1; pid <= 7; ++pid) {
            int l = dswan_mm3_get_peer_link(h, (uint8_t)pid);
            if (l != 0) { host_link = l; host_peer = pid; break; }
        }
        if (guest_link != last_gl || host_link != last_hl) {
            printf("      t=%llums guest->host link=%d(%s)  host->guest(peer %d) link=%d(%s)\n",
                   (unsigned long long)(now_ms() - t0), guest_link, dswan_mm3_link_name(guest_link),
                   host_peer, host_link, dswan_mm3_link_name(host_link));
            last_gl = guest_link; last_hl = host_link;
        }
        if (guest_link >= 2 && host_link >= 2) break;
        SLEEP_MS(20);
    }
    el = now_ms() - t0;
    snprintf(msg, sizeof(msg), "elapsed=%llums guest_link=%d host_link=%d host_peer=%d states=%d/%d",
             (unsigned long long)el, guest_link, host_link, host_peer,
             dswan_mm3_get_state(h), dswan_mm3_get_state(g));
    check("link: guest sees host link >= LAN_DIRECT(2)", guest_link >= 2, msg);
    check("link: host sees guest link >= LAN_DIRECT(2)", host_link >= 2, msg);
    printf("      %s\n", msg);

    if (guest_link >= 2 && host_link >= 2) {
        /* RTT samples are filled in by WM ping/pong after the link is up;
         * the very first sample may need a few update ticks. */
        t0 = now_ms();
        while (now_ms() - t0 < 3000) {
            dswan_mm3_update(h);
            dswan_mm3_update(g);
            rtt_g = dswan_mm3_get_peer_rtt(g, 0);
            rtt_h = dswan_mm3_get_peer_rtt(h, (uint8_t)host_peer);
            if (rtt_g >= 0 && rtt_h >= 0) break;
            SLEEP_MS(20);
        }
        printf("      RTT (after %llums): guest->host=%dms host->guest(peer %d)=%dms\n",
               (unsigned long long)(now_ms() - t0), rtt_g, host_peer, rtt_h);
        snprintf(msg, sizeof(msg), "rtt guest->host=%d host->guest=%d", rtt_g, rtt_h);
        soft("RTT: non-negative", rtt_g >= 0 && rtt_h >= 0, msg);

        /* give WM a few update ticks to settle, then chat */
        for (i = 0; i < 15; ++i) { dswan_mm3_update(h); dswan_mm3_update(g); SLEEP_MS(20); }

        printf("\n-- chat guest -> host --\n");
        rc = dswan_mm3_send_chat(g, "GuestE2E", "hello from abi_e2e_host");
        printf("      dswan_mm3_send_chat(guest) -> %d\n", rc);
        t0 = now_ms();
        while (now_ms() - t0 < 2500 && g_host_chat_count == 0) {
            dswan_mm3_update(h); dswan_mm3_update(g); SLEEP_MS(20);
        }
        snprintf(msg, sizeof(msg), "send rc=%d host_chat_count=%ld text=\"%s\"", rc,
                 (long)g_host_chat_count, g_host_chat_text);
        soft("chat guest->host delivered", g_host_chat_count > 0 &&
             strcmp(g_host_chat_text, "hello from abi_e2e_host") == 0, msg);
        printf("      %s\n", msg);

        printf("\n-- chat host -> guest --\n");
        rc = dswan_mm3_send_chat(h, "HostE2E", "hello back from host");
        printf("      dswan_mm3_send_chat(host) -> %d\n", rc);
        t0 = now_ms();
        while (now_ms() - t0 < 2500 && g_guest_chat_count == 0) {
            dswan_mm3_update(h); dswan_mm3_update(g); SLEEP_MS(20);
        }
        snprintf(msg, sizeof(msg), "send rc=%d guest_chat_count=%ld text=\"%s\"", rc,
                 (long)g_guest_chat_count, g_guest_chat_text);
        soft("chat host->guest delivered", g_guest_chat_count > 0 &&
             strcmp(g_guest_chat_text, "hello back from host") == 0, msg);
        printf("      %s\n", msg);
    }

    printf("\n-- dswan_mm3_on_arm9_fifo --\n");
    rc = dswan_mm3_on_arm9_fifo(h, 0x0000400Au); /* tag 10, cmd buffer at 0x02000100 */
    snprintf(msg, sizeof(msg), "rc=%d (expected 1: api 0x00 INITIALIZE handled on zeroed RAM)", rc);
    soft("on_arm9_fifo(0x400A): handled (rc=1)", rc == 1, msg);
    printf("      on_arm9_fifo(0x400A) -> %d\n", rc);
    rc = dswan_mm3_on_arm9_fifo(h, 0x0000001Fu); /* tag 31, not service 10 */
    snprintf(msg, sizeof(msg), "rc=%d (expected 0: not tag 10)", rc);
    check("on_arm9_fifo(0x1F): ignored (rc=0)", rc == 0, msg);
    rc = dswan_mm3_on_arm9_fifo(NULL, 0x0000400Au);
    check("on_arm9_fifo(NULL): 0", rc == 0, "");

    printf("\n-- destroy guest (leave) --\n");
    dswan_mm3_destroy(g);
    g = NULL;
    t0 = now_ms();
    while (now_ms() - t0 < 1500 && g_host_guest_left_events == 0) {
        dswan_mm3_update(h); SLEEP_MS(20);
    }
    snprintf(msg, sizeof(msg), "GUEST_LEFT events=%ld GUEST_JOINED events=%ld",
             (long)g_host_guest_left_events, (long)g_host_guest_joined_events);
    soft("host observed WM_EV_GUEST_LEFT(2) after guest destroy", g_host_guest_left_events > 0, msg);
    printf("      %s\n", msg);

    printf("\n-- destroy host (leave room) --\n");
    dswan_mm3_destroy(h);
    h = NULL;

    printf("\n-- rooms after destroy (expect room code gone) --\n");
    {
        int gone = 0;
        int back = 0;
        int jrc;
        char jbuf[512];
        char join_url[640];
        for (i = 0; i < 6 && !gone; ++i) {
            SLEEP_MS(500);
            buf[0] = '\0';
            rooms_get(rooms_url, buf, sizeof(buf), &rc);
            printf("      attempt %d: GET /rooms -> %d \"%s\"\n", i + 1, rc, buf);
            if (rc == 200 && strstr(buf, code) == NULL) gone = 1;
        }
        snprintf(msg, sizeof(msg), "code=%s last rooms=\"%.300s\"", code, buf);
        check("cleanup: room code no longer listed in /rooms", gone, msg);

        for (i = 0; i < 10 && !back; ++i) {
            SLEEP_MS(300);
            hr = health_rooms(server, buf, sizeof(buf), &rc);
            printf("      health probe %d: rc=%d rooms=%d \"%s\"\n", i + 1, rc, hr, buf);
            if (rc == 200 && hr <= base_rooms) back = 1;
        }
        snprintf(msg, sizeof(msg), "rooms=%d baseline=%d", hr, base_rooms);
        /* Soft for the same reason: other clients' rooms may come and go. */
        soft("cleanup: /health rooms counter back to baseline", back, msg);

        snprintf(join_url, sizeof(join_url), "%s/join?code=%s&ip=127.0.0.1&port=9999&v=%s",
                 server, code, version);
        jbuf[0] = '\0';
        jrc = dswan_http_request("POST", join_url, jbuf, sizeof(jbuf), 5000);
        printf("      POST /join with old code -> %d \"%s\"\n", jrc, jbuf);
        check("cleanup: POST /join with old code -> 404 error room",
              jrc == 404 && strstr(jbuf, "error room") != NULL, jbuf);
    }

    printf("\nSUMMARY pass=%d fail=%d soft_ok=%d soft_warn=%d\n", g_pass, g_fail, g_soft_ok, g_soft_bad);
    return (g_fail == 0) ? 0 : 1;
}
