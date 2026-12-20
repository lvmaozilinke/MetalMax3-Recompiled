/*
 * dswan_signaling.c -- ds-wan-net Phase 2 HTTP 房间信令客户端。
 *
 * 严格实现 docs/PROTOCOL.md §2：
 *   POST /create  -> code / token / peer_id / relay_port
 *   POST /join    -> token / peer_id / relay_port / host <ip> <port> <lip|-> <lport|0>
 *   POST /heartbeat（Host）-> 若干 `peer <id> <ip> <port> <lip|-> <lport|0>` 或 none
 *   POST /heartbeat（Guest）-> `host <ip> <port> <lip|-> <lport|0>`
 *   POST /leave   -> ok
 *
 * 所有响应均为纯文本行，逐行 sscanf 解析，不依赖 JSON。
 */

#include "dswan_signaling.h"
#include "dswan_http.h"

#include <stdio.h>
#include <string.h>

#define DSWAN_HTTP_TIMEOUT_MS 3000
#define DSWAN_RESP_CAP 4096
#define DSWAN_IP_CAP 40

static void dswan_copy(char *dst, size_t cap, const char *src)
{
    size_t len;

    if (dst == NULL || cap == 0) return;
    if (src == NULL) src = "";
    len = strlen(src);
    if (len >= cap) len = cap - 1;
    memcpy(dst, src, len);
    dst[len] = '\0';
}

/* 迭代文本行（去掉 \r），返回 1 表示取到一行。 */
static int dswan_next_line(const char **cursor, char *line, size_t cap)
{
    const char *p;
    const char *end;
    size_t len;

    if (cursor == NULL || *cursor == NULL || line == NULL || cap == 0) return 0;
    p = *cursor;
    if (*p == '\0') return 0;

    end = strchr(p, '\n');
    len = (end != NULL) ? (size_t)(end - p) : strlen(p);
    while (len > 0 && p[len - 1] == '\r') len -= 1;
    if (len >= cap) len = cap - 1;
    memcpy(line, p, len);
    line[len] = '\0';

    *cursor = (end != NULL) ? (end + 1) : (p + strlen(p));
    return 1;
}

/* 填充 `<pub_ip> <pub_port> <loc_ip|-> <loc_port|0>` 形式的对端地址。 */
static void dswan_fill_endpoint(dswan_endpoint *ep, const char *ip, unsigned int pub_port,
                                const char *lip, unsigned int loc_port)
{
    memset(ep, 0, sizeof(*ep));
    dswan_copy(ep->pub_ip, sizeof(ep->pub_ip), ip);
    ep->pub_port = (uint16_t)pub_port;

    if (lip != NULL && lip[0] != '\0' && strcmp(lip, "-") != 0 &&
        loc_port > 0 && loc_port <= 65535u) {
        dswan_copy(ep->loc_ip, sizeof(ep->loc_ip), lip);
        ep->loc_port = (uint16_t)loc_port;
        ep->has_loc = 1;
    }
}

static int dswan_append_version(char *url, size_t cap, const char *version)
{
    size_t len;
    int n;

    if (version == NULL || version[0] == '\0') return 0;
    len = strlen(url);
    if (len >= cap) return -1;
    n = snprintf(url + len, cap - len, "&v=%s", version);
    if (n <= 0 || (size_t)n >= cap - len) return -1;
    return 0;
}

static int dswan_self_query(char *out, size_t cap, const dswan_endpoint *ep)
{
    int n;

    if (ep == NULL || ep->pub_ip[0] == '\0' || ep->pub_port == 0) return -1;
    if (ep->has_loc && ep->loc_ip[0] != '\0' && ep->loc_port != 0) {
        n = snprintf(out, cap, "ip=%s&port=%u&lip=%s&lport=%u",
                     ep->pub_ip, (unsigned)ep->pub_port, ep->loc_ip, (unsigned)ep->loc_port);
    } else {
        n = snprintf(out, cap, "ip=%s&port=%u&lip=-&lport=0",
                     ep->pub_ip, (unsigned)ep->pub_port);
    }
    if (n <= 0 || (size_t)n >= cap) return -1;
    return 0;
}

static int dswan_simple_status(int http, const char *body)
{
    if (http < 0) return DSWAN_ERR_NET;
    if (http == 200) return DSWAN_OK;
    if (http == 404) return DSWAN_ERR_ROOM;
    if (http == 403) return DSWAN_ERR_AUTH;
    if (http == 400) return DSWAN_ERR_ADDR;
    if (http == 503) return DSWAN_ERR_FULL;
    if (http == 409) {
        if (body != NULL && strstr(body, "version") != NULL) return DSWAN_ERR_VERSION;
        return DSWAN_ERR_FULL;
    }
    return DSWAN_ERR_PARSE;
}

