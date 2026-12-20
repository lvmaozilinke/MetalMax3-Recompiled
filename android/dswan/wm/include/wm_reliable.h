#ifndef WM_RELIABLE_H
#define WM_RELIABLE_H
#include <stdint.h>

#define WM_REL_MAX_PAYLOAD 512
#define WM_REL_MAX_PEERS   8

typedef int (*wm_rel_send_fn)(void *user, uint8_t dst_peer_id, const uint8_t *buf, uint16_t len);
typedef void (*wm_rel_deliver_fn)(void *user, uint8_t src_peer_id, uint16_t wm_port,
                                  uint16_t src_aid, const uint8_t *data, uint16_t len);

typedef struct wm_reliable wm_reliable;

wm_reliable *wm_rel_create(wm_rel_send_fn send_fn, wm_rel_deliver_fn deliver_fn, void *user);
void wm_rel_destroy(wm_reliable *rel);
void wm_rel_reset_peer(wm_reliable *rel, uint8_t peer_id);

/* 发送一条可靠有序 MP 帧（内部自动编号、缓存并在未 ACK 时每 80ms 重传）。返回 0 成功，-1 队列满/参数错。 */
int wm_rel_send(wm_reliable *rel, uint8_t dst_peer_id, uint16_t wm_port, uint16_t src_aid,
                const uint8_t *data, uint16_t len, uint64_t now_ms);

/* 收到 WM_CHAN_MP_REL 的原始 UDP/中继负载时喂入。 */
void wm_rel_on_rx(wm_reliable *rel, uint8_t src_peer_id, const uint8_t *buf, uint16_t len, uint64_t now_ms);

/* 周期驱动重传（建议每帧/每 10ms 调用）。 */
void wm_rel_tick(wm_reliable *rel, uint64_t now_ms);
#endif
