#ifndef DSWAN_SIGNALING_H
#define DSWAN_SIGNALING_H
#include <stdint.h>

enum {
    DSWAN_OK = 0,
    DSWAN_ERR_NET = -1,
    DSWAN_ERR_ROOM = -2,
    DSWAN_ERR_VERSION = -3,
    DSWAN_ERR_FULL = -4,
    DSWAN_ERR_AUTH = -5,
    DSWAN_ERR_ADDR = -6,
    DSWAN_ERR_PARSE = -7
};

typedef struct {
    char pub_ip[40];
    uint16_t pub_port;
    char loc_ip[40];
    uint16_t loc_port;
    int has_loc;
} dswan_endpoint;

typedef struct {
    uint8_t peer_id;
    dswan_endpoint ep;
} dswan_peer_info;

int dswan_sig_create(const char *server_url, const dswan_endpoint *self_ep, const char *version,
                     char out_code[8], char out_token[64], uint8_t *out_peer_id, uint16_t *out_relay_port);
int dswan_sig_join(const char *server_url, const char *code, const dswan_endpoint *self_ep, const char *version,
                   char out_token[64], uint8_t *out_peer_id, uint16_t *out_relay_port, dswan_endpoint *out_host);
int dswan_sig_heartbeat_host(const char *server_url, const char *code, const char *token,
                             dswan_peer_info *out_peers, int max_peers, int *out_count);
int dswan_sig_heartbeat_guest(const char *server_url, const char *code, const char *token,
                              dswan_endpoint *out_host);
int dswan_sig_leave(const char *server_url, const char *code, const char *token);
#endif /* DSWAN_SIGNALING_H */
