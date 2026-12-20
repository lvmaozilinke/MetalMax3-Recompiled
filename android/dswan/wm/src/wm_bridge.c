/*
 * wm_bridge.c -- 解耦版 NitroSDK WM 拦截层（Phase 3B）
 *
 * 把 ARM9（游戏）发出的 WM 命令翻译成 libdswan 的 UDP 帧，再把对端事件翻译回
 * WM 回调（ARM7 -> ARM9 的 FIFO service 10）。
 *
 * 本文件不引用任何重编译项目的主存全局变量：主存读写、FIFO 投递全部经 wm_host_ops 回调。
 *
 * WM 命令缓冲（0x100 字节，地址由 ARM9 通过 FIFO service 10 送来）：
 *   +0x00 u16 apiid（bit 0x8000 = ARM7 已读，可复用；处理前先置回 0x8000）
 *   +0x04 起为参数（u32 槽位 p[0..7]）
 * 回调缓冲（0x100 字节，由 ARM7 分配，地址经 FIFO 交回 ARM9）：
 *   +0x00 u16 apiid，+0x02 u16 错误码（0 成功），其后按 api 各自布局。
 *
 * 通道（docs/WM_BRIDGE_CONTRACT.md §1）：
 *   WM_CHAN_CTRL=1    发现/建连控制帧（ANNOUNCE / JOIN_REQ / JOIN_ACK / LEAVE）
 *   WM_CHAN_MP_REL=2  可靠有序 MP 端口帧（经 wm_reliable，内部编号/重传）
 *   WM_CHAN_CHAT=3    独立聊天帧（昵称+正文，不经 WM 状态机；房主负责在客机间转发）
 *
 * 聊天帧（UTF-8，总长 <= 273 字节）：
 *   [0]=name_len（<=32） [1..name_len]=name [1+name_len..]=text（<=240）
 *
 * 控制帧字节序：小端（与 DS 主存结构体一致），字段全部为原始字节拷贝。
 *   ANNOUNCE : [0]=1 [1]=ver [2..7]=Host MAC [8..0x47]=WMParentParam(0x40)
 *              [0x48..0x49]=userGameInfo 长度 [0x4A..]=userGameInfo
 *   JOIN_REQ : [0]=2 [1]=ver [2..7]=Guest MAC [8..0x1F]=24 字节连接数据(SSID)
 *   JOIN_ACK : [0]=3 [1]=ver [2]=aid [3]=0 [4..9]=Host MAC [10..15]=Guest MAC
 *   LEAVE    : [0]=4 [1]=ver [2]=aid [3]=reason [4..9]=MAC
 */

#include "wm_bridge.h"
#include "wm_reliable.h"

#include <stdarg.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

/* --------------------------------------------------------------- 常量 */

#define WM_CHAN_CTRL   1
#define WM_CHAN_MP_REL 2
#define WM_CHAN_CHAT   3

enum {
    CTRL_ANNOUNCE = 1,
    CTRL_JOIN_REQ = 2,
    CTRL_JOIN_ACK = 3,
    CTRL_LEAVE = 4
};

#define CTRL_VERSION            1

#define CTRL_ANN_MAC_OFF        2
#define CTRL_ANN_PARAM_OFF      8
#define CTRL_ANN_INFO_LEN_OFF   0x48
#define CTRL_ANN_INFO_OFF       0x4A

#define CTRL_JOIN_MAC_OFF       2
#define CTRL_JOIN_SSID_OFF      8
#define CTRL_JOIN_SSID_LEN      24

#define CTRL_ACK_AID_OFF        2
#define CTRL_ACK_HOST_MAC_OFF   4
#define CTRL_ACK_GUEST_MAC_OFF  10

#define CTRL_LEAVE_AID_OFF      2
#define CTRL_LEAVE_REASON_OFF   3
#define CTRL_LEAVE_MAC_OFF      4

/* LEAVE 的 reason：本端主动断开房间（退出联机）时使用，对方据此立即结束联机，
 * 不必等心跳超时。其余取值沿用既有语义（0=正常断开，2/3=拒绝加入等）。 */
#define CTRL_LEAVE_REASON_ROOM_CLOSE 0xFEu

/* WMParentParam（0x40 字节，游戏在 SET_P_PARAM 里给出的结构体）字段偏移。 */
#define WMP_GGID_OFF        0x08
#define WMP_TGID_OFF        0x0C
#define WMP_ENTRY_OFF       0x0E
#define WMP_MAX_ENTRY_OFF   0x10
#define WMP_MULTI_OFF       0x12
#define WMP_KS_OFF          0x14
#define WMP_CS_OFF          0x16
#define WMP_BEACON_OFF      0x18
#define WMP_CHANNEL_OFF     0x32
#define WMP_PARENT_MAX_OFF  0x34
#define WMP_CHILD_MAX_OFF   0x36

/* WMStatus（ARM7 写给 ARM9 的共享状态）字段偏移（按 MM3 NitroSDK 5.x 实测反汇编核对）。 */
#define WMS_STATE_OFF           0x000
#define WMS_MP_FLAG_OFF         0x00C
#define WMS_DCF_FLAG_OFF        0x010
#define WMS_MP_SEND_SIZE_OFF    0x03C
#define WMS_MP_RECV_SIZE_OFF    0x03E
#define WMS_READY_BITMAP_OFF    0x086
#define WMS_CHILD_READY_OFF     0x0C6
#define WMS_MAX_ENTRY_OFF       0x0F8
#define WMS_CHILDREN_OFF        0x182
#define WMS_AID_OFF             0x188
#define WMS_MAX_SEND_OFF        0x192

/* WMStatus::state 取值。 */
enum {
    WM_ST_READY = 0,
    WM_ST_STOP = 1,
    WM_ST_IDLE = 2,
    WM_ST_CLASS1 = 3,
    WM_ST_SCAN = 5,
    WM_ST_CONNECT = 6,
    WM_ST_PARENT = 7,
    WM_ST_CHILD = 8,
    WM_ST_MP_PARENT = 9,
    WM_ST_MP_CHILD = 10
};

/* WMStateCode：回调 +8 里的状态码。 */
enum {
    WM_CODE_PARENT_START = 0,
    WM_CODE_PARENT_NOT_FOUND = 4,
    WM_CODE_PARENT_FOUND = 5,
    WM_CODE_CONNECTED = 7,
    WM_CODE_DISCONNECTED = 9,
    WM_CODE_MP_START = 10,
    WM_CODE_PORT_SEND = 20,
    WM_CODE_PORT_RECV = 0x15
};

#define WM_BUF_SLOTS        3
#define WM_BUF_SIZE         0x100
#define WM_DELAY_SLOTS      32
#define WM_GROUP_SLOTS      4
#define WM_MAX_GUESTS       7
#define WM_GAME_INFO_MAX    112
#define WM_RX_SLOTS         64
#define WM_MP_MAX           512
#define WM_BSS_SIZE         0xC0

#define WM_ANNOUNCE_PERIOD_MS   300u
#define WM_CONNECT_TIMEOUT_MS   3000u
#define WM_GROUP_TTL_MS         3000u

/* 聊天通道帧格式上限：1 + 32 + 240 = 273 字节。 */
#define WM_CHAT_NAME_MAX        32u
#define WM_CHAT_TEXT_MAX        240u
#define WM_CHAT_FRAME_MAX       (1u + WM_CHAT_NAME_MAX + WM_CHAT_TEXT_MAX)
#define WM_CHAT_DEFAULT_NAME    "Player"

/* --------------------------------------------------------------- 结构 */

typedef struct {
    int used;
    uint64_t due_ms;
    uint8_t data[WM_BUF_SIZE];
} wm_delay_slot;

typedef struct {
    int used;
    uint8_t mac[6];
    uint8_t param[0x40];
    uint8_t info[WM_GAME_INFO_MAX];
    uint16_t info_len;
    uint8_t peer_id;
    uint64_t seen_ms;
} wm_group;

typedef struct {
    int used;
    uint8_t aid;
    uint8_t peer_id;
    uint8_t mac[6];
} wm_guest;

typedef struct {
    uint16_t port;
    uint16_t aid;
    uint16_t len;
    uint8_t mac[6];
    uint8_t data[WM_MP_MAX];
} wm_rx_frame;

struct wm_bridge {
    dswan_ctx *transport;
    wm_host_ops ops;
    wm_reliable *rel;

    uint8_t mac[6];

    uint32_t buf7;       /* 3 个 0x100 回调槽位 */
    uint32_t estado;     /* WMStatus 指针 */
    uint32_t resp_buf;   /* INITIALIZE 给的独立响应缓冲 */

    uint16_t state;

    uint8_t parent_param[0x40];
    int parent_param_valid;
    uint8_t game_info[WM_GAME_INFO_MAX];
    uint16_t game_info_len;

    uint32_t mp_recv_addr;
    uint32_t mp_recv_size;
    uint16_t my_aid;
    uint16_t max_send;
    uint16_t max_recv;
    uint16_t max_entry;

    int join_pending;
    uint8_t join_peer;
    uint8_t join_host_mac[6];
    uint64_t join_deadline;

    uint8_t host_mac[6];
    int host_known;

    uint64_t now_ms;
    uint64_t next_announce_ms;
    int announce_fail_logged;

    wm_delay_slot delay[WM_DELAY_SLOTS];
    wm_group groups[WM_GROUP_SLOTS];
    wm_guest guests[WM_MAX_GUESTS + 1];

    wm_rx_frame rx[WM_RX_SLOTS];
    int rx_head;
    int rx_count;
    uint16_t mp_tx_seq[16];
    uint16_t mp_rx_seq[16];

