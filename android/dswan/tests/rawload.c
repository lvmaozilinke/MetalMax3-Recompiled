/* rawload.c -- minimal blocking-socket load generator used ONLY to isolate
 * whether intermittent truncated Content-Length bodies under concurrency come
 * from the Android emulator's NAT / the Node fixture or from dswan_http.c.
 *
 * Usage: rawload <ip> <port> <nthreads> <iters> [path]
 * Each request: blocking connect, send GET, recv() until EOF (blocking), then
 * compare the body length after "\r\n\r\n" with the Content-Length header.
 */
#define _POSIX_C_SOURCE 200809L
#include <arpa/inet.h>
#include <netinet/in.h>
#include <pthread.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/socket.h>
#include <unistd.h>

static char g_ip[64];
static int g_port;
static int g_iters;
static char g_path[128];
static volatile int g_bad_body, g_bad_conn, g_bad_hdr, g_ok;

typedef struct { int tid; } targ;

static int send_all(int fd, const char *p, size_t n)
{
    while (n > 0) {
        ssize_t w = send(fd, p, n, 0);
        if (w <= 0) return -1;
        p += w; n -= (size_t)w;
    }
    return 0;
}

static void *worker(void *vp)
{
    targ *a = (targ *)vp;
    int it;
    char req[512];
    char buf[8192];
    for (it = 0; it < g_iters; ++it) {
        int fd = socket(AF_INET, SOCK_STREAM, 0);
        struct sockaddr_in sa;
        size_t total = 0;
        int eof = 0;
        if (fd < 0) { __sync_fetch_and_add(&g_bad_conn, 1); continue; }
        memset(&sa, 0, sizeof(sa));
        sa.sin_family = AF_INET;
        sa.sin_port = htons((unsigned short)g_port);
        inet_pton(AF_INET, g_ip, &sa.sin_addr);
        if (connect(fd, (struct sockaddr *)&sa, sizeof(sa)) != 0) {
            close(fd); __sync_fetch_and_add(&g_bad_conn, 1); continue;
        }
        snprintf(req, sizeof(req),
                 "GET %s HTTP/1.1\r\nHost: %s:%d\r\nUser-Agent: rawload\r\n"
                 "Accept: */*\r\nConnection: close\r\nContent-Length: 0\r\n\r\n",
                 g_path, g_ip, g_port);
        if (send_all(fd, req, strlen(req)) != 0) {
            close(fd); __sync_fetch_and_add(&g_bad_conn, 1); continue;
        }
        for (;;) {
            ssize_t r = recv(fd, buf + total, sizeof(buf) - total, 0);
            if (r > 0) { total += (size_t)r; if (total >= sizeof(buf)) { fprintf(stderr, "overflow\n"); break; } continue; }
            if (r == 0) { eof = 1; break; }
            if (r < 0) { fprintf(stderr, "tid=%d it=%d recv err\n", a->tid, it); __sync_fetch_and_add(&g_bad_conn, 1); break; }
        }
        close(fd);
        if (!eof) continue;
        {
            char *hdr_end = NULL;
            size_t i;
            for (i = 0; i + 3 < total; ++i) {
                if (buf[i] == '\r' && buf[i+1] == '\n' && buf[i+2] == '\r' && buf[i+3] == '\n') { hdr_end = buf + i + 4; break; }
            }
            if (hdr_end == NULL) { __sync_fetch_and_add(&g_bad_hdr, 1); continue; }
            {
                long cl = -1;
                const char *p = strstr(buf, "Content-Length: ");
                if (p != NULL) cl = strtol(p + 16, NULL, 10);
                {
                    long got = (long)((buf + total) - hdr_end);
                    if (cl >= 0 && got == cl) __sync_fetch_and_add(&g_ok, 1);
                    else {
                        __sync_fetch_and_add(&g_bad_body, 1);
                        fprintf(stderr, "tid=%d it=%d BAD total=%zu body_got=%ld content_length=%ld tail=\"%.20s\"\n",
                                a->tid, it, total, got, cl, hdr_end);
                    }
                }
            }
        }
    }
    return NULL;
}

int main(int argc, char **argv)
{
    int nthreads, i;
    pthread_t th[32];
    targ ta[32];
    if (argc < 5) { fprintf(stderr, "usage: rawload <ip> <port> <threads> <iters> [path]\n"); return 2; }
    snprintf(g_ip, sizeof(g_ip), "%s", argv[1]);
    g_port = atoi(argv[2]);
    nthreads = atoi(argv[3]);
    g_iters = atoi(argv[4]);
    snprintf(g_path, sizeof(g_path), "%s", argc > 5 ? argv[5] : "/length");
    if (nthreads > 32) nthreads = 32;
    setvbuf(stdout, NULL, _IONBF, 0);
    for (i = 0; i < nthreads; ++i) { ta[i].tid = i; pthread_create(&th[i], NULL, worker, &ta[i]); }
    for (i = 0; i < nthreads; ++i) pthread_join(th[i], NULL);
    printf("rawload path=%s threads=%d iters=%d total=%d ok=%d bad_body=%d bad_hdr=%d bad_conn=%d\n",
           g_path, nthreads, g_iters, nthreads * g_iters, g_ok, g_bad_body, g_bad_hdr, g_bad_conn);
    return (g_bad_body || g_bad_hdr || g_bad_conn) ? 1 : 0;
}
