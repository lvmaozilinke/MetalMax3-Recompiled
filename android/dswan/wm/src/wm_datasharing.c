/*
 * wm_datasharing.c -- 自适应提前量 DataSharing 引擎（WM_CHAN_DS）
 *
 * 思路参考 DS-Kart-Recompiled/runtime/wifi.c 的 dsh（64 步环形槽位），但完全解耦：
 * 不碰任何主机内存，收发全部通过 send_fn / wm_ds_on_rx 完成。
 *
 * Host (aid = 0)：
 *   收集 aid_bitmap & (ready_bitmap | 1) 所有玩家在步 t 的数据，凑齐即「封箱」（completo），
 *   然后把 Guest 尚未确认的步打包发给每个 Guest。
 * Guest (aid = 1..7)：
 *   每步把 Host 还没确认的本端步打包发给 Host (dst_peer_id = 0)，并接收已封箱的步。
 *
 * 报文格式（大端，WM_CHAN_DS 负载）：
 *   [0]      type: 6 = 子→父（Guest→Host），7 = 父→子（Host→Guest）
 *   [1..4]   sesion
 *   [5..8]   arg: 子→父 = 本端下一个要读的步；父→子 = Host 下一个还缺的本端步
 *   [9..12]  primero: 本帧第一个步号
 *   [13]     cuantos: 本帧打包的步数
 *   [14..]   步数据
 *            子→父：每步 data_len 字节（本端数据）
 *            父→子：每步 be16 cerrado_con + 按 bitmap 顺排的 aid_bitmap 数据
 */
#include "wm_datasharing.h"

#include <stdlib.h>
#include <string.h>

#define WM_DS_SLOTS        64  /* 环形槽位数 */
#define WM_DS_AIDS         16  /* aid_bitmap 位宽 */
#define WM_DS_HDR          14  /* 帧头长度 */
#define WM_DS_MAX_STEPS    12  /* 单帧最多打包步数 */
#define WM_DS_MAX_FRAME    1400
#define WM_DS_SELLO_AHEAD  16  /* 允许回追的最大步数 */
#define WM_DS_AJUSTE_CADA  120 /* 自适应提前量的评估周期 */
#define WM_DS_ATASCOS_MAX  4
#define WM_DS_ADELANTO_MAX 12
#define WM_DS_TYPE_CHILD   6
#define WM_DS_TYPE_PARENT  7

struct wm_datasharing {
    wm_ds_send_fn send_fn;
    void         *user;

    int      started;
    uint16_t aid;
    uint16_t aid_bitmap; /* 参与共享的 aid 集合（已含本端） */
    uint16_t data_len;
    uint16_t ready; /* 最近一次 ready_bitmap，on_rx 封箱时复用 */
    int      lookahead;
    uint32_t sesion;

    uint32_t leidos; /* 游戏下一个要读的步 */
    uint32_t hechos; /* 本端数据已经放进去的下一步 */
    uint32_t cierre; /* Host：下一个要封箱的步 */

    uint32_t guest_leidos[WM_DS_AIDS]; /* Host：各 Guest 下一个要读的步 */
    uint32_t guest_hecho[WM_DS_AIDS];  /* Host：已连续持有的各 Guest 数据的下一步 */
    uint8_t  guest_visto[WM_DS_AIDS];  /* Host：该 aid 是否发过话 */
    uint32_t host_tiene;               /* Guest：Host 还缺的本端下一步 */

    int stalls; /* 连续等不到数据的次数 */
    int buenos; /* 距上次自适应评估的顺利步数 */

    uint32_t paso[WM_DS_SLOTS];       /* 该槽位存的步号 + 1，0 = 空 */
    uint16_t recibido[WM_DS_SLOTS];   /* 已收到哪些 aid 的数据 */
    uint16_t cerrado_con[WM_DS_SLOTS];/* Host 封箱时确有数据的 aid 集合 */
    uint8_t  completo[WM_DS_SLOTS];
    uint8_t  datos[WM_DS_SLOTS][WM_DS_AIDS][WM_DS_MAX_BYTES];
};

static uint32_t g_ds_sesion;

/* ---------------- 小工具 ---------------- */

static void ds_put16(uint8_t *p, uint16_t v)
{
    p[0] = (uint8_t)(v >> 8);
    p[1] = (uint8_t)(v & 0xFFu);
}