    /* 独立聊天通道（WM_CHAN_CHAT）；与 WM 的 CTRL/MP 通路无耦合。 */
    wm_chat_fn chat_cb;
    void *chat_user;

    /* 连接事件（房主离开 / 客机离开 / 客机加入）。 */
    wm_event_fn event_cb;
    void *event_user;
};

static uint32_t wm_mac_counter;

/* --------------------------------------------------------------- 小工具 */

static uint32_t wm_mix32(uint32_t x)
{
    x ^= x >> 16;
    x *= 0x7FEB352Du;
    x ^= x >> 15;
    x *= 0x846CA68Bu;
    x ^= x >> 16;
    return x;
}

static uint16_t wm_le16(const uint8_t *p)
{
    return (uint16_t)((uint16_t)p[0] | ((uint16_t)p[1] << 8));
}

static uint32_t wm_le32(const uint8_t *p)
{
    return (uint32_t)p[0] | ((uint32_t)p[1] << 8) |
           ((uint32_t)p[2] << 16) | ((uint32_t)p[3] << 24);
}

static void wm_put16le(uint8_t *p, uint16_t v)
{
    p[0] = (uint8_t)(v & 0xFFu);
    p[1] = (uint8_t)((v >> 8) & 0xFFu);
}

static void wm_put32le(uint8_t *p, uint32_t v)
{
    p[0] = (uint8_t)(v & 0xFFu);
    p[1] = (uint8_t)((v >> 8) & 0xFFu);
    p[2] = (uint8_t)((v >> 16) & 0xFFu);
    p[3] = (uint8_t)((v >> 24) & 0xFFu);
}

static void wm_log(wm_bridge *wm, const char *fmt, ...)
{
    char buf[192];
    va_list ap;

    if (wm->ops.log == NULL) return;
    va_start(ap, fmt);
    vsnprintf(buf, sizeof(buf), fmt, ap);
    va_end(ap);
    wm->ops.log(wm->ops.user, buf);
}

/* 触发上层连接事件；cb 未注册时静默忽略。 */
static void wm_emit_event(wm_bridge *wm, int event_type, uint8_t peer_id)
{
    if (wm == NULL || wm->event_cb == NULL) return;
    wm->event_cb(wm->event_user, event_type, peer_id);
}

static void wm_mem_read(wm_bridge *wm, uint32_t addr, void *dst, uint32_t len)
{
    if (len == 0 || dst == NULL) return;
    if (wm->ops.mem_read != NULL) {
        wm->ops.mem_read(wm->ops.user, addr, dst, len);
    } else {
        memset(dst, 0, len);
    }
}

static void wm_mem_write(wm_bridge *wm, uint32_t addr, const void *src, uint32_t len)
{
    if (len == 0 || src == NULL) return;
    if (wm->ops.mem_write != NULL) wm->ops.mem_write(wm->ops.user, addr, src, len);
}

static uint16_t wm_read16(wm_bridge *wm, uint32_t addr)
{
    uint8_t b[2];

    if (addr == 0) return 0;
    wm_mem_read(wm, addr, b, 2);
    return (uint16_t)((uint16_t)b[0] | ((uint16_t)b[1] << 8));
}

static uint32_t wm_read32(wm_bridge *wm, uint32_t addr)
{
    uint8_t b[4];

    if (addr == 0) return 0;
    wm_mem_read(wm, addr, b, 4);
    return ((uint32_t)b[0]) | ((uint32_t)b[1] << 8) |
           ((uint32_t)b[2] << 16) | ((uint32_t)b[3] << 24);
}

static void wm_write16(wm_bridge *wm, uint32_t addr, uint16_t v)
{
    uint8_t b[2];

    if (addr == 0) return;
    b[0] = (uint8_t)(v & 0xFFu);
    b[1] = (uint8_t)((v >> 8) & 0xFFu);
    wm_mem_write(wm, addr, b, 2);
}

static void wm_write32(wm_bridge *wm, uint32_t addr, uint32_t v)
{
    uint8_t b[4];

    if (addr == 0) return;
    b[0] = (uint8_t)(v & 0xFFu);
    b[1] = (uint8_t)((v >> 8) & 0xFFu);
    b[2] = (uint8_t)((v >> 16) & 0xFFu);
    b[3] = (uint8_t)((v >> 24) & 0xFFu);
    wm_mem_write(wm, addr, b, 4);
}

/* 仅返回当前空闲（bit 0x8000 置位）的 buf7 槽位；全忙返回 0，绝不覆盖在途回调。 */
static uint32_t wm_alloc_buf_strict(wm_bridge *wm)
{
    static const uint8_t order[WM_BUF_SLOTS] = {2, 0, 1};
    uint32_t i;

    if (wm->buf7 != 0) {
        for (i = 0; i < WM_BUF_SLOTS; ++i) {
            uint32_t addr = wm->buf7 + (uint32_t)WM_BUF_SIZE * (uint32_t)order[i];
            if ((wm_read16(wm, addr) & 0x8000u) != 0) return addr;
        }
        return 0;
    }

    if (wm->resp_buf != 0) return wm->resp_buf;
    return 0;
}

static void wm_push(wm_bridge *wm, uint32_t addr)
{
    if (addr == 0 || wm->ops.fifo_to_arm9 == NULL) return;
    wm->ops.fifo_to_arm9(wm->ops.user, (addr << 6) | 10u);
}

static void wm_delay_enqueue(wm_bridge *wm, const uint8_t cb[WM_BUF_SIZE], uint32_t ms)
{
    uint32_t i;

    for (i = 0; i < WM_DELAY_SLOTS; ++i) {
        if (!wm->delay[i].used) {
            wm->delay[i].used = 1;
            wm->delay[i].due_ms = wm->now_ms + (uint64_t)ms;
            memcpy(wm->delay[i].data, cb, WM_BUF_SIZE);
            return;
        }
    }
    wm_log(wm, "警告：delay 回调队列满（32），丢弃一条回调 api=0x%02X", (unsigned)wm_le16(cb));
}

static void wm_reply_simple(wm_bridge *wm, uint16_t api, uint16_t err)
{
    uint8_t cb[WM_BUF_SIZE];

    memset(cb, 0, sizeof(cb));
    wm_put16le(cb + 0, api);
    wm_put16le(cb + 2, err);
    /* 异步延后 2ms 投递：避免回调在 ARM9 的 WM_* 包装函数设置 BUSY 状态前抢先触发 */
    wm_delay_enqueue(wm, cb, 2);
}

static void wm_flush_delay(wm_bridge *wm)
{
    uint32_t i;

    for (i = 0; i < WM_DELAY_SLOTS; ++i) {
        uint32_t addr;
        if (!wm->delay[i].used) continue;
        if (wm->now_ms < wm->delay[i].due_ms) continue;
        addr = wm_alloc_buf_strict(wm);
        if (addr == 0) break; /* buf7 全忙，下一轮 update 再投，绝不覆盖 */
        wm_mem_write(wm, addr, wm->delay[i].data, WM_BUF_SIZE);
        wm->delay[i].used = 0;
        wm_push(wm, addr);
    }
}

/* --------------------------------------------------- WMStatus / 状态同步 */

static void wm_update_status(wm_bridge *wm)
{
    uint16_t children = 0;
    uint16_t ready;
    uint16_t max_send;
    uint16_t max_recv;
    int is_child;
    uint32_t i;

    if (wm->estado == 0) return;

    is_child = (wm->state == WM_ST_CHILD || wm->state == WM_ST_MP_CHILD);
    if (is_child) {
        children = 1u; /* Guest 侧 +0x182 必须置 bit0 (Host aid=0)，否则 ARM9 拒绝发 MP 包 */
        ready = (uint16_t)(1u | (wm->my_aid < 16 ? (uint16_t)(1u << wm->my_aid) : 0u));
        max_send = (uint16_t)(wm->max_send + 2u);
        max_recv = (uint16_t)(wm->max_recv + 4u);
    } else {
        for (i = 1; i <= WM_MAX_GUESTS; ++i) {
            if (wm->guests[i].used) children = (uint16_t)(children | (uint16_t)(1u << i));
        }
        ready = (uint16_t)(children | 1u);
        max_send = (uint16_t)(wm->max_send + 4u);
        max_recv = (uint16_t)(wm->max_recv + 2u);
    }

    wm_write16(wm, wm->estado + WMS_MP_SEND_SIZE_OFF, max_send);
    wm_write16(wm, wm->estado + WMS_MP_RECV_SIZE_OFF, max_recv);
    wm_write16(wm, wm->estado + WMS_MAX_ENTRY_OFF, wm->max_entry ? wm->max_entry : 1u);
    wm_write16(wm, wm->estado + WMS_CHILDREN_OFF, children);
    wm_write16(wm, wm->estado + WMS_READY_BITMAP_OFF, ready);
    wm_write16(wm, wm->estado + WMS_AID_OFF, wm->my_aid);
    wm_write16(wm, wm->estado + WMS_MAX_SEND_OFF, max_send);
    wm_write16(wm, wm->estado + WMS_CHILD_READY_OFF, is_child ? 1u : 0u);
}

static void wm_set_state(wm_bridge *wm, uint16_t state)
{
    wm->state = state;
    if (wm->estado != 0) wm_write16(wm, wm->estado + WMS_STATE_OFF, state);
    wm_update_status(wm);
}

/* --------------------------------------------------------------- 组/客表 */

