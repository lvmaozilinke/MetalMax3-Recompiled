#ifndef WM_BRIDGE_H
#define WM_BRIDGE_H
#include <stdint.h>
#include "dswan_transport.h"

typedef struct {
    void *user;
    void (*mem_read)(void *user, uint32_t addr, void *dst, uint32_t len);
    void (*mem_write)(void *user, uint32_t addr, const void *src, uint32_t len);
    void (*fifo_to_arm9)(void *user, uint32_t word);
    void (*log)(void *user, const char *msg);
} wm_host_ops;

typedef struct wm_bridge wm_bridge;

wm_bridge *wm_bridge_create(dswan_ctx *transport, const wm_host_ops *ops);
void wm_bridge_destroy(wm_bridge *wm);

/* ARM9 通过 FIFO(service 10) 发来的命令缓冲地址；返回 1 表示已处理，0 表示忽略。 */
int wm_bridge_on_cmd(wm_bridge *wm, uint32_t cmd_buf_addr);

/* 每帧/周期驱动（内部调用 dswan_poll、wm_rel_tick、广播 ANNOUNCE、投递延迟回调与收到的数据包）。 */
void wm_bridge_update(wm_bridge *wm, uint64_t now_ms);

/* 获取本虚拟 DS 的 6 字节 MAC（00:09:BF:xx:xx:xx）。 */
void wm_bridge_get_mac(const wm_bridge *wm, uint8_t out_mac[6]);

/* --------------------------------------------------------------- 连接事件 */

/* 联机结束/开始事件。peer_id 语义：HOST_LEFT 恒为 0；GUEST_LEFT/GUEST_JOINED
 * 为离开/加入的客机 peer id（1..7）。事件与游戏内联机状态无关：即便双方还没
 * 进入游戏内联机（尚未 JOIN_ACK / 尚未 START_MP），离开通知也会上报。 */
enum {
    WM_EV_HOST_LEFT = 1,
    WM_EV_GUEST_LEFT = 2,
    WM_EV_GUEST_JOINED = 3
};

typedef void (*wm_event_fn)(void *user, int event_type, uint8_t peer_id);

/* 注册连接事件回调；cb 为 NULL 表示注销。user 原样回传给 cb。
 * 回调在 wm_bridge_update 的调用线程上下文里同步触发；回调期间可以继续调用
 * wm_bridge 的其它 API，但不得递归调用 wm_bridge_destroy。 */
void wm_bridge_set_event_cb(wm_bridge *wm, wm_event_fn cb, void *user);

/* ------------------------------------------------------- 独立聊天通道 */

/* 聊天回调：src_peer_id 为对端 peer id，sender_name/text 均为以 '\0' 结尾的 UTF-8
 * 字符串（仅在回调期间有效，需要留存请自行拷贝）。 */
typedef void (*wm_chat_fn)(void *user, uint8_t src_peer_id, const char *sender_name, const char *text);

/* 注册聊天回调；cb 为 NULL 表示注销。user 原样回传给 cb。 */
void wm_bridge_set_chat_cb(wm_bridge *wm, wm_chat_fn cb, void *user);

/* 发送一条聊天消息（WM_CHAN_CHAT=3，与 WM 的 CTRL/MP 通道互不影响）：
 * sender_name 为空则用默认名 "Player"，昵称截断到 32 字节、正文截断到 240 字节。
 * 房主发送给所有已连客机，客机发送给房主。
 * 返回实际发送成功的对端数量；失败或无对端可发返回 -1。 */
int wm_bridge_send_chat(wm_bridge *wm, const char *sender_name, const char *text);
#endif