static uint16_t ds_get16(const uint8_t *p)
{
    return (uint16_t)(((uint16_t)p[0] << 8) | (uint16_t)p[1]);
}

static void ds_put32(uint8_t *p, uint32_t v)
{
    p[0] = (uint8_t)(v >> 24);
    p[1] = (uint8_t)((v >> 16) & 0xFFu);
    p[2] = (uint8_t)((v >> 8) & 0xFFu);
    p[3] = (uint8_t)(v & 0xFFu);
}

static uint32_t ds_get32(const uint8_t *p)
{
    return ((uint32_t)p[0] << 24) | ((uint32_t)p[1] << 16) |
           ((uint32_t)p[2] << 8) | (uint32_t)p[3];
}

static int ds_count_bits(uint16_t m)
{
    int n = 0;

    while (m != 0) {
        n += (int)(m & 1u);
        m = (uint16_t)(m >> 1);
    }
    return n;
}

/* 取步 t 的环形槽位；若该槽位存的是别的步则重置。 */
static int ds_hueco(wm_datasharing *ds, uint32_t t)
{
    int k = (int)(t % (uint32_t)WM_DS_SLOTS);

    if (ds->paso[k] != t + 1u) {
        ds->paso[k] = t + 1u;
        ds->recibido[k] = 0u;
        ds->cerrado_con[k] = 0u;
        ds->completo[k] = 0;
    }
    return k;
}

/* 目前还有别人可能需要的最早一步。 */
static uint32_t ds_base(const wm_datasharing *ds)
{
    uint32_t b = ds->leidos;
    int      i;

    if (ds->aid == 0u) {
        for (i = 1; i < WM_DS_AIDS; i++) {
            if (ds->guest_visto[i] == 0) continue;
            if (!(ds->aid_bitmap & (uint16_t)(1u << i))) continue;
            if (ds->guest_leidos[i] < b) b = ds->guest_leidos[i];
        }
    }
    return b;
}

static int ds_en_ventana(const wm_datasharing *ds, uint32_t t)
{
    return t >= ds_base(ds) && t < ds->leidos + (uint32_t)WM_DS_SLOTS - 8u;
}

/* ---------------- 封箱与发送 ---------------- */

static void ds_envia_padre(wm_datasharing *ds, int aid, uint32_t primero);

/* Host：把已经凑齐所有期望玩家数据的步连续封箱，并发给各 Guest。 */
static void ds_cierra(wm_datasharing *ds)
{
    uint16_t esperados = (uint16_t)(ds->aid_bitmap & (uint16_t)(ds->ready | 1u));
    uint32_t desde = ds->cierre;
    int      i;

    for (;;) {
        uint32_t t = ds->cierre;
        int      k;

        if (!ds_en_ventana(ds, t)) break;
        k = ds_hueco(ds, t);
        if (ds->paso[k] != t + 1u) break;
        if ((ds->recibido[k] & esperados) != esperados) break;

        ds->completo[k] = 1;
        ds->cerrado_con[k] = (uint16_t)(ds->recibido[k] & ds->aid_bitmap);
        ds->cierre += 1u;
    }

    if (ds->cierre == desde) return;

    for (i = 1; i < WM_DS_AIDS; i++) {
        if (!(ds->aid_bitmap & (uint16_t)(1u << i))) continue;
        ds_envia_padre(ds, i, desde); /* 只补刚刚封箱的新步 */
    }
}