static wm_group *wm_group_find(wm_bridge *wm, const uint8_t mac[6])
{
    uint32_t i;

    for (i = 0; i < WM_GROUP_SLOTS; ++i) {
        if (wm->groups[i].used && memcmp(wm->groups[i].mac, mac, 6) == 0) {
            return &wm->groups[i];
        }
    }
    return NULL;
}

static wm_group *wm_group_alloc(wm_bridge *wm, const uint8_t mac[6])
{
    wm_group *g = wm_group_find(wm, mac);
    wm_group *oldest = NULL;
    uint32_t i;

    if (g != NULL) return g;

    for (i = 0; i < WM_GROUP_SLOTS; ++i) {
        if (!wm->groups[i].used) {
            g = &wm->groups[i];
            break;
        }
        if (oldest == NULL || wm->groups[i].seen_ms < oldest->seen_ms) oldest = &wm->groups[i];
    }
    if (g == NULL) g = oldest;
    if (g == NULL) return NULL;

    memset(g, 0, sizeof(*g));
    g->used = 1;
    memcpy(g->mac, mac, 6);
    return g;
}

static wm_guest *wm_guest_by_peer(wm_bridge *wm, uint8_t peer_id)
{
    uint32_t i;

    for (i = 1; i <= WM_MAX_GUESTS; ++i) {
        if (wm->guests[i].used && wm->guests[i].peer_id == peer_id) return &wm->guests[i];
    }
    return NULL;
}

/* 聊天通道用：只要传输层已建链路或本端客表里有该 peer，就认为可发。 */
static int wm_peer_connected(wm_bridge *wm, uint8_t peer_id)
{
    if (wm == NULL || wm->transport == NULL) return 0;
    if (peer_id == 0) return 0;
    if (dswan_get_peer_link(wm->transport, peer_id) != DSWAN_LINK_NONE) return 1;
    if (peer_id <= (uint8_t)WM_MAX_GUESTS && wm->guests[peer_id].used) return 1;
    return wm_guest_by_peer(wm, peer_id) != NULL;
}

/* --------------------------------------------------------------- 控制帧 */

static void wm_send_leave(wm_bridge *wm, uint8_t peer_id, uint8_t aid,
                          uint8_t reason, const uint8_t mac[6])
{
    uint8_t frame[CTRL_LEAVE_MAC_OFF + 6];

    memset(frame, 0, sizeof(frame));
    frame[0] = (uint8_t)CTRL_LEAVE;
    frame[1] = (uint8_t)CTRL_VERSION;
    frame[CTRL_LEAVE_AID_OFF] = aid;
    frame[CTRL_LEAVE_REASON_OFF] = reason;
    memcpy(frame + CTRL_LEAVE_MAC_OFF, mac, 6);
    (void)dswan_send(wm->transport, peer_id, WM_CHAN_CTRL, frame, (uint16_t)sizeof(frame));
}

static void wm_send_join_ack(wm_bridge *wm, uint8_t peer_id, uint8_t aid,
                             const uint8_t guest_mac[6])
{
    uint8_t frame[CTRL_ACK_GUEST_MAC_OFF + 6];

    memset(frame, 0, sizeof(frame));
    frame[0] = (uint8_t)CTRL_JOIN_ACK;
    frame[1] = (uint8_t)CTRL_VERSION;
    frame[CTRL_ACK_AID_OFF] = aid;
    frame[3] = 0;
    memcpy(frame + CTRL_ACK_HOST_MAC_OFF, wm->mac, 6);
    memcpy(frame + CTRL_ACK_GUEST_MAC_OFF, guest_mac, 6);
    (void)dswan_send(wm->transport, peer_id, WM_CHAN_CTRL, frame, (uint16_t)sizeof(frame));
}

static void wm_send_announce(wm_bridge *wm)
{
    uint8_t frame[CTRL_ANN_INFO_OFF + WM_GAME_INFO_MAX];
    uint16_t info_len = wm->game_info_len;
    uint32_t len;

    if (info_len > (uint16_t)WM_GAME_INFO_MAX) info_len = (uint16_t)WM_GAME_INFO_MAX;
    memset(frame, 0, sizeof(frame));
    frame[0] = (uint8_t)CTRL_ANNOUNCE;
    frame[1] = (uint8_t)CTRL_VERSION;
    memcpy(frame + CTRL_ANN_MAC_OFF, wm->mac, 6);
    memcpy(frame + CTRL_ANN_PARAM_OFF, wm->parent_param, 0x40);
    wm_put16le(frame + CTRL_ANN_INFO_LEN_OFF, info_len);
    if (info_len > 0) memcpy(frame + CTRL_ANN_INFO_OFF, wm->game_info, info_len);

    len = (uint32_t)CTRL_ANN_INFO_OFF + (uint32_t)info_len;
    if (dswan_send(wm->transport, 0xFFu, WM_CHAN_CTRL, frame, (uint16_t)len) != 0) {
        if (!wm->announce_fail_logged) {
            wm->announce_fail_logged = 1;
            wm_log(wm, "ANNOUNCE 暂时发不出去（对端可能还没入房），稍后重试");
        }
    } else {
        wm->announce_fail_logged = 0;
    }
}

static void wm_maybe_announce(wm_bridge *wm)
{
    if (wm->state != WM_ST_PARENT && wm->state != WM_ST_MP_PARENT) return;
    if (wm->now_ms < wm->next_announce_ms) return;

    wm->next_announce_ms = wm->now_ms + (uint64_t)WM_ANNOUNCE_PERIOD_MS;
    wm_send_announce(wm);
}

static void wm_on_announce(wm_bridge *wm, uint8_t src_peer, const uint8_t *buf, uint16_t len)
{
    const uint8_t *mac;
    wm_group *g;
    uint16_t info_len;

    if (len < CTRL_ANN_INFO_OFF) return;

    info_len = wm_le16(buf + CTRL_ANN_INFO_LEN_OFF);
    if (info_len > (uint16_t)WM_GAME_INFO_MAX) return;
    if ((uint32_t)CTRL_ANN_INFO_OFF + (uint32_t)info_len > (uint32_t)len) return;

    mac = buf + CTRL_ANN_MAC_OFF;
    g = wm_group_alloc(wm, mac);
    if (g == NULL) return;

    if (!g->used || g->info_len != info_len) {
        uint32_t ggid = wm_le32(buf + CTRL_ANN_PARAM_OFF + WMP_GGID_OFF);
        uint16_t tgid = wm_le16(buf + CTRL_ANN_PARAM_OFF + WMP_TGID_OFF);
        uint16_t ch = wm_le16(buf + CTRL_ANN_PARAM_OFF + WMP_CHANNEL_OFF);
        wm_log(wm, "ANNOUNCE 收到房主: peer=%u ggid=0x%08X tgid=0x%04X ch=%u info_len=%u",
               (unsigned)src_peer, ggid, (unsigned)tgid, (unsigned)ch, (unsigned)info_len);
    }

    memcpy(g->param, buf + CTRL_ANN_PARAM_OFF, 0x40);
    if (info_len > 0) memcpy(g->info, buf + CTRL_ANN_INFO_OFF, info_len);
    g->info_len = info_len;
    g->peer_id = src_peer;
    g->seen_ms = wm->now_ms;
}

static void wm_on_join_req(wm_bridge *wm, uint8_t src_peer, const uint8_t *buf, uint16_t len)
{
    const uint8_t *guest_mac;
    uint32_t aid = 0;
    uint32_t i;

    if (len < (uint16_t)(CTRL_JOIN_SSID_OFF + CTRL_JOIN_SSID_LEN)) return;

    if (wm->state != WM_ST_PARENT && wm->state != WM_ST_MP_PARENT) {
        wm_send_leave(wm, src_peer, 0, 2, wm->mac);
        return;
    }

    guest_mac = buf + CTRL_JOIN_MAC_OFF;
    for (i = 1; i <= WM_MAX_GUESTS; ++i) {
        if (wm->guests[i].used && memcmp(wm->guests[i].mac, guest_mac, 6) == 0) {
            aid = i;
            break;
        }
    }
    if (aid == 0) {
        for (i = 1; i <= WM_MAX_GUESTS; ++i) {
            if (!wm->guests[i].used) {
                aid = i;
                break;
            }
        }
    }
    if (aid == 0) {
        wm_send_leave(wm, src_peer, 0, 3, wm->mac);
        return;
    }

    {
        int is_new = !wm->guests[aid].used;
        memset(&wm->guests[aid], 0, sizeof(wm->guests[aid]));
        wm->guests[aid].used = 1;
        wm->guests[aid].aid = (uint8_t)aid;
        wm->guests[aid].peer_id = src_peer;
        memcpy(wm->guests[aid].mac, guest_mac, 6);

        wm_update_status(wm);
        wm_send_join_ack(wm, src_peer, (uint8_t)aid, guest_mac);
        if (is_new) {
            uint8_t cb[WM_BUF_SIZE];
            memset(cb, 0, sizeof(cb));
            wm_put16le(cb + 0, 0x08u);
            wm_put16le(cb + 2, 0);
            wm_put16le(cb + 8, (uint16_t)WM_CODE_CONNECTED);
            memcpy(cb + 0x0A, guest_mac, 6);
            wm_put16le(cb + 0x10, (uint16_t)aid);
            memcpy(cb + 0x14, buf + CTRL_JOIN_SSID_OFF, CTRL_JOIN_SSID_LEN);
            wm_delay_enqueue(wm, cb, 0);
        }
        wm_log(wm, "Guest 加入：aid=%u peer=%u (new=%d)", (unsigned)aid, (unsigned)src_peer, is_new);
        /* 接受加入后上报，供房主侧 UI 立即刷新（与是否进游戏内联机无关）。 */
        wm_emit_event(wm, WM_EV_GUEST_JOINED, src_peer);
    }
}

