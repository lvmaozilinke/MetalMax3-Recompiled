/*
 * dswan_dll.c -- Flat C ABI shared-library wrapper for MM3-StaticRecomp (.NET P/Invoke).
 */
#include "dswan_transport.h"
#include "wm_bridge.h"

#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include <stdio.h>

#ifdef _WIN32
#define DSWAN_API __declspec(dllexport)
#else
#define DSWAN_API __attribute__((visibility("default")))
#endif

/*
 * Android 版 https:// 信令支持：托管层通过 dswan_mm3_set_http_hook 注册一个
 * 与 dswan_http_request 同签名的回调（C# 侧用 HttpClient 实现），C 侧内置 BSD
 * HTTP 客户端在遇到 https:// 时同步转交给它。传 NULL 取消注册。
 * Windows 版 dswan.dll 用 WinHTTP，原生支持 https，无需此导出。
 */
#if defined(__ANDROID__) || defined(DSWAN_HTTP_USE_BSD)
#include "dswan_http.h"

DSWAN_API void dswan_mm3_set_http_hook(void *fn)
{
    dswan_http_set_request_hook((dswan_http_request_fn)fn);
}
#endif

typedef void (*dswan_mm3_fifo_fn)(void *user, uint32_t word);
typedef void (*dswan_mm3_log_fn)(void *user, const char *msg);
typedef void (*dswan_mm3_chat_fn)(void *user, uint8_t src_peer_id, const char *sender_name, const char *text);
typedef void (*dswan_mm3_event_fn)(void *user, int event_type, uint8_t peer_id);

typedef struct {
    dswan_ctx *transport;
    wm_bridge *wm;
    uint8_t *main_ram;
    dswan_mm3_fifo_fn fifo_cb;
    dswan_mm3_log_fn log_cb;
    dswan_mm3_chat_fn chat_cb;
    dswan_mm3_event_fn event_cb;
    void *user;
    void *chat_user;
    void *event_user;
} dswan_mm3_handle;

static void mm3_mem_read(void *u, uint32_t addr, void *dst, uint32_t len)
{
    dswan_mm3_handle *h = (dswan_mm3_handle *)u;
    uint32_t off = addr & 0x3FFFFFu;
    if (h == NULL || h->main_ram == NULL || dst == NULL || len == 0) return;
    if (off + len > 0x400000u) {
        if (off >= 0x400000u) return;
        len = 0x400000u - off;
    }
    memcpy(dst, h->main_ram + off, (size_t)len);
}

static void mm3_mem_write(void *u, uint32_t addr, const void *src, uint32_t len)
{
    dswan_mm3_handle *h = (dswan_mm3_handle *)u;
    uint32_t off = addr & 0x3FFFFFu;
    if (h == NULL || h->main_ram == NULL || src == NULL || len == 0) return;
    if (off + len > 0x400000u) {
        if (off >= 0x400000u) return;
        len = 0x400000u - off;
    }
    memcpy(h->main_ram + off, src, (size_t)len);
}

static void mm3_fifo_to_arm9(void *u, uint32_t word)
{
    dswan_mm3_handle *h = (dswan_mm3_handle *)u;
    if (h != NULL && h->fifo_cb != NULL) {
        h->fifo_cb(h->user, word);
    }
}

static void mm3_log(void *u, const char *msg)
{
    dswan_mm3_handle *h = (dswan_mm3_handle *)u;
    if (h != NULL && h->log_cb != NULL && msg != NULL) {
        h->log_cb(h->user, msg);
    }
}

/* wm_bridge 的 user 指向 handle，这里再转给宿主注册的 chat_user。 */
static void mm3_chat_trampoline(void *u, uint8_t src_peer_id,
                                const char *sender_name, const char *text)
{
    dswan_mm3_handle *h = (dswan_mm3_handle *)u;
    if (h == NULL || h->chat_cb == NULL) return;
    h->chat_cb(h->chat_user, src_peer_id, sender_name, text);
}

/* wm_bridge 的 user 指向 handle，这里再转给宿主注册的 event_user。 */
static void mm3_event_trampoline(void *u, int event_type, uint8_t peer_id)
{
    dswan_mm3_handle *h = (dswan_mm3_handle *)u;
    if (h == NULL || h->event_cb == NULL) return;
    h->event_cb(h->event_user, event_type, peer_id);
}

DSWAN_API void *dswan_mm3_create(const char *server_url, uint16_t udp_port,
                                 const char *version, int force_relay,
                                 uint8_t *main_ram_4mb,
                                 dswan_mm3_fifo_fn fifo_cb,
                                 dswan_mm3_log_fn log_cb,
                                 void *user)
{
    dswan_mm3_handle *h;
    dswan_config cfg;
    wm_host_ops ops;

    if (server_url == NULL || main_ram_4mb == NULL) return NULL;
    h = (dswan_mm3_handle *)calloc(1, sizeof(*h));
    if (h == NULL) return NULL;

    h->main_ram = main_ram_4mb;
    h->fifo_cb = fifo_cb;
    h->log_cb = log_cb;
    h->user = user;

    memset(&cfg, 0, sizeof(cfg));
    snprintf(cfg.server_url, sizeof(cfg.server_url), "%s", server_url);
    cfg.udp_port = udp_port ? udp_port : 8788;
    snprintf(cfg.version, sizeof(cfg.version), "%s",
             (version != NULL && version[0] != '\0') ? version : "mm3-v1");
    cfg.force_relay = force_relay ? 1 : 0;

    h->transport = dswan_create(&cfg);
    if (h->transport == NULL) {
        const char *why = dswan_last_create_error();
        if (log_cb != NULL) {
            log_cb(user, (why != NULL && why[0] != '\0') ? why : "dswan_create failed");
        }
        free(h);
        return NULL;
    }

    memset(&ops, 0, sizeof(ops));
    ops.user = h;
    ops.mem_read = mm3_mem_read;
    ops.mem_write = mm3_mem_write;
    ops.fifo_to_arm9 = mm3_fifo_to_arm9;
    ops.log = mm3_log;

    h->wm = wm_bridge_create(h->transport, &ops);
    if (h->wm == NULL) {
        if (log_cb != NULL) {
            log_cb(user, "wm_bridge_create failed");
        }
        dswan_destroy(h->transport);
        free(h);
        return NULL;
    }
    return h;
}