/* Host -> Guest：打包 [primero, cierre) 内最多 WM_DS_MAX_STEPS 个已封箱步。 */
static void ds_envia_padre(wm_datasharing *ds, int aid, uint32_t primero)
{
    uint8_t b[WM_DS_MAX_FRAME];
    int     est, tam, n, cuantos;

    if (ds->send_fn == NULL) return;
    if (ds->data_len == 0) return;
    if (aid <= 0 || aid >= WM_DS_AIDS) return;

    est = ds_count_bits(ds->aid_bitmap);
    tam = 2 + est * (int)ds->data_len;
    if (tam <= 0) return;
    if (WM_DS_HDR + tam > WM_DS_MAX_FRAME) return;

    if (ds->cierre > (uint32_t)WM_DS_SELLO_AHEAD &&
        primero < ds->cierre - (uint32_t)WM_DS_SELLO_AHEAD)
        primero = ds->cierre - (uint32_t)WM_DS_SELLO_AHEAD;

    n = WM_DS_HDR;
    cuantos = 0;
    while (cuantos < WM_DS_MAX_STEPS) {
        uint32_t t = primero + (uint32_t)cuantos;
        int      k, a;

        if (t >= ds->cierre) break;
        k = ds_hueco(ds, t);
        if (ds->paso[k] != t + 1u) break;
        if (ds->completo[k] == 0) break;
        if (n + tam > WM_DS_MAX_FRAME) break;

        ds_put16(b + n, ds->cerrado_con[k]);
        n += 2;
        for (a = 0; a < WM_DS_AIDS; a++) {
            if (!(ds->aid_bitmap & (uint16_t)(1u << a))) continue;
            if (ds->data_len > 0)
                memcpy(b + n, ds->datos[k][a], (size_t)ds->data_len);
            n += (int)ds->data_len;
        }
        cuantos += 1;
    }

    if (cuantos <= 0) return;

    b[0] = (uint8_t)WM_DS_TYPE_PARENT;
    ds_put32(b + 1, ds->sesion);
    ds_put32(b + 5, ds->guest_hecho[aid]);
    ds_put32(b + 9, primero);
    b[13] = (uint8_t)cuantos;

    (void)ds->send_fn(ds->user, (uint8_t)aid, b, (uint16_t)n);
}

/* Guest -> Host：打包 [host_tiene, hechos) 内最多 WM_DS_MAX_STEPS 个本端步。 */
static void ds_envia_hijo(wm_datasharing *ds)
{
    uint8_t  b[WM_DS_MAX_FRAME];
    uint32_t primero;
    int      n, cuantos;

    if (ds->send_fn == NULL) return;
    if (ds->data_len == 0) return;

    primero = ds->host_tiene;
    if (ds->hechos > (uint32_t)WM_DS_SELLO_AHEAD &&
        primero < ds->hechos - (uint32_t)WM_DS_SELLO_AHEAD)
        primero = ds->hechos - (uint32_t)WM_DS_SELLO_AHEAD;

    n = WM_DS_HDR;
    cuantos = 0;
    while (cuantos < WM_DS_MAX_STEPS) {
        uint32_t t = primero + (uint32_t)cuantos;
        int      k;

        if (t >= ds->hechos) break;
        k = ds_hueco(ds, t);
        if (ds->paso[k] != t + 1u) break;
        if (n + (int)ds->data_len > WM_DS_MAX_FRAME) break;

        memcpy(b + n, ds->datos[k][ds->aid], (size_t)ds->data_len);
        n += (int)ds->data_len;
        cuantos += 1;
    }

    if (cuantos <= 0) return;

    b[0] = (uint8_t)WM_DS_TYPE_CHILD;
    ds_put32(b + 1, ds->sesion);
    ds_put32(b + 5, ds->leidos);
    ds_put32(b + 9, primero);
    b[13] = (uint8_t)cuantos;

    (void)ds->send_fn(ds->user, 0u, b, (uint16_t)n);
}

/* ---------------- 生命周期 ---------------- */

wm_datasharing *wm_ds_create(wm_ds_send_fn send_fn, void *user)
{
    wm_datasharing *ds;

    if (send_fn == NULL) return NULL;
    ds = (wm_datasharing *)calloc(1, sizeof *ds);
    if (ds == NULL) return NULL;
    ds->send_fn = send_fn;
    ds->user = user;
    return ds;
}

void wm_ds_destroy(wm_datasharing *ds)
{
    if (ds == NULL) return;
    free(ds);
}

void wm_ds_start(wm_datasharing *ds, uint16_t aid, uint16_t aid_bitmap, uint16_t data_len, int lookahead)
{
    wm_ds_send_fn send_fn;
    void         *user;

    if (ds == NULL) return;

    send_fn = ds->send_fn;
    user = ds->user;
    memset(ds, 0, sizeof *ds);
    ds->send_fn = send_fn;
    ds->user = user;

    if (data_len == 0 || data_len > WM_DS_MAX_BYTES) return;
    if (aid >= WM_DS_AIDS) return;

    ds->started = 1;
    ds->aid = aid;
    ds->aid_bitmap = (uint16_t)(aid_bitmap | (uint16_t)(1u << aid));
    ds->data_len = data_len;
    ds->lookahead = (lookahead > 0) ? lookahead : 2;
    if (ds->lookahead > WM_DS_ADELANTO_MAX) ds->lookahead = WM_DS_ADELANTO_MAX;
    if (ds->lookahead < 1) ds->lookahead = 1;

    if (aid == 0u) {
        g_ds_sesion += 1u;
        if (g_ds_sesion == 0u) g_ds_sesion = 1u;
        ds->sesion = g_ds_sesion;
    } else {
        ds->sesion = 0u; /* 等 Host 的第一帧再认领 */
    }
}