static void wm_on_join_ack(wm_bridge *wm, uint8_t src_peer, const uint8_t *buf, uint16_t len)
{
    uint8_t aid;
    wm_group *g;
    uint8_t cb[WM_BUF_SIZE];

    if (!wm->join_pending) return;
    if (src_peer != wm->join_peer) return;
    if (len < (uint16_t)(CTRL_ACK_GUEST_MAC_OFF + 6)) return;
    if (memcmp(buf + CTRL_ACK_GUEST_MAC_OFF, wm->mac, 6) != 0) return;

    aid = buf[CTRL_ACK_AID_OFF];
    wm->join_pending = 0;
    if (aid < 1u || aid > (uint8_t)WM_MAX_GUESTS) {
        wm_set_state(wm, WM_ST_IDLE);
        memset(cb, 0, sizeof(cb));
        wm_put16le(cb + 0, 0x0Cu);
        wm_put16le(cb + 2, 1);
        wm_put16le(cb + 8, 0);
        wm_delay_enqueue(wm, cb, 0);
        return;
    }

    wm->my_aid = aid;
    memcpy(wm->host_mac, buf + CTRL_ACK_HOST_MAC_OFF, 6);
    wm->host_known = 1;

    g = wm_group_find(wm, wm->host_mac);
    if (g != NULL) {
        wm->max_send = wm_le16(g->param + WMP_CHILD_MAX_OFF);
        wm->max_recv = wm_le16(g->param + WMP_PARENT_MAX_OFF);
        wm->max_entry = wm_le16(g->param + WMP_MAX_ENTRY_OFF);
    } else if (wm->parent_param_valid) {
        wm->max_send = wm_le16(wm->parent_param + WMP_CHILD_MAX_OFF);
        wm->max_recv = wm_le16(wm->parent_param + WMP_PARENT_MAX_OFF);
        wm->max_entry = wm_le16(wm->parent_param + WMP_MAX_ENTRY_OFF);
    }

    wm_set_state(wm, WM_ST_CHILD);

    memset(cb, 0, sizeof(cb));
    wm_put16le(cb + 0, 0x0Cu);
    wm_put16le(cb + 2, 0);
    wm_put16le(cb + 8, (uint16_t)WM_CODE_CONNECTED);
    wm_put16le(cb + 0x0A, aid);
    memcpy(cb + 0x0C, wm->host_mac, 6);
    wm_put16le(cb + 0x12, 0);
    wm_delay_enqueue(wm, cb, 0);
    wm_log(wm, "加入成功：aid=%u host=%02X:%02X:%02X:%02X:%02X:%02X",
           (unsigned)aid, wm->host_mac[0], wm->host_mac[1], wm->host_mac[2],
           wm->host_mac[3], wm->host_mac[4], wm->host_mac[5]);
}

static void wm_on_leave(wm_bridge *wm, uint8_t src_peer, const uint8_t *buf, uint16_t len)
{
    uint8_t aid;
    uint8_t reason;
    const uint8_t *mac;
    wm_guest *g;
    uint8_t cb[WM_BUF_SIZE];
    uint32_t i;

    if (len < (uint16_t)(CTRL_LEAVE_MAC_OFF + 6)) return;
    aid = buf[CTRL_LEAVE_AID_OFF];
    reason = buf[CTRL_LEAVE_REASON_OFF];
    mac = buf + CTRL_LEAVE_MAC_OFF;

    /* 房主发来的 LEAVE：src_peer 恒为 0；同时用 MAC 兜底识别（兼容经中继/旧版对端）。 */
    if (src_peer == 0 || (wm->host_known && memcmp(mac, wm->host_mac, 6) == 0)) {
        if (wm->host_known) {
            wm->my_aid = 0;
            wm->host_known = 0;
            wm->join_pending = 0;
            wm_set_state(wm, WM_ST_IDLE);
            memset(cb, 0, sizeof(cb));
            wm_put16le(cb + 0, 0x0Cu);
            wm_put16le(cb + 2, 0);
            wm_put16le(cb + 8, (uint16_t)WM_CODE_DISCONNECTED);
            wm_put16le(cb + 0x0A, wm->my_aid);
            memcpy(cb + 0x0C, mac, 6);
            wm_delay_enqueue(wm, cb, 0);
            wm_log(wm, "Host 已断开");
        }
        /* 房间关闭（或房主主动通知）时无论是否已进游戏内联机都上报，供 UI 立即收尾。 */
        if (reason == (uint8_t)CTRL_LEAVE_REASON_ROOM_CLOSE || src_peer == 0) {
            wm_emit_event(wm, WM_EV_HOST_LEFT, 0);
        }
        return;
    }

    g = NULL;
    if (aid >= 1u && aid <= (uint8_t)WM_MAX_GUESTS && wm->guests[aid].used) {
        g = &wm->guests[aid];
    } else {
        for (i = 1; i <= WM_MAX_GUESTS; ++i) {
            if (wm->guests[i].used && memcmp(wm->guests[i].mac, mac, 6) == 0) {
                g = &wm->guests[i];
                break;
            }
        }
    }
    if (g != NULL) {
        uint8_t peer = g->peer_id;
        uint8_t g_aid = g->aid;
        uint8_t g_mac[6];
        memcpy(g_mac, g->mac, 6);
        memset(g, 0, sizeof(*g));
        wm_rel_reset_peer(wm->rel, peer);
        wm_update_status(wm);
        memset(cb, 0, sizeof(cb));
        wm_put16le(cb + 0, 0x08u);
        wm_put16le(cb + 2, 0);
        wm_put16le(cb + 8, (uint16_t)WM_CODE_DISCONNECTED);
        memcpy(cb + 0x0A, g_mac, 6);
        wm_put16le(cb + 0x10, (uint16_t)g_aid);
        wm_delay_enqueue(wm, cb, 0);
        wm_log(wm, "Guest 离开：aid=%u", (unsigned)g_aid);
    }
    /* 客机离开与是否已进游戏内联机无关，一律上报。 */
    wm_emit_event(wm, WM_EV_GUEST_LEFT, src_peer);
}

static void wm_on_ctrl(wm_bridge *wm, uint8_t src_peer, const uint8_t *buf, uint16_t len)
{
    if (len < 2) return;
    if (buf[1] != (uint8_t)CTRL_VERSION) return;

    switch (buf[0]) {
    case CTRL_ANNOUNCE:
        wm_on_announce(wm, src_peer, buf, len);
        break;
    case CTRL_JOIN_REQ:
        wm_on_join_req(wm, src_peer, buf, len);
        break;
    case CTRL_JOIN_ACK:
        wm_on_join_ack(wm, src_peer, buf, len);
        break;
    case CTRL_LEAVE:
        wm_on_leave(wm, src_peer, buf, len);
        break;
    default:
        break;
    }
}

/* ------------------------------------------------------------- 可靠 MP */

static int wm_rel_send_cb(void *user, uint8_t dst_peer_id, const uint8_t *buf, uint16_t len)
{
    wm_bridge *wm = (wm_bridge *)user;

    if (wm == NULL) return -1;
    return dswan_send(wm->transport, dst_peer_id, WM_CHAN_MP_REL, buf, len);
}

static void wm_flush_rx(wm_bridge *wm);

static void wm_rel_deliver_cb(void *user, uint8_t src_peer_id, uint16_t wm_port,
                              uint16_t src_aid, const uint8_t *data, uint16_t len)
{
    wm_bridge *wm = (wm_bridge *)user;
    wm_rx_frame *f;
    wm_guest *g;

    if (wm == NULL || data == NULL) return;
    if (len > (uint16_t)WM_MP_MAX) len = (uint16_t)WM_MP_MAX;

    if (wm->rx_count >= WM_RX_SLOTS) {
        wm_log(wm, "MP 接收队列已满，丢弃一帧 port=%u", (unsigned)wm_port);
        return;
    }

    f = &wm->rx[(wm->rx_head + wm->rx_count) % WM_RX_SLOTS];
    memset(f, 0, sizeof(*f));
    f->port = wm_port;
    f->aid = src_aid;
    f->len = len;
    if (len > 0) memcpy(f->data, data, len);

    if (wm->host_known) {
        memcpy(f->mac, wm->host_mac, 6);
    } else {
        g = wm_guest_by_peer(wm, src_peer_id);
        if (g != NULL) memcpy(f->mac, g->mac, 6);
    }

    wm->rx_count += 1;

    /* 立即写进 ARM9 的接收缓冲并投递 0x82（缓冲忙时留到下一次 update 再投）。 */
    wm_flush_rx(wm);
}

static int wm_alloc_recv_slot(wm_bridge *wm)
{
    uint32_t i;

    if (wm->buf7 == 0) return -1;
    for (i = 0; i < 2; ++i) {
        uint32_t addr = wm->buf7 + (uint32_t)WM_BUF_SIZE * i;
        if ((wm_read16(wm, addr) & 0x8000u) != 0) return (int)i;
    }
    return -1;
}