int dswan_sig_create(const char *server_url, const dswan_endpoint *self_ep, const char *version,
                     char out_code[8], char out_token[64], uint8_t *out_peer_id, uint16_t *out_relay_port)
{
    char query[512];
    char url[2048];
    char resp[DSWAN_RESP_CAP];
    char line[256];
    const char *cursor;
    char code[8] = {0};
    char token[64] = {0};
    unsigned int peer_id = 0;
    unsigned int relay_port = 0;
    unsigned int seen = 0;
    int http;

    if (server_url == NULL || self_ep == NULL || out_code == NULL || out_token == NULL ||
        out_peer_id == NULL || out_relay_port == NULL) {
        return DSWAN_ERR_PARSE;
    }
    if (dswan_self_query(query, sizeof(query), self_ep) != 0) return DSWAN_ERR_ADDR;

    if (snprintf(url, sizeof(url), "%s/create?%s", server_url, query) >= (int)sizeof(url)) {
        return DSWAN_ERR_PARSE;
    }
    if (dswan_append_version(url, sizeof(url), version) != 0) return DSWAN_ERR_PARSE;

    http = dswan_http_request("POST", url, resp, (int)sizeof(resp), DSWAN_HTTP_TIMEOUT_MS);
    if (http < 0) return DSWAN_ERR_NET;
    if (http == 400) return DSWAN_ERR_ADDR;
    if (http == 503) return DSWAN_ERR_FULL;
    if (http != 200) return DSWAN_ERR_PARSE;

    cursor = resp;
    while (dswan_next_line(&cursor, line, sizeof(line))) {
        if (strncmp(line, "code ", 5) == 0 && sscanf(line + 5, "%7s", code) == 1) {
            seen |= 1u;
        } else if (strncmp(line, "token ", 6) == 0 && sscanf(line + 6, "%63s", token) == 1) {
            seen |= 2u;
        } else if (strncmp(line, "peer_id ", 8) == 0 &&
                   sscanf(line + 8, "%u", &peer_id) == 1) {
            seen |= 4u;
        } else if (strncmp(line, "relay_port ", 11) == 0 &&
                   sscanf(line + 11, "%u", &relay_port) == 1) {
            seen |= 8u;
        }
    }

    if (seen != 15u) return DSWAN_ERR_PARSE;
    if (strlen(code) != 6 || peer_id > 255u || relay_port > 65535u) return DSWAN_ERR_PARSE;

    dswan_copy(out_code, 8, code);
    dswan_copy(out_token, 64, token);
    *out_peer_id = (uint8_t)peer_id;
    *out_relay_port = (uint16_t)relay_port;
    return DSWAN_OK;
}

int dswan_sig_join(const char *server_url, const char *code, const dswan_endpoint *self_ep, const char *version,
                   char out_token[64], uint8_t *out_peer_id, uint16_t *out_relay_port, dswan_endpoint *out_host)
{
    char query[512];
    char url[2048];
    char resp[DSWAN_RESP_CAP];
    char line[256];
    const char *cursor;
    char token[64] = {0};
    unsigned int peer_id = 0;
    unsigned int relay_port = 0;
    unsigned int seen = 0;
    int host_ok = 0;
    int http;

    if (server_url == NULL || code == NULL || self_ep == NULL || out_token == NULL ||
        out_peer_id == NULL || out_relay_port == NULL || out_host == NULL) {
        return DSWAN_ERR_PARSE;
    }
    if (dswan_self_query(query, sizeof(query), self_ep) != 0) return DSWAN_ERR_ADDR;

    if (snprintf(url, sizeof(url), "%s/join?code=%s&%s", server_url, code, query) >= (int)sizeof(url)) {
        return DSWAN_ERR_PARSE;
    }
    if (dswan_append_version(url, sizeof(url), version) != 0) return DSWAN_ERR_PARSE;

    http = dswan_http_request("POST", url, resp, (int)sizeof(resp), DSWAN_HTTP_TIMEOUT_MS);
    if (http < 0) return DSWAN_ERR_NET;
    if (http != 200) return dswan_simple_status(http, resp);

    memset(out_host, 0, sizeof(*out_host));
    cursor = resp;
    while (dswan_next_line(&cursor, line, sizeof(line))) {
        if (strncmp(line, "token ", 6) == 0 && sscanf(line + 6, "%63s", token) == 1) {
            seen |= 1u;
        } else if (strncmp(line, "peer_id ", 8) == 0 &&
                   sscanf(line + 8, "%u", &peer_id) == 1) {
            seen |= 2u;
        } else if (strncmp(line, "relay_port ", 11) == 0 &&
                   sscanf(line + 11, "%u", &relay_port) == 1) {
            seen |= 4u;
        } else if (strncmp(line, "host ", 5) == 0) {
            char ip[DSWAN_IP_CAP] = {0};
            char lip[DSWAN_IP_CAP] = {0};
            unsigned int pub_port = 0;
            unsigned int loc_port = 0;
            if (sscanf(line + 5, "%39s %u %39s %u", ip, &pub_port, lip, &loc_port) == 4 &&
                strcmp(ip, "-") != 0 && pub_port > 0 && pub_port <= 65535u) {
                dswan_fill_endpoint(out_host, ip, pub_port, lip, loc_port);
                host_ok = 1;
            }
        }
    }

    if (seen != 7u || !host_ok) return DSWAN_ERR_PARSE;
    if (peer_id < 1u || peer_id > 7u || relay_port > 65535u) return DSWAN_ERR_PARSE;

    dswan_copy(out_token, 64, token);
    *out_peer_id = (uint8_t)peer_id;
    *out_relay_port = (uint16_t)relay_port;
    return DSWAN_OK;
}