DSWAN_API void dswan_mm3_destroy(void *handle)
{
    dswan_mm3_handle *h = (dswan_mm3_handle *)handle;
    if (h == NULL) return;
    if (h->wm != NULL) wm_bridge_destroy(h->wm);
    if (h->transport != NULL) dswan_destroy(h->transport);
    free(h);
}

DSWAN_API void dswan_mm3_get_mac(void *handle, uint8_t out_mac[6])
{
    dswan_mm3_handle *h = (dswan_mm3_handle *)handle;
    if (h == NULL || h->wm == NULL || out_mac == NULL) return;
    wm_bridge_get_mac(h->wm, out_mac);
}

DSWAN_API int dswan_mm3_host_start(void *handle)
{
    dswan_mm3_handle *h = (dswan_mm3_handle *)handle;
    if (h == NULL || h->transport == NULL) return -1;
    return dswan_host_start(h->transport);
}

DSWAN_API int dswan_mm3_guest_join(void *handle, const char *code)
{
    dswan_mm3_handle *h = (dswan_mm3_handle *)handle;
    if (h == NULL || h->transport == NULL || code == NULL) return -1;
    return dswan_guest_join(h->transport, code);
}

DSWAN_API int dswan_mm3_on_arm9_fifo(void *handle, uint32_t word)
{
    dswan_mm3_handle *h = (dswan_mm3_handle *)handle;
    uint32_t tag;
    uint32_t cmd_addr;

    if (h == NULL || h->wm == NULL) return 0;
    tag = word & 0x1Fu;
    if (tag != 10u) return 0;
    cmd_addr = 0x02000000u | ((word >> 6) & 0x003FFFFCu);
    return wm_bridge_on_cmd(h->wm, cmd_addr);
}

DSWAN_API void dswan_mm3_update(void *handle)
{
    dswan_mm3_handle *h = (dswan_mm3_handle *)handle;
    if (h == NULL || h->wm == NULL) return;
    wm_bridge_update(h->wm, dswan_now_ms());
}

DSWAN_API const char *dswan_mm3_get_code(void *handle)
{
    dswan_mm3_handle *h = (dswan_mm3_handle *)handle;
    if (h == NULL || h->transport == NULL) return "";
    return dswan_get_code(h->transport);
}

DSWAN_API int dswan_mm3_get_state(void *handle)
{
    dswan_mm3_handle *h = (dswan_mm3_handle *)handle;
    if (h == NULL || h->transport == NULL) return DSWAN_STATE_ERROR;
    return dswan_get_state(h->transport);
}

DSWAN_API int dswan_mm3_get_peer_link(void *handle, uint8_t peer_id)
{
    dswan_mm3_handle *h = (dswan_mm3_handle *)handle;
    if (h == NULL || h->transport == NULL) return DSWAN_LINK_NONE;
    return dswan_get_peer_link(h->transport, peer_id);
}

DSWAN_API int dswan_mm3_get_peer_rtt(void *handle, uint8_t peer_id)
{
    dswan_mm3_handle *h = (dswan_mm3_handle *)handle;
    if (h == NULL || h->transport == NULL) return -1;
    return dswan_get_peer_rtt(h->transport, peer_id);
}

DSWAN_API const char *dswan_mm3_link_name(int link)
{
    return dswan_link_name(link);
}

DSWAN_API void dswan_mm3_set_chat_cb(void *handle, dswan_mm3_chat_fn cb, void *user)
{
    dswan_mm3_handle *h = (dswan_mm3_handle *)handle;

    if (h == NULL) return;
    h->chat_cb = cb;
    h->chat_user = user;
    if (h->wm != NULL) {
        wm_bridge_set_chat_cb(h->wm, (cb != NULL) ? mm3_chat_trampoline : NULL, h);
    }
}

DSWAN_API void dswan_mm3_set_event_cb(void *handle, dswan_mm3_event_fn cb, void *user)
{
    dswan_mm3_handle *h = (dswan_mm3_handle *)handle;

    if (h == NULL) return;
    h->event_cb = cb;
    h->event_user = user;
    if (h->wm != NULL) {
        wm_bridge_set_event_cb(h->wm, (cb != NULL) ? mm3_event_trampoline : NULL, h);
    }
}

DSWAN_API int dswan_mm3_send_chat(void *handle, const char *sender_name, const char *text)
{
    dswan_mm3_handle *h = (dswan_mm3_handle *)handle;

    if (h == NULL || h->wm == NULL) return -1;
    return wm_bridge_send_chat(h->wm, sender_name, text);
}

DSWAN_API const char *dswan_mm3_last_error(void)
{
    return dswan_last_create_error();
}