/* 把收到的 MP 数据写进 ARM9 给的接收缓冲，并投递 0x82 PORT_RECV（state=0x15）回调。 */
static void wm_flush_rx(wm_bridge *wm)
{
    uint8_t zero[WM_BUF_SIZE];

    if (wm->mp_recv_addr == 0 || wm->mp_recv_size < 8u) return;
    memset(zero, 0, sizeof(zero));

    while (wm->rx_count > 0) {
        wm_rx_frame *f = &wm->rx[wm->rx_head];
        uint32_t half = (wm->mp_recv_size / 2u) & ~3u;
        int slot;
        uint32_t zone;
        uint32_t b;
        uint16_t copy;

        if (half == 0) return;
        slot = wm_alloc_recv_slot(wm);
        if (slot < 0) return;

        zone = wm->mp_recv_addr + half * (uint32_t)slot;
        copy = f->len;
        if (copy > (uint16_t)half) {
            static int trunc_logged = 0;
            if (trunc_logged < 5) {
                trunc_logged++;
                wm_log(wm, "警告：MP_RX 截断 len=%u > half=%u (mp_recv_size=%u)",
                       (unsigned)copy, (unsigned)half, (unsigned)wm->mp_recv_size);
            }
            copy = (uint16_t)half;
        }
        if (copy > 0) wm_mem_write(wm, zone, f->data, copy);

        b = wm->buf7 + (uint32_t)WM_BUF_SIZE * (uint32_t)slot;
        wm_mem_write(wm, b, zero, WM_BUF_SIZE);
        wm_write16(wm, b, 0x82u);
        wm_write16(wm, b + 2, 0);
        wm_write16(wm, b + 4, (uint16_t)WM_CODE_PORT_RECV);
        wm_write16(wm, b + 6, f->port);
        wm_write32(wm, b + 0x08, zone);
        wm_write32(wm, b + 0x0C, zone);
        wm_write16(wm, b + 0x10, copy);
        wm_write16(wm, b + 0x12, f->aid);
        wm_mem_write(wm, b + 0x14, f->mac, 6);
        {
            uint16_t rseq = (f->port < 16u) ? (wm->mp_rx_seq[f->port]++ & 0x7FFFu) : 0u;
            wm_write16(wm, b + 0x1A, (uint16_t)(rseq << 1));
        }
        wm_write16(wm, b + 0x20, wm->my_aid);
        wm_push(wm, b);
        {
            static uint8_t last_rx_hdr[8];
            static int last_rx_valid = 0;
            static int rx_chg_n = 0;
            uint8_t cur[8];
            memset(cur, 0, sizeof(cur));
            if (copy > 0) memcpy(cur, f->data, copy < 8u ? copy : 8u);
            if (!last_rx_valid || memcmp(cur, last_rx_hdr, 8) != 0) {
                memcpy(last_rx_hdr, cur, 8);
                last_rx_valid = 1;
                if (rx_chg_n < 60) {
                    uint32_t ds = 0x0227CA60u;
                    rx_chg_n++;
                    wm_log(wm, "MP_RX chg#%d (seq=%u) port=%u aid=%u len=%u d=%02X%02X%02X%02X%02X%02X%02X%02X [wi=%u si=%u ri=%u st=%u]",
                           rx_chg_n, (unsigned)wm->mp_rx_seq[f->port & 15u], (unsigned)f->port, (unsigned)f->aid, (unsigned)copy,
                           cur[0], cur[1], cur[2], cur[3], cur[4], cur[5], cur[6], cur[7],
                           (unsigned)wm_read16(wm, ds + 0x808u), (unsigned)wm_read16(wm, ds + 0x80Au),
                           (unsigned)wm_read16(wm, ds + 0x80Cu), (unsigned)wm_read16(wm, ds + 0x81Cu));
                }
            }
        }

        wm->rx_head = (wm->rx_head + 1) % WM_RX_SLOTS;
        wm->rx_count -= 1;
    }
}

/* --------------------------------------------------------------- BssDesc */

static void wm_fill_bss(wm_bridge *wm, uint32_t addr, const wm_group *g,
                        uint16_t channel)
{
    uint8_t b[WM_BSS_SIZE];
    uint32_t gi = 0x10u + (uint32_t)g->info_len;
    uint16_t entry = wm_le16(g->param + WMP_ENTRY_OFF);
    uint16_t multi = wm_le16(g->param + WMP_MULTI_OFF);
    uint16_t ks = wm_le16(g->param + WMP_KS_OFF);
    uint16_t cs = wm_le16(g->param + WMP_CS_OFF);

    memset(b, 0, sizeof(b));
    wm_put16le(b + 0x00, (uint16_t)((0x40u + gi + 1u) / 2u));
    wm_put16le(b + 0x02, 40);
    memcpy(b + 0x04, g->mac, 6);
    wm_put16le(b + 0x0A, 32);
    memcpy(b + 0x0C, g->param + WMP_GGID_OFF, 4);
    memcpy(b + 0x10, g->param + WMP_TGID_OFF, 2);
    wm_put16le(b + 0x2C, 0x0021);
    wm_put16le(b + 0x2E, 0x0003);
    wm_put16le(b + 0x30, 0x0003);
    memcpy(b + 0x32, g->param + WMP_BEACON_OFF, 2);
    wm_put16le(b + 0x34, 1);
    wm_put16le(b + 0x36, channel);
    wm_put16le(b + 0x3C, (uint16_t)gi);
    wm_put16le(b + 0x40, 1);
    b[0x42] = 1;
    memcpy(b + 0x44, g->param + WMP_GGID_OFF, 4);
    memcpy(b + 0x48, g->param + WMP_TGID_OFF, 2);
    b[0x4A] = (uint8_t)g->info_len;
    b[0x4B] = (uint8_t)((entry ? 1u : 0u) | (multi ? 2u : 0u) |
                        (ks ? 4u : 0u) | (cs ? 8u : 0u));
    memcpy(b + 0x4C, g->param + WMP_PARENT_MAX_OFF, 2);
    memcpy(b + 0x4E, g->param + WMP_CHILD_MAX_OFF, 2);
    if (g->info_len > 0) memcpy(b + 0x50, g->info, g->info_len);

    wm_mem_write(wm, addr, b, WM_BSS_SIZE);
}

/* --------------------------------------------------------------- 命令 */

static void wm_fail_connect(wm_bridge *wm)
{
    uint8_t cb[WM_BUF_SIZE];

    wm->join_pending = 0;
    wm_set_state(wm, WM_ST_IDLE);
    memset(cb, 0, sizeof(cb));
    wm_put16le(cb + 0, 0x0Cu);
    wm_put16le(cb + 2, 1);
    wm_put16le(cb + 8, 0);
    wm_delay_enqueue(wm, cb, 0);
}

static void wm_drop_all_guests(wm_bridge *wm)
{
    uint32_t i;

    for (i = 1; i <= WM_MAX_GUESTS; ++i) {
        if (!wm->guests[i].used) continue;
        wm_send_leave(wm, wm->guests[i].peer_id, (uint8_t)i, 0, wm->mac);
        wm_rel_reset_peer(wm->rel, wm->guests[i].peer_id);
        memset(&wm->guests[i], 0, sizeof(wm->guests[i]));
    }
    wm_update_status(wm);
}

