#ifndef WM_DATASHARING_H
#define WM_DATASHARING_H
#include <stdint.h>

#define WM_DS_MAX_BYTES 64

typedef int (*wm_ds_send_fn)(void *user, uint8_t dst_peer_id, const uint8_t *buf, uint16_t len);

typedef struct wm_datasharing wm_datasharing;

wm_datasharing *wm_ds_create(wm_ds_send_fn send_fn, void *user);
void wm_ds_destroy(wm_datasharing *ds);

/* 初始化一局 DataSharing（aid=0 为 Host，aid=1..7 为 Guest；lookahead 默认 2，范围 1..12）。 */
void wm_ds_start(wm_datasharing *ds, uint16_t aid, uint16_t aid_bitmap, uint16_t data_len, int lookahead);

/* 单步推进：输入本端 data_len 字节；若当前 seq 已收齐所有在线玩家数据，写入 out_dataset（按 bitmap 顺排），
   写 *out_received_bitmap 并返回 0；尚未就绪返回 5（对应 WM_ERRCODE_NO_DATASET）。 */
int wm_ds_step(wm_datasharing *ds, uint16_t ready_bitmap, const uint8_t *send_data,
               uint8_t *out_dataset, uint16_t *out_received_bitmap, uint16_t *out_seq, uint64_t now_ms);

/* 收到 WM_CHAN_DS 报文时喂入。 */
void wm_ds_on_rx(wm_datasharing *ds, uint8_t src_peer_id, const uint8_t *buf, uint16_t len);
int wm_ds_get_lookahead(const wm_datasharing *ds);
#endif
