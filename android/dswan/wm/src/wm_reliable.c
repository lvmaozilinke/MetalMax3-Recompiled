/*
 * wm_reliable.c -- 可靠有序 MP 传输通道（WM_CHAN_MP_REL）
 *
 * 报文格式（大端）：
 *   DATA (type=1): [0]=1 [1..2]=seq [3..4]=wm_port [5..6]=src_aid [7..8]=len [9..]=payload
 *   ACK  (type=2): [0]=2 [1..2]=ack_seq   （累计确认：seq <= ack_seq 的包均已按序交付）
 *
 * 每个 peer 独立维护 32 深发送滑窗与 32 深接收重排缓冲，RTO = 80ms。
 */
#include "wm_reliable.h"

#include <stdlib.h>
#include <string.h>

#define WM_REL_WIN       64
#define WM_REL_HDR       9
#define WM_REL_RTO_MS    80
#define WM_REL_TYPE_DATA 1
#define WM_REL_TYPE_ACK  2

typedef struct {
    uint8_t  used;
    uint16_t seq;
    uint16_t wm_port;
    uint16_t src_aid;
    uint16_t len;
    uint64_t last_tx_ms;
    uint8_t  data[WM_REL_MAX_PAYLOAD];
} wm_rel_slot;

typedef struct {
    uint16_t    tx_next_seq; /* 下一个要分配的新序号 */
    uint16_t    rx_next_seq; /* 期望的下一个按序序号 */
    wm_rel_slot tx[WM_REL_WIN];
    wm_rel_slot rx[WM_REL_WIN];
} wm_rel_peer;

struct wm_reliable {
    wm_rel_send_fn    send_fn;
    wm_rel_deliver_fn deliver_fn;
    void             *user;
    wm_rel_peer       peer[WM_REL_MAX_PEERS];
};

/* ---------------- 小工具 ---------------- */

static uint16_t rel_get16(const uint8_t *p)
{
    return (uint16_t)(((uint16_t)p[0] << 8) | (uint16_t)p[1]);
}

static void rel_put16(uint8_t *p, uint16_t v)
{
    p[0] = (uint8_t)(v >> 8);
    p[1] = (uint8_t)(v & 0xFFu);
}

/* 环形序号比较：a 是否 <= b（窗口 32 远小于 32768，不会歧义）。 */
static int rel_seq_le(uint16_t a, uint16_t b)
{
    return (uint16_t)(b - a) < 0x8000;
}

static void rel_build_data(uint8_t *frame, const wm_rel_slot *s)
{
    frame[0] = (uint8_t)WM_REL_TYPE_DATA;
    rel_put16(frame + 1, s->seq);
    rel_put16(frame + 3, s->wm_port);
    rel_put16(frame + 5, s->src_aid);
    rel_put16(frame + 7, s->len);
    if (s->len > 0) memcpy(frame + WM_REL_HDR, s->data, (size_t)s->len);
}

static void rel_send_ack(wm_reliable *rel, uint8_t dst_peer_id, uint16_t ack_seq)
{
    uint8_t buf[3];

    if (rel->send_fn == NULL) return;
    buf[0] = (uint8_t)WM_REL_TYPE_ACK;
    rel_put16(buf + 1, ack_seq);
    (void)rel->send_fn(rel->user, dst_peer_id, buf, (uint16_t)sizeof buf);
}

static void rel_deliver(wm_reliable *rel, uint8_t src_peer_id, uint16_t wm_port,
                        uint16_t src_aid, const uint8_t *data, uint16_t len)
{
    if (rel->deliver_fn == NULL) return;
    rel->deliver_fn(rel->user, src_peer_id, wm_port, src_aid, data, len);
}

/* ---------------- 生命周期 ---------------- */

wm_reliable *wm_rel_create(wm_rel_send_fn send_fn, wm_rel_deliver_fn deliver_fn, void *user)
{
    wm_reliable *rel;

    if (send_fn == NULL) return NULL;
    rel = (wm_reliable *)calloc(1, sizeof *rel);
    if (rel == NULL) return NULL;
    rel->send_fn = send_fn;
    rel->deliver_fn = deliver_fn;
    rel->user = user;
    return rel;
}

void wm_rel_destroy(wm_reliable *rel)
{
    if (rel == NULL) return;
    free(rel);
}

void wm_rel_reset_peer(wm_reliable *rel, uint8_t peer_id)
{
    if (rel == NULL) return;
    if (peer_id >= WM_REL_MAX_PEERS) return;
    memset(&rel->peer[peer_id], 0, sizeof rel->peer[peer_id]);
}

/* ---------------- 发送 ---------------- */

int wm_rel_send(wm_reliable *rel, uint8_t dst_peer_id, uint16_t wm_port, uint16_t src_aid,
                const uint8_t *data, uint16_t len, uint64_t now_ms)
{
    wm_rel_peer *p;
    wm_rel_slot *s;
    uint8_t      frame[WM_REL_HDR + WM_REL_MAX_PAYLOAD];
    uint16_t     seq;

    if (rel == NULL || rel->send_fn == NULL) return -1;
    if (dst_peer_id >= WM_REL_MAX_PEERS) return -1;
    if (len > WM_REL_MAX_PAYLOAD) return -1;
    if (len > 0 && data == NULL) return -1;

    p = &rel->peer[dst_peer_id];
    seq = p->tx_next_seq;

    /* 滑窗满：该槽位仍被一个未 ACK 的旧包占用。 */
    s = &p->tx[seq % WM_REL_WIN];
    if (s->used) return -1;

    s->used = 1;
    s->seq = seq;
    s->wm_port = wm_port;
    s->src_aid = src_aid;
    s->len = len;
    s->last_tx_ms = now_ms;
    if (len > 0) memcpy(s->data, data, (size_t)len);

    p->tx_next_seq = (uint16_t)(seq + 1u);

    rel_build_data(frame, s);
    (void)rel->send_fn(rel->user, dst_peer_id, frame, (uint16_t)(WM_REL_HDR + (int)len));
    return 0;
}