int wm_bridge_on_cmd(wm_bridge *wm, uint32_t cmd_buf_addr)
{
    uint16_t raw;
    uint16_t api;
    uint32_t p[8];
    uint32_t i;
    uint8_t cb[WM_BUF_SIZE];

    if (wm == NULL) return 0;
    /* 命令缓冲位于主存（DS 主存 0x02000000 起）；其它地址不属于 WM 命令。 */
    if ((cmd_buf_addr & 0xFF000000u) != 0x02000000u) return 0;

    raw = wm_read16(wm, cmd_buf_addr);
    api = (uint16_t)(raw & 0x7FFFu);
    wm_write16(wm, cmd_buf_addr, (uint16_t)(raw | 0x8000u));

    for (i = 0; i < 8; ++i) p[i] = wm_read32(wm, cmd_buf_addr + 4u + 4u * i);

    if (api != 0x0F) {
        wm_log(wm, "WM_CMD api=0x%02X p0=%08X p1=%08X p2=%08X p3=%08X (st=%u)",
               (unsigned)api, p[0], p[1], p[2], p[3], (unsigned)wm->state);
    }

    switch (api) {
    case 0x00: /* INITIALIZE: +4 buf7, +8 WMStatus, +0xC 响应缓冲 */
        wm->buf7 = p[0];
        wm->estado = p[1];
        wm->resp_buf = p[2];
        if (wm->buf7 != 0) {
            for (i = 0; i < WM_BUF_SLOTS; ++i) {
                wm_write16(wm, wm->buf7 + (uint32_t)WM_BUF_SIZE * i, 0x8000u);
            }
        }
        wm_set_state(wm, WM_ST_IDLE);
        wm_reply_simple(wm, api, 0);
        break;

    case 0x01: /* RESET */
        wm_set_state(wm, WM_ST_IDLE);
        wm_reply_simple(wm, api, 0);
        break;

    case 0x02: /* END */
        wm_drop_all_guests(wm);
        wm->my_aid = 0;
        wm->host_known = 0;
        wm->join_pending = 0;
        wm->mp_recv_addr = 0;
        wm->mp_recv_size = 0;
        wm->next_announce_ms = 0;
        wm_set_state(wm, WM_ST_READY);
        wm_reply_simple(wm, api, 0);
        break;

    case 0x03: /* ENABLE：像 INITIALIZE 但不加电 */
        if ((p[0] & 0xFF000000u) == 0x02000000u) {
            wm->buf7 = p[0];
            wm->estado = p[1];
            wm->resp_buf = p[2];
            if (wm->buf7 != 0) {
                for (i = 0; i < WM_BUF_SLOTS; ++i) {
                    wm_write16(wm, wm->buf7 + (uint32_t)WM_BUF_SIZE * i, 0x8000u);
                }
            }
        }
        wm_set_state(wm, WM_ST_STOP);
        wm_reply_simple(wm, api, 0);
        break;

    case 0x04: /* DISABLE */
        wm_set_state(wm, WM_ST_READY);
        wm_reply_simple(wm, api, 0);
        break;

    case 0x05: /* POWER_ON */
        wm_set_state(wm, WM_ST_IDLE);
        wm_reply_simple(wm, api, 0);
        break;

    case 0x06: /* POWER_OFF */
        wm_set_state(wm, WM_ST_STOP);
        wm_reply_simple(wm, api, 0);
        break;

    case 0x07: /* SET_P_PARAM: +4 指向 WMParentParam(0x40) */
        if ((p[0] & 0xFF000000u) == 0x02000000u) {
            uint32_t info_ptr;
            uint16_t info_len;
            wm_mem_read(wm, p[0], wm->parent_param, 0x40);
            wm->parent_param_valid = 1;
            info_ptr = wm_le32(wm->parent_param + 0x00);
            info_len = wm_le16(wm->parent_param + 0x04);
            if (info_len > (uint16_t)WM_GAME_INFO_MAX) info_len = (uint16_t)WM_GAME_INFO_MAX;
            if ((info_ptr & 0xFF000000u) == 0x02000000u && info_len > 0) {
                wm_mem_read(wm, info_ptr, wm->game_info, info_len);
                wm->game_info_len = info_len;
            }
            wm_log(wm, "SET_P_PARAM: ggid=0x%08X tgid=0x%04X ch=%u entry=%u info_ptr=%08X info_len=%u pmax=%u cmax=%u",
                   wm_le32(wm->parent_param + WMP_GGID_OFF),
                   (unsigned)wm_le16(wm->parent_param + WMP_TGID_OFF),
                   (unsigned)wm_le16(wm->parent_param + WMP_CHANNEL_OFF),
                   (unsigned)wm_le16(wm->parent_param + WMP_ENTRY_OFF),
                   info_ptr, (unsigned)wm->game_info_len,
                   (unsigned)wm_le16(wm->parent_param + WMP_PARENT_MAX_OFF),
                   (unsigned)wm_le16(wm->parent_param + WMP_CHILD_MAX_OFF));
            wm->next_announce_ms = 0;
        }
        wm_reply_simple(wm, api, 0);
        break;

    case 0x08: /* START_PARENT: 回调 +8 状态 0 */
        wm->max_send = wm->parent_param_valid
                           ? wm_le16(wm->parent_param + WMP_PARENT_MAX_OFF)
                           : 0;
        wm->max_recv = wm->parent_param_valid
                           ? wm_le16(wm->parent_param + WMP_CHILD_MAX_OFF)
                           : 0;
        wm->max_entry = wm->parent_param_valid
                            ? wm_le16(wm->parent_param + WMP_MAX_ENTRY_OFF)
                            : 1u;
        wm_set_state(wm, WM_ST_PARENT);
        wm->next_announce_ms = 0;
        memset(cb, 0, sizeof(cb));
        wm_put16le(cb + 0, 0x08u);
        wm_put16le(cb + 2, 0);
        wm_put16le(cb + 8, (uint16_t)WM_CODE_PARENT_START);
        memcpy(cb + 0x0A, wm->mac, 6);
        wm_put16le(cb + 0x10, 0);
        wm_delay_enqueue(wm, cb, 2);
        break;

    case 0x09: /* END_PARENT */
        wm_drop_all_guests(wm);
        wm->next_announce_ms = 0;
        wm_set_state(wm, WM_ST_IDLE);
        wm_reply_simple(wm, api, 0);
        break;

    case 0x0A: { /* START_SCAN: +2 频道, +4 放 WMBssDesc 的地方, +8 监听 ms */
        uint16_t channel = wm_read16(wm, cmd_buf_addr + 2);
        uint16_t ms = (uint16_t)p[1];
        wm_group *found = NULL;
        uint32_t k;

        if (ms < 10) ms = 10;
        if (ms > 1000) ms = 1000;

        wm_set_state(wm, WM_ST_SCAN);

        for (k = 0; k < WM_GROUP_SLOTS; ++k) {
            wm_group *g = &wm->groups[k];
            uint16_t gch;
            if (!g->used) continue;
            if (wm->now_ms > g->seen_ms + (uint64_t)WM_GROUP_TTL_MS) continue;
            gch = wm_le16(g->param + WMP_CHANNEL_OFF);
            if (channel != 0 && gch != 0 && gch != channel) continue;
            found = g;
            break;
        }

        memset(cb, 0, sizeof(cb));
        wm_put16le(cb + 0, 0x0Au);
        wm_put16le(cb + 2, 0);
        if (found != NULL) {
            uint16_t use_ch = channel;
            if (use_ch == 0) use_ch = wm_le16(found->param + WMP_CHANNEL_OFF);
            if (use_ch == 0) use_ch = 1;
            wm_fill_bss(wm, p[0], found, use_ch);
            wm_put16le(cb + 8, (uint16_t)WM_CODE_PARENT_FOUND);
            memcpy(cb + 0x0A, found->mac, 6);
            wm_put16le(cb + 0x10, use_ch);
            wm_put16le(cb + 0x12, 3);
        } else {
            wm_put16le(cb + 8, (uint16_t)WM_CODE_PARENT_NOT_FOUND);
            wm_put16le(cb + 0x10, channel);
        }
        wm_delay_enqueue(wm, cb, ms);
        break;
    }

    case 0x0B: /* END_SCAN */
        wm_set_state(wm, WM_ST_IDLE);
        wm_reply_simple(wm, api, 0);
        break;

    case 0x0C: { /* START_CONNECT: +4 WMBssDesc, +8 24 字节连接数据(SSID) */
        wm_group *g = NULL;
        uint8_t bss_mac[6];
        uint8_t ssid[CTRL_JOIN_SSID_LEN];
        uint8_t frame[CTRL_JOIN_SSID_OFF + CTRL_JOIN_SSID_LEN];

        if ((p[0] & 0xFF000000u) != 0x02000000u) {
            wm_reply_simple(wm, api, 1);
            break;
        }
        wm_mem_read(wm, p[0] + 0x04, bss_mac, 6);
        g = wm_group_find(wm, bss_mac);
        if (g == NULL) {
            wm_set_state(wm, WM_ST_IDLE);
            wm_reply_simple(wm, api, 1);
            break;
        }

        wm_mem_read(wm, cmd_buf_addr + CTRL_JOIN_SSID_OFF, ssid, CTRL_JOIN_SSID_LEN);
        memset(frame, 0, sizeof(frame));
        frame[0] = (uint8_t)CTRL_JOIN_REQ;
        frame[1] = (uint8_t)CTRL_VERSION;
        memcpy(frame + CTRL_JOIN_MAC_OFF, wm->mac, 6);
        memcpy(frame + CTRL_JOIN_SSID_OFF, ssid, CTRL_JOIN_SSID_LEN);

        wm->join_pending = 1;
        wm->join_peer = g->peer_id;
        memcpy(wm->join_host_mac, g->mac, 6);
        wm->join_deadline = wm->now_ms + (uint64_t)WM_CONNECT_TIMEOUT_MS;
        wm_set_state(wm, WM_ST_CONNECT);
        if (dswan_send(wm->transport, g->peer_id, WM_CHAN_CTRL, frame,
                       (uint16_t)sizeof(frame)) != 0) {
            wm_log(wm, "JOIN_REQ 发送失败（稍后 3s 超时重试）");
        }
        break;
    }

    case 0x0D: /* DISCONNECT */
        if (wm->state == WM_ST_CHILD || wm->state == WM_ST_MP_CHILD) {
            if (wm->host_known) {
                wm_send_leave(wm, 0, (uint8_t)wm->my_aid, 0, wm->mac);
                wm_rel_reset_peer(wm->rel, 0);
            }
            wm->my_aid = 0;
            wm->host_known = 0;
            wm->join_pending = 0;
        } else {
            wm_drop_all_guests(wm);
        }
        wm_set_state(wm, WM_ST_IDLE);
        wm_reply_simple(wm, api, 0);
        break;

    case 0x0E: { /* START_MP: +4 接收缓冲, +8 其大小/2 */
        uint16_t st = wm->state;
        wm->mp_recv_addr = p[0];
        wm->mp_recv_size = (p[1] & 0xFFFFu) * 2u;
        memset(wm->mp_tx_seq, 0, sizeof(wm->mp_tx_seq));
        memset(wm->mp_rx_seq, 0, sizeof(wm->mp_rx_seq));
        if (st == WM_ST_CHILD || st == WM_ST_MP_CHILD) {
            wm_set_state(wm, WM_ST_MP_CHILD);
        } else {
            wm_set_state(wm, WM_ST_MP_PARENT);
        }
        if (wm->estado != 0) wm_write32(wm, wm->estado + WMS_MP_FLAG_OFF, 1u);

        memset(cb, 0, sizeof(cb));
        wm_put16le(cb + 0, 0x0Eu);
        wm_put16le(cb + 2, 0);
        wm_put16le(cb + 4, (uint16_t)WM_CODE_MP_START);
        wm_put32le(cb + 8, wm->mp_recv_addr);
        wm_delay_enqueue(wm, cb, 2);
        wm_flush_rx(wm);
        break;
    }

    case 0x0F: { /* SET_MP_DATA: +4 数据, +8 长度, +0xC 目标 aid 掩码, +0x10 端口,
                    +0x18 回调函数, +0x1C 回调参数 */
        uint32_t data_addr = p[0];
        uint16_t len = (uint16_t)p[1];
        uint16_t para = (uint16_t)p[2];
        uint16_t port = (uint16_t)p[3];
        uint32_t callback = p[5];
        uint32_t arg = p[6];
        uint8_t payload[WM_MP_MAX];
        uint16_t sent = 0;

        if (len > (uint16_t)WM_MP_MAX) len = (uint16_t)WM_MP_MAX;
        if (len > 0) wm_mem_read(wm, data_addr, payload, len);

        if (wm->state == WM_ST_MP_PARENT || wm->state == WM_ST_PARENT) {
            for (i = 1; i <= WM_MAX_GUESTS; ++i) {
                if ((para & (uint16_t)(1u << i)) == 0) continue;
                if (!wm->guests[i].used) continue;
                if (wm_rel_send(wm->rel, wm->guests[i].peer_id, port, 0,
                                payload, len, wm->now_ms) == 0) {
                    sent = (uint16_t)(sent | (uint16_t)(1u << i));
                }
            }
        } else if ((para & 1u) != 0 && wm->host_known) {
            if (wm_rel_send(wm->rel, 0, port, wm->my_aid, payload, len,
                            wm->now_ms) == 0) {
                sent = 1;
            }
        }
        {
            static uint8_t last_tx_hdr[8];
            static int last_tx_valid = 0;
            static int tx_chg_n = 0;
            static int tx_fail_n = 0;
            uint8_t cur[8];
            memset(cur, 0, sizeof(cur));
            if (len > 0) memcpy(cur, payload, len < 8u ? len : 8u);
            if ((sent == 0 && para != 0 && tx_fail_n < 10) ||
                (!last_tx_valid || memcmp(cur, last_tx_hdr, 8) != 0)) {
                memcpy(last_tx_hdr, cur, 8);
                last_tx_valid = 1;
                if (sent == 0 && para != 0) {
                    tx_fail_n++;
                    wm_log(wm, "MP_TX FAIL#%d port=%u para=0x%04X len=%u", tx_fail_n, (unsigned)port, (unsigned)para, (unsigned)len);
                } else if (tx_chg_n < 60) {
                    tx_chg_n++;
                    wm_log(wm, "MP_TX chg#%d (seq=%u) port=%u para=0x%04X len=%u d=%02X%02X%02X%02X%02X%02X%02X%02X",
                           tx_chg_n, (unsigned)wm->mp_tx_seq[port & 15u], (unsigned)port, (unsigned)para, (unsigned)len,
                           cur[0], cur[1], cur[2], cur[3], cur[4], cur[5], cur[6], cur[7]);
                }
            }
        }

        memset(cb, 0, sizeof(cb));
        wm_put16le(cb + 0, 0x81u);
        wm_put16le(cb + 2, 0);
        wm_put16le(cb + 8, (uint16_t)WM_CODE_PORT_SEND);
        wm_put16le(cb + 0x0A, port);
        wm_put16le(cb + 0x0C, para);
        wm_put16le(cb + 0x10, sent);
        wm_put32le(cb + 0x14, data_addr);
        wm_put16le(cb + 0x18, len);
        {
            uint16_t tseq = (port < 16u) ? (wm->mp_tx_seq[port]++ & 0x7FFFu) : 0u;
            wm_put16le(cb + 0x1A, (uint16_t)(tseq << 1));
        }
        wm_put32le(cb + 0x1C, callback);
        wm_put32le(cb + 0x20, arg);
        wm_delay_enqueue(wm, cb, 1);
        break;
    }

    case 0x10: /* END_MP */
        if (wm->estado != 0) wm_write32(wm, wm->estado + WMS_MP_FLAG_OFF, 0u);
        if (wm->state == WM_ST_MP_CHILD) {
            wm_set_state(wm, WM_ST_CHILD);
        } else if (wm->state == WM_ST_MP_PARENT) {
            wm_set_state(wm, WM_ST_PARENT);
        }
        wm_reply_simple(wm, api, 0);
        break;

    case 0x18: { /* SET_GAMEINFO: +4 userGameInfo, +8 长度 */
        uint32_t info_addr = p[0];
        uint16_t info_len = (uint16_t)p[1];

        if (info_len > (uint16_t)WM_GAME_INFO_MAX) info_len = (uint16_t)WM_GAME_INFO_MAX;
        if ((info_addr & 0xFF000000u) == 0x02000000u && info_len > 0) {
            wm_mem_read(wm, info_addr, wm->game_info, info_len);
        }
        wm->game_info_len = info_len;
        wm->next_announce_ms = 0;
        wm_reply_simple(wm, api, 0);
        break;
    }

    case 0x1E: { /* MEASURE_CHANNEL: +6 频道, +8 ms */
        uint16_t ch = wm_read16(wm, cmd_buf_addr + 6);
        uint16_t ms = (uint16_t)p[1];

        if (ms < 5) ms = 5;
        if (ms > 200) ms = 200;
        memset(cb, 0, sizeof(cb));
        wm_put16le(cb + 0, 0x1Eu);
        wm_put16le(cb + 2, 0);
        wm_put16le(cb + 8, ch);
        wm_put16le(cb + 0x0A, 0);
        wm_delay_enqueue(wm, cb, ms);
        break;
    }

    case 0x14: case 0x19: case 0x1D: case 0x1F: case 0x20:
    case 0x21: case 0x22: case 0x23: case 0x24: case 0x25: case 0x27: case 0x28:
        /* SET_WEPKEY / SET_BEACON_IND / SET_LIFETIME / INIT_W_COUNTER / GET_W_COUNTER /
           SET_ENTRY / AUTO_DEAUTH / SET_MP_PARAMETER / SET_BEACON_PERIOD / AUTO_DISCONNECT /
           SET_WEPKEY_EX / SET_PS_MODE：直接成功。 */
        wm_reply_simple(wm, api, 0);
        break;

    case 0x26: { /* START_SCAN_EX: +2 channelList, +4 scanBuf, +8 scanBufSize, +A maxChannelTime */
        uint16_t ch_mask = wm_read16(wm, cmd_buf_addr + 2);
        uint32_t scan_buf = p[0];
        uint16_t buf_size = (uint16_t)(p[1] & 0xFFFFu);
        uint16_t ms = (uint16_t)((p[1] >> 16) & 0xFFFFu);
        uint16_t count = 0;
        uint32_t k;

        if (ms < 10) ms = 10;
        if (ms > 500) ms = 500;
        wm_set_state(wm, WM_ST_SCAN);

        memset(cb, 0, sizeof(cb));
        wm_put16le(cb + 0, 0x26u);
        wm_put16le(cb + 2, 0);
        wm_put16le(cb + 8, (uint16_t)WM_CODE_PARENT_NOT_FOUND);
        wm_put16le(cb + 0x0A, ch_mask);
        wm_put16le(cb + 0x0E, 0);

        if ((scan_buf & 0xFF000000u) == 0x02000000u && buf_size >= 0xC0u) {
            for (k = 0; k < WM_GROUP_SLOTS && (uint32_t)(count + 1u) * 0xC0u <= buf_size; ++k) {
                wm_group *g = &wm->groups[k];
                uint16_t gch;
                uint32_t dst;
                if (!g->used) continue;
                if (wm->now_ms > g->seen_ms + (uint64_t)WM_GROUP_TTL_MS) continue;
                gch = wm_le16(g->param + WMP_CHANNEL_OFF);
                if (gch == 0 || gch > 13) gch = 1;
                if (ch_mask != 0 && (ch_mask & (uint16_t)(1u << (gch - 1u))) == 0) continue;

                dst = scan_buf + (uint32_t)count * 0xC0u;
                wm_fill_bss(wm, dst, g, gch);
                wm_put32le(cb + 0x10u + (uint32_t)count * 4u, dst);
                wm_put16le(cb + 0x50u + (uint32_t)count * 2u, 3u);
                count++;
            }
        }

        if (count > 0) {
            wm_put16le(cb + 8, (uint16_t)WM_CODE_PARENT_FOUND);
            wm_put16le(cb + 0x0E, count);
            wm_log(wm, "START_SCAN_EX 命中 %u 个房主 (ch_mask=0x%04X)", (unsigned)count, (unsigned)ch_mask);
        }
        wm_delay_enqueue(wm, cb, ms);
        break;
    }

    default:
        wm_log(wm, "UNHANDLED WM_CMD api=0x%02X p0=%08X p1=%08X p2=%08X p3=%08X",
               (unsigned)api, p[0], p[1], p[2], p[3]);
        wm_reply_simple(wm, api, 1);
        break;
    }

    return 1;
}