int wm_ds_get_lookahead(const wm_datasharing *ds)
{
    if (ds == NULL) return 0;
    return ds->lookahead;
}

/* ---------------- 单步推进 ---------------- */

int wm_ds_step(wm_datasharing *ds, uint16_t ready_bitmap, const uint8_t *send_data,
               uint8_t *out_dataset, uint16_t *out_received_bitmap, uint16_t *out_seq, uint64_t now_ms)
{
    uint32_t t;
    int      k, i;

    (void)now_ms;

    if (ds == NULL || !ds->started) return 5;
    if (send_data == NULL) return 5;

    ds->ready = ready_bitmap;

    /* 1) 以 lookahead 步的提前量放入本端数据。 */
    if (ds->hechos <= ds->leidos + (uint32_t)ds->lookahead) {
        k = ds_hueco(ds, ds->hechos);
        memcpy(ds->datos[k][ds->aid], send_data, (size_t)ds->data_len);
        ds->recibido[k] = (uint16_t)(ds->recibido[k] | (uint16_t)(1u << ds->aid));
        ds->hechos += 1u;
    }

    /* 2) Host 封箱 + 补发；Guest 上报本端未确认步。 */
    if (ds->aid == 0u) {
        uint32_t desde = ds->cierre;

        ds_cierra(ds);
        for (i = 1; i < WM_DS_AIDS; i++) {
            if (!(ds->aid_bitmap & (uint16_t)(1u << i))) continue;
            if (ds->cierre <= ds->guest_leidos[i]) continue;
            if (ds->guest_leidos[i] >= desde) continue; /* 新步已由 ds_cierra 发过 */
            ds_envia_padre(ds, i, ds->guest_leidos[i]);
        }
    } else {
        ds_envia_hijo(ds);
    }

    /* 3) 当前步是否已就绪。 */
    t = ds->leidos;
    k = ds_hueco(ds, t);
    if (ds->paso[k] != t + 1u || ds->completo[k] == 0) {
        if (ds->leidos > 0u) ds->stalls += 1;
        return 5;
    }

    /* 4) 按 bitmap 顺排输出，缺数据的槽位补零。 */
    if (out_dataset != NULL) {
        int count = ds_count_bits(ds->aid_bitmap);
        int idx = 0;
        int a;

        memset(out_dataset, 0, (size_t)count * (size_t)ds->data_len);
        for (a = 0; a < WM_DS_AIDS; a++) {
            if (!(ds->aid_bitmap & (uint16_t)(1u << a))) continue;
            if (ds->cerrado_con[k] & (uint16_t)(1u << a))
                memcpy(out_dataset + (size_t)idx * (size_t)ds->data_len,
                       ds->datos[k][a], (size_t)ds->data_len);
            idx += 1;
        }
    }
    if (out_received_bitmap != NULL)
        *out_received_bitmap = (uint16_t)(ds->cerrado_con[k] & ds->aid_bitmap);
    if (out_seq != NULL) *out_seq = (uint16_t)(t & 0xFFFFu);

    ds->leidos += 1u;

    /* 5) 自适应提前量：每 120 步评估，等得太频繁就加大提前量。 */
    ds->buenos += 1;
    if (ds->buenos >= WM_DS_AJUSTE_CADA) {
        if (ds->stalls > WM_DS_ATASCOS_MAX && ds->lookahead < WM_DS_ADELANTO_MAX)
            ds->lookahead += 1;
        ds->buenos = 0;
        ds->stalls = 0;
    }

    return 0;
}

/* ---------------- 接收 ---------------- */

