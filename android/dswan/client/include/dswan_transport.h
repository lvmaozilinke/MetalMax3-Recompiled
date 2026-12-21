#ifndef DSWAN_TRANSPORT_H
#define DSWAN_TRANSPORT_H

#include <stdint.h>

enum {
    DSWAN_LINK_NONE = 0,
    DSWAN_LINK_PROBING,
    DSWAN_LINK_LAN_DIRECT,
    DSWAN_LINK_P2P_DIRECT,
    DSWAN_LINK_RELAY
};

enum {
    DSWAN_STATE_IDLE = 0,
    DSWAN_STATE_CONNECTING,
    DSWAN_STATE_READY,
    DSWAN_STATE_ERROR
};

typedef struct {
    char server_url[256];
    uint16_t udp_port;
    char version[32];
    int sim_delay_ms;
    int sim_loss_pct;
    int force_relay;
    int block_lan;
} dswan_config;

typedef struct {
    uint8_t src_peer_id;
    uint8_t channel;
    uint16_t len;
    uint8_t data[1392];
} dswan_packet;

typedef struct dswan_ctx dswan_ctx;

dswan_ctx *dswan_create(const dswan_config *cfg);
void dswan_destroy(dswan_ctx *ctx);
int dswan_host_start(dswan_ctx *ctx);
int dswan_guest_join(dswan_ctx *ctx, const char *code);
void dswan_poll(dswan_ctx *ctx, uint64_t now_ms);
int dswan_send(dswan_ctx *ctx, uint8_t dst_peer_id, uint8_t channel, const uint8_t *data, uint16_t len);
int dswan_recv(dswan_ctx *ctx, dswan_packet *out_pkt);
int dswan_get_state(const dswan_ctx *ctx);
int dswan_get_error(const dswan_ctx *ctx);
const char *dswan_get_code(const dswan_ctx *ctx);
uint8_t dswan_get_peer_id(const dswan_ctx *ctx);
int dswan_get_peer_link(const dswan_ctx *ctx, uint8_t peer_id);
int dswan_get_peer_rtt(const dswan_ctx *ctx, uint8_t peer_id);
const char *dswan_link_name(int link);
uint64_t dswan_now_ms(void);
const char *dswan_last_create_error(void);

#endif /* DSWAN_TRANSPORT_H */