/* ------------------------------------------------------------ 聊天通道 */

void wm_bridge_set_chat_cb(wm_bridge *wm, wm_chat_fn cb, void *user)
{
    if (wm == NULL) return;
    wm->chat_cb = cb;
    wm->chat_user = user;
}

/* 把昵称与正文编码成 [name_len][name][text] 帧；超长按上限截断。 */
static uint16_t wm_chat_encode(const char *sender_name, const char *text, uint8_t *frame)
{
    size_t name_len;
    size_t text_len;

    name_len = strlen(sender_name);
    if (name_len > (size_t)WM_CHAT_NAME_MAX) name_len = (size_t)WM_CHAT_NAME_MAX;
    text_len = strlen(text);
    if (text_len > (size_t)WM_CHAT_TEXT_MAX) text_len = (size_t)WM_CHAT_TEXT_MAX;

    frame[0] = (uint8_t)name_len;
    if (name_len > 0) memcpy(frame + 1, sender_name, name_len);
    if (text_len > 0) memcpy(frame + 1 + name_len, text, text_len);
    return (uint16_t)(1u + name_len + text_len);
}

int wm_bridge_send_chat(wm_bridge *wm, const char *sender_name, const char *text)
{
    uint8_t frame[WM_CHAT_FRAME_MAX];
    uint16_t frame_len;
    uint8_t my_peer;
    int sent = 0;
    uint32_t pid;

    if (wm == NULL || wm->transport == NULL || text == NULL || text[0] == '\0') return -1;
    if (sender_name == NULL || sender_name[0] == '\0') sender_name = WM_CHAT_DEFAULT_NAME;

    frame_len = wm_chat_encode(sender_name, text, frame);

    my_peer = dswan_get_peer_id(wm->transport);
    if (my_peer == 0) {
        /* 房主：逐个别发给已连客机（1..7）。 */
        for (pid = 1; pid <= (uint32_t)WM_MAX_GUESTS; ++pid) {
            if (!wm_peer_connected(wm, (uint8_t)pid)) continue;
            if (dswan_send(wm->transport, (uint8_t)pid, WM_CHAN_CHAT,
                           frame, frame_len) == 0) {
                sent += 1;
            }
        }
    } else {
        /* 客机：只发给房主（peer 0）。 */
        if (dswan_send(wm->transport, 0, WM_CHAN_CHAT, frame, frame_len) == 0) sent = 1;
    }

    if (sent <= 0) return -1;
    return sent;
}