int dswan_sig_heartbeat_host(const char *server_url, const char *code, const char *token,
                             dswan_peer_info *out_peers, int max_peers, int *out_count)
{
    char url[2048];
    char resp[DSWAN_RESP_CAP];
    char line[256];
    const char *cursor;
    int http;
    int count = 0;

    if (server_url == NULL || code == NULL || token == NULL || out_count == NULL) return DSWAN_ERR_PARSE;
    if (max_peers > 0 && out_peers == NULL) return DSWAN_ERR_PARSE;

    if (snprintf(url, sizeof(url), "%s/heartbeat?code=%s&token=%s", server_url, code, token) >=
        (int)sizeof(url)) {
        return DSWAN_ERR_PARSE;
    }

    http = dswan_http_request("POST", url, resp, (int)sizeof(resp), DSWAN_HTTP_TIMEOUT_MS);
    if (http < 0) return DSWAN_ERR_NET;
    if (http != 200) return dswan_simple_status(http, resp);

    cursor = resp;
    while (dswan_next_line(&cursor, line, sizeof(line))) {
        unsigned int raw_id = 0;
        unsigned int pub_port = 0;
        unsigned int loc_port = 0;
        char ip[DSWAN_IP_CAP] = {0};
        char lip[DSWAN_IP_CAP] = {0};

        if (strcmp(line, "none") == 0) continue;
        if (sscanf(line, "peer %u %39s %u %39s %u", &raw_id, ip, &pub_port, lip, &loc_port) != 5) {
            continue;
        }
        if (raw_id > 7u || pub_port == 0 || pub_port > 65535u) continue;

        if (count < max_peers) {
            dswan_peer_info *info = &out_peers[count];
            memset(info, 0, sizeof(*info));
            info->peer_id = (uint8_t)raw_id;
            dswan_fill_endpoint(&info->ep, ip, pub_port, lip, loc_port);
        }
        count += 1;
    }

    *out_count = count;
    return DSWAN_OK;
}

int dswan_sig_heartbeat_guest(const char *server_url, const char *code, const char *token,
                              dswan_endpoint *out_host)
{
    char url[2048];
    char resp[DSWAN_RESP_CAP];
    char line[256];
    const char *cursor;
    int http;
    int host_ok = 0;

    if (server_url == NULL || code == NULL || token == NULL || out_host == NULL) return DSWAN_ERR_PARSE;

    if (snprintf(url, sizeof(url), "%s/heartbeat?code=%s&token=%s", server_url, code, token) >=
        (int)sizeof(url)) {
        return DSWAN_ERR_PARSE;
    }

    http = dswan_http_request("POST", url, resp, (int)sizeof(resp), DSWAN_HTTP_TIMEOUT_MS);
    if (http < 0) return DSWAN_ERR_NET;
    if (http != 200) return dswan_simple_status(http, resp);

    memset(out_host, 0, sizeof(*out_host));
    cursor = resp;
    while (dswan_next_line(&cursor, line, sizeof(line))) {
        if (strncmp(line, "host ", 5) == 0) {
            char ip[DSWAN_IP_CAP] = {0};
            char lip[DSWAN_IP_CAP] = {0};
            unsigned int pub_port = 0;
            unsigned int loc_port = 0;
            if (sscanf(line + 5, "%39s %u %39s %u", ip, &pub_port, lip, &loc_port) == 4 &&
                strcmp(ip, "-") != 0 && pub_port > 0 && pub_port <= 65535u) {
                dswan_fill_endpoint(out_host, ip, pub_port, lip, loc_port);
                host_ok = 1;
            }
        }
    }

    return host_ok ? DSWAN_OK : DSWAN_ERR_PARSE;
}

int dswan_sig_leave(const char *server_url, const char *code, const char *token)
{
    char url[2048];
    char resp[DSWAN_RESP_CAP];
    int http;

    if (server_url == NULL || code == NULL || token == NULL) return DSWAN_ERR_PARSE;
    if (snprintf(url, sizeof(url), "%s/leave?code=%s&token=%s", server_url, code, token) >=
        (int)sizeof(url)) {
        return DSWAN_ERR_PARSE;
    }

    http = dswan_http_request("POST", url, resp, (int)sizeof(resp), DSWAN_HTTP_TIMEOUT_MS);
    if (http < 0) return DSWAN_ERR_NET;
    if (http == 200) return DSWAN_OK;
    return dswan_simple_status(http, resp);
}