/* Guest -> Host 帧。 */
static void ds_de_hijo(wm_datasharing *ds, int aid, const uint8_t *b, uint16_t len)
{
    uint32_t ses, lee, primero;
    int      cuantos, j;

    if (aid <= 0 || aid >= WM_DS_AIDS) return;
    if (!(ds->aid_bitmap & (uint16_t)(1u << aid))) return;

    cuantos = (int)b[13];
    if (cuantos < 0 || cuantos > WM_DS_MAX_STEPS) return;
    if (WM_DS_HDR + cuantos * (int)ds->data_len > (int)len) return;

    ses = ds_get32(b + 1);
    lee = ds_get32(b + 5);
    primero = ds_get32(b + 9);

    if (ds->sesion != 0u && ses != 0u && ses != ds->sesion) return;

    ds->guest_visto[aid] = 1;
    if (lee > ds->guest_leidos[aid] && lee <= ds->cierre) ds->guest_leidos[aid] = lee;

    for (j = 0; j < cuantos; j++) {
        uint32_t t = primero + (uint32_t)j;
        int      k;

        if (!ds_en_ventana(ds, t)) continue;
        k = ds_hueco(ds, t);
        if (ds->completo[k] != 0) continue; /* 已经封箱的步不再改写 */

        memcpy(ds->datos[k][aid], b + WM_DS_HDR + j * (int)ds->data_len,
               (size_t)ds->data_len);
        ds->recibido[k] = (uint16_t)(ds->recibido[k] | (uint16_t)(1u << aid));
    }

    for (;;) { /* 已连续持有该 Guest 数据的步数 */
        uint32_t t2 = ds->guest_hecho[aid];
        int      k2 = (int)(t2 % (uint32_t)WM_DS_SLOTS);

        if (ds->paso[k2] != t2 + 1u) break;
        if ((ds->recibido[k2] & (uint16_t)(1u << aid)) == 0u) break;
        ds->guest_hecho[aid] += 1u;
    }

    ds_cierra(ds);
}

/* Host -> Guest 帧。 */
static void ds_de_padre(wm_datasharing *ds, const uint8_t *b, uint16_t len)
{
    uint32_t ses, tiene, primero;
    int      cuantos, est, tam, j;

    cuantos = (int)b[13];
    if (cuantos < 0 || cuantos > WM_DS_MAX_STEPS) return;

    est = ds_count_bits(ds->aid_bitmap);
    tam = 2 + est * (int)ds->data_len;
    if (tam <= 0) return;
    if (WM_DS_HDR + cuantos * tam > (int)len) return;

    ses = ds_get32(b + 1);
    tiene = ds_get32(b + 5);
    primero = ds_get32(b + 9);

    if (ds->sesion == 0u) {
        if (primero >= (uint32_t)WM_DS_SLOTS) return; /* 上一局的尾巴，本局还没开始 */
        ds->sesion = ses;
    }
    if (ses != ds->sesion) return;

    if (tiene > ds->host_tiene && tiene <= ds->hechos) ds->host_tiene = tiene;

    for (j = 0; j < cuantos; j++) {
        uint32_t       t = primero + (uint32_t)j;
        const uint8_t *c;
        int            k, a;

        if (t < ds->leidos) continue;
        if (!ds_en_ventana(ds, t)) continue;
        k = ds_hueco(ds, t);
        if (ds->completo[k] != 0) continue;

        c = b + WM_DS_HDR + j * tam;
        ds->cerrado_con[k] = ds_get16(c);
        c += 2;
        for (a = 0; a < WM_DS_AIDS; a++) {
            if (!(ds->aid_bitmap & (uint16_t)(1u << a))) continue;
            memcpy(ds->datos[k][a], c, (size_t)ds->data_len);
            c += (int)ds->data_len;
        }
        ds->recibido[k] = (uint16_t)(ds->cerrado_con[k] & ds->aid_bitmap);
        ds->completo[k] = 1;
    }
}

void wm_ds_on_rx(wm_datasharing *ds, uint8_t src_peer_id, const uint8_t *buf, uint16_t len)
{
    if (ds == NULL || buf == NULL) return;
    if (!ds->started) return;
    if (len < (uint16_t)WM_DS_HDR) return;

    if (buf[0] == (uint8_t)WM_DS_TYPE_CHILD) {
        if (ds->aid != 0u) return; /* 只有 Host 消费子帧 */
        ds_de_hijo(ds, (int)src_peer_id, buf, len);
        return;
    }

    if (buf[0] == (uint8_t)WM_DS_TYPE_PARENT) {
        if (ds->aid == 0u) return; /* 只有 Guest 消费父帧 */
        ds_de_padre(ds, buf, len);
    }
}