/* ---------------- 接收 ---------------- */

void wm_rel_on_rx(wm_reliable *rel, uint8_t src_peer_id, const uint8_t *buf, uint16_t len, uint64_t now_ms)
{
    wm_rel_peer *p;
    uint8_t      type;

    (void)now_ms;

    if (rel == NULL || buf == NULL) return;
    if (src_peer_id >= WM_REL_MAX_PEERS) return;
    if (len < 1) return;

    p = &rel->peer[src_peer_id];
    type = buf[0];

    if (type == (uint8_t)WM_REL_TYPE_DATA) {
        uint16_t       seq, wm_port, src_aid, dlen;
        const uint8_t *payload;

        if (len < WM_REL_HDR) return;

        seq = rel_get16(buf + 1);
        wm_port = rel_get16(buf + 3);
        src_aid = rel_get16(buf + 5);
        dlen = rel_get16(buf + 7);

        if (dlen > WM_REL_MAX_PAYLOAD) return;
        if ((uint32_t)WM_REL_HDR + (uint32_t)dlen > (uint32_t)len) return;
        payload = buf + WM_REL_HDR;

        /* 1) 旧的重复包：只补一个 ACK，不重复交付。 */
        if (rel_seq_le(seq, (uint16_t)(p->rx_next_seq - 1u))) {
            rel_send_ack(rel, src_peer_id, (uint16_t)(p->rx_next_seq - 1u));
            return;
        }

        /* 2) 乱序超前但在窗口内：缓存，等空洞补齐。 */
        if (seq != p->rx_next_seq) {
            if (rel_seq_le(p->rx_next_seq, seq) &&
                rel_seq_le(seq, (uint16_t)(p->rx_next_seq + WM_REL_WIN - 1))) {
                wm_rel_slot *slot = &p->rx[seq % WM_REL_WIN];

                if (!(slot->used && slot->seq == seq)) {
                    slot->used = 1;
                    slot->seq = seq;
                    slot->wm_port = wm_port;
                    slot->src_aid = src_aid;
                    slot->len = dlen;
                    if (dlen > 0) memcpy(slot->data, payload, (size_t)dlen);
                }
            }
            rel_send_ack(rel, src_peer_id, (uint16_t)(p->rx_next_seq - 1u));
            return;
        }

        /* 3) 正好是期望的序号：交付并连续抽出所有后续就绪包。 */
        rel_deliver(rel, src_peer_id, wm_port, src_aid, payload, dlen);
        p->rx_next_seq = (uint16_t)(p->rx_next_seq + 1u);

        for (;;) {
            wm_rel_slot *slot = &p->rx[p->rx_next_seq % WM_REL_WIN];

            if (!slot->used || slot->seq != p->rx_next_seq) break;
            rel_deliver(rel, src_peer_id, slot->wm_port, slot->src_aid, slot->data, slot->len);
            slot->used = 0;
            p->rx_next_seq = (uint16_t)(p->rx_next_seq + 1u);
        }

        rel_send_ack(rel, src_peer_id, (uint16_t)(p->rx_next_seq - 1u));
        return;
    }

    if (type == (uint8_t)WM_REL_TYPE_ACK) {
        uint16_t ack_seq;
        int      i;

        if (len < 3) return;
        ack_seq = rel_get16(buf + 1);

        for (i = 0; i < WM_REL_WIN; i++) {
            if (p->tx[i].used && rel_seq_le(p->tx[i].seq, ack_seq)) p->tx[i].used = 0;
        }
        return;
    }
}

/* ---------------- 重传驱动 ---------------- */

void wm_rel_tick(wm_reliable *rel, uint64_t now_ms)
{
    uint8_t frame[WM_REL_HDR + WM_REL_MAX_PAYLOAD];
    int     pid, i;

    if (rel == NULL || rel->send_fn == NULL) return;

    for (pid = 0; pid < WM_REL_MAX_PEERS; pid++) {
        wm_rel_peer *p = &rel->peer[pid];

        for (i = 0; i < WM_REL_WIN; i++) {
            wm_rel_slot *s = &p->tx[i];

            if (!s->used) continue;

            if (now_ms < s->last_tx_ms) { /* 时钟回退：重新对齐，避免立刻狂重传 */
                s->last_tx_ms = now_ms;
                continue;
            }
            if ((now_ms - s->last_tx_ms) < (uint64_t)WM_REL_RTO_MS) continue;

            rel_build_data(frame, s);
            (void)rel->send_fn(rel->user, (uint8_t)pid, frame,
                               (uint16_t)(WM_REL_HDR + (int)s->len));
            s->last_tx_ms = now_ms;
        }
    }
}