/* 收到聊天帧：安全切分昵称/正文，房主转发给其它客机，最后回调上层。 */
static void wm_on_chat(wm_bridge *wm, uint8_t src_peer, const uint8_t *buf, uint16_t len)
{
    char name[WM_CHAT_NAME_MAX + 1u];
    char text[WM_CHAT_TEXT_MAX + 1u];
    uint32_t name_len;
    uint32_t text_len;
    uint8_t my_peer;

    if (wm == NULL || buf == NULL || len < 1u) return;

    name_len = (uint32_t)buf[0];
    if (name_len > WM_CHAT_NAME_MAX) name_len = WM_CHAT_NAME_MAX;  /* 声明长度不可信 */
    if (1u + name_len > (uint32_t)len) return;                     /* 帧比声明短，丢弃 */

    text_len = (uint32_t)len - 1u - name_len;
    if (text_len > WM_CHAT_TEXT_MAX) text_len = WM_CHAT_TEXT_MAX;

    if (name_len > 0) memcpy(name, buf + 1, (size_t)name_len);
    name[name_len] = '\0';
    if (text_len > 0) memcpy(text, buf + 1u + name_len, (size_t)text_len);
    text[text_len] = '\0';

    my_peer = dswan_get_peer_id(wm->transport);
    if (my_peer == 0) {
        /* 房主：把原始帧转发给除来源外的其它已连客机（多客机互通）。 */
        uint32_t pid;

        for (pid = 1; pid <= (uint32_t)WM_MAX_GUESTS; ++pid) {
            if ((uint8_t)pid == src_peer) continue;
            if (!wm_peer_connected(wm, (uint8_t)pid)) continue;
            (void)dswan_send(wm->transport, (uint8_t)pid, WM_CHAN_CHAT, buf, len);
        }
    }

    if (wm->chat_cb != NULL) {
        wm->chat_cb(wm->chat_user, src_peer, name, text);
    }
}

/* --------------------------------------------------------------- 生命周期 */

void wm_bridge_set_event_cb(wm_bridge *wm, wm_event_fn cb, void *user)
{
    if (wm == NULL) return;
    wm->event_cb = cb;
    wm->event_user = user;
}

/* 本端离开房间时通知仍在场的对端：LEAVE 每端连发 2 次，防单包 UDP 丢失。
 * 必须在 dswan_destroy 之前调用（依赖 transport 仍可用）。 */
static void wm_send_room_close_all(wm_bridge *wm)
{
    uint8_t my_peer;
    uint32_t pid;

    if (wm == NULL || wm->transport == NULL) return;

    my_peer = dswan_get_peer_id(wm->transport);
    if (my_peer == 0) {
        /* 房主：通知所有已连客机（传输层已建链或本端客表仍登记的都算）。 */
        for (pid = 1; pid <= (uint32_t)WM_MAX_GUESTS; ++pid) {
            int linked = (dswan_get_peer_link(wm->transport, (uint8_t)pid) != DSWAN_LINK_NONE);
            int listed = wm->guests[pid].used;
            uint8_t aid;

            if (!linked && !listed) continue;
            aid = listed ? wm->guests[pid].aid : (uint8_t)pid;
            wm_send_leave(wm, (uint8_t)pid, aid, CTRL_LEAVE_REASON_ROOM_CLOSE, wm->mac);
            wm_send_leave(wm, (uint8_t)pid, aid, CTRL_LEAVE_REASON_ROOM_CLOSE, wm->mac);
        }
    } else {
        /* 客机：通知房主（peer 0）。 */
        wm_send_leave(wm, 0, (uint8_t)wm->my_aid, CTRL_LEAVE_REASON_ROOM_CLOSE, wm->mac);
        wm_send_leave(wm, 0, (uint8_t)wm->my_aid, CTRL_LEAVE_REASON_ROOM_CLOSE, wm->mac);
    }
}

wm_bridge *wm_bridge_create(dswan_ctx *transport, const wm_host_ops *ops)
{
    wm_bridge *wm;
    uint32_t seed;

    if (transport == NULL || ops == NULL) return NULL;

    wm = (wm_bridge *)calloc(1, sizeof(*wm));
    if (wm == NULL) return NULL;

    wm->transport = transport;
    wm->ops = *ops;
    wm->state = WM_ST_READY;

    seed = wm_mix32((uint32_t)dswan_now_ms() ^ (uint32_t)(uintptr_t)wm ^
                    (++wm_mac_counter * 0x9E3779B9u));
    wm->mac[0] = 0x00;
    wm->mac[1] = 0x09;
    wm->mac[2] = 0xBF;
    wm->mac[3] = (uint8_t)(seed & 0xFFu);
    wm->mac[4] = (uint8_t)((seed >> 8) & 0xFFu);
    wm->mac[5] = (uint8_t)((seed >> 16) & 0xFFu);
    if ((wm->mac[3] | wm->mac[4] | wm->mac[5]) == 0) wm->mac[3] = 1;

    wm->rel = wm_rel_create(wm_rel_send_cb, wm_rel_deliver_cb, wm);
    if (wm->rel == NULL) {
        free(wm);
        return NULL;
    }
    return wm;
}

void wm_bridge_destroy(wm_bridge *wm)
{
    if (wm == NULL) return;
    /* 释放资源前先向对端广播「房间关闭」，避免对方只能靠心跳超时才感知联机结束。 */
    if (wm->transport != NULL) wm_send_room_close_all(wm);
    if (wm->rel != NULL) wm_rel_destroy(wm->rel);
    free(wm);
}

void wm_bridge_update(wm_bridge *wm, uint64_t now_ms)
{
    dswan_packet pkt;
    int guard = 0;

    if (wm == NULL) return;
    wm->now_ms = now_ms;

    dswan_poll(wm->transport, now_ms);

    while (guard < 256 && dswan_recv(wm->transport, &pkt) == 0) {
        guard += 1;
        if (pkt.channel == WM_CHAN_CTRL) {
            wm_on_ctrl(wm, pkt.src_peer_id, pkt.data, pkt.len);
        } else if (pkt.channel == WM_CHAN_MP_REL) {
            wm_rel_on_rx(wm->rel, pkt.src_peer_id, pkt.data, pkt.len, now_ms);
        } else if (pkt.channel == WM_CHAN_CHAT) {
            wm_on_chat(wm, pkt.src_peer_id, pkt.data, pkt.len);
        }
    }

    wm_rel_tick(wm->rel, now_ms);

    if (wm->join_pending && now_ms >= wm->join_deadline) {
        wm_log(wm, "START_CONNECT 超时（3s 未收到 JOIN_ACK）");
        wm_fail_connect(wm);
    }

    wm_maybe_announce(wm);
    wm_flush_delay(wm);
    wm_flush_rx(wm);
    if (wm->state == WM_ST_MP_PARENT || wm->state == WM_ST_MP_CHILD) {
        static uint64_t next_stat_ms = 0;
        static uint16_t prev_tx = 0, prev_rx = 0;
        if (now_ms >= next_stat_ms && (wm->mp_tx_seq[13] != 0 || wm->mp_rx_seq[13] != 0)) {
            uint16_t cur_tx = wm->mp_tx_seq[13];
            uint16_t cur_rx = wm->mp_rx_seq[13];
            if (cur_tx != prev_tx || cur_rx != prev_rx || next_stat_ms != 0) {
                wm_log(wm, "MP_STAT tx13=%u(+%u) rx13=%u(+%u) rxQ=%d",
                       (unsigned)cur_tx, (unsigned)(uint16_t)(cur_tx - prev_tx),
                       (unsigned)cur_rx, (unsigned)(uint16_t)(cur_rx - prev_rx),
                       wm->rx_count);
            }
            prev_tx = cur_tx;
            prev_rx = cur_rx;
            next_stat_ms = now_ms + 2000u;
        }
    }
}

void wm_bridge_get_mac(const wm_bridge *wm, uint8_t out_mac[6])
{
    if (out_mac == NULL) return;
    if (wm == NULL) {
        memset(out_mac, 0, 6);
        return;
    }
    memcpy(out_mac, wm->mac, 6);
}
