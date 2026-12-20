#ifndef DSWAN_HTTP_H
#define DSWAN_HTTP_H

/*
 * 最小 HTTP 客户端：Windows 走 WinHTTP，其他平台走 curl(1)。
 * 返回 HTTP 状态码（200/404/409...），网络失败返回 -1。
 * resp_buf 始终以 '\0' 结尾（resp_cap > 0 时）。
 */
int dswan_http_request(const char *method, const char *url, char *resp_buf, int resp_cap, int timeout_ms);

/*
 * 可选的外部 HTTP 钩子（仅 BSD socket 分支：Android / DSWAN_HTTP_USE_BSD 可用）。
 * 签名与 dswan_http_request 相同。注册后，https:// 请求会同步交给钩子处理
 * （Android 托管层用系统网络栈实现）；传 NULL 取消钩子，回到内置客户端
 * （只支持 http://）。钩子可能在 transport 信令线程或主线程被调用，实现必须
 * 线程安全；回调内不得调用 dswan_http_set_request_hook。
 */
typedef int (*dswan_http_request_fn)(const char *method, const char *url, char *resp_buf, int resp_cap,
                                     int timeout_ms);

#if defined(__ANDROID__) || defined(DSWAN_HTTP_USE_BSD)
void dswan_http_set_request_hook(dswan_http_request_fn hook);
#endif

#endif /* DSWAN_HTTP_H */
