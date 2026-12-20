/*
 * Local HTTP/1.1 fixture server for testing the Android dswan_http.c BSD-socket
 * client (compiled on the host via -DDSWAN_HTTP_USE_BSD).
 *
 * Usage: node http_fixture_server.cjs <port> [logfile] [bind_host]
 *   Listens on <bind_host>:<port> (default 127.0.0.1; pass 0.0.0.0 so an
 *   Android emulator can reach it via 10.0.2.2) and, when bind_host is a
 *   loopback address, [::1]:<port+1> (IPv6).
 *   Prints "READY <port>" / "READY6 <port2>" so the PowerShell runner can wait.
 *
 * Endpoints are raw-socket responses so the test can cover Content-Length,
 * chunked (with trailer + chunk extension), close-delimited, 1xx, HEAD,
 * drip-fed bytes, truncation, slow/timeout and malformed status lines.
 */
'use strict';

const net = require('net');
const fs = require('fs');

const port = parseInt(process.argv[2] || '18987', 10);
const logFile = process.argv[3] || '';
const HOST = process.argv[4] || '127.0.0.1';
const LOOPBACK_ONLY = (HOST === '127.0.0.1' || HOST === '::1' || HOST === 'localhost');

function logLine(obj) {
  const line = JSON.stringify(obj);
  if (logFile) {
    try { fs.appendFileSync(logFile, line + '\n'); } catch (_) { /* ignore */ }
  }
}

function statusText(code) {
  return ({
    200: 'OK', 204: 'No Content', 302: 'Found', 404: 'Not Found', 418: "I'm a teapot",
  })[code] || 'Status';
}

function fixed(code, body, opts) {
  opts = opts || {};
  const extra = opts.extra || '';
  return `HTTP/1.1 ${code} ${statusText(code)}\r\n` +
    `Content-Type: text/plain; charset=utf-8\r\n` +
    `Content-Length: ${Buffer.byteLength(body)}\r\n` +
    `${extra}\r\n${body}`;
}

function handle(sock, reqRaw) {
  const lines = reqRaw.split('\r\n');
  const parts = lines[0].split(' ');
  const method = parts[0] || '';
  const rawPath = parts[1] || '/';
  const pathOnly = rawPath.split('?')[0];

  logLine({ method, path: rawPath, peer: sock.remoteAddress });

  const respondNow = (s) => { try { sock.write(s); } catch (_) {} };
  const endLater = (ms) => {
    const t = setTimeout(() => { try { sock.end(); } catch (_) {} }, ms);
    t.unref();
  };

  switch (pathOnly) {
    case '/length':
      respondNow(fixed(200, 'hello world', { extra: 'Connection: close\r\n' }));
      sock.end();
      return;

    case '/empty':
      respondNow(fixed(200, '', { extra: 'Connection: close\r\n' }));
      sock.end();
      return;

    case '/chunked': {
      // body = "hello chunked world"; second chunk carries a chunk extension.
      const s = 'HTTP/1.1 200 OK\r\n' +
        'Content-Type: text/plain\r\n' +
        'Transfer-Encoding: chunked\r\n' +
        'Connection: close\r\n\r\n' +
        '6\r\nhello \r\n' +
        '8;ext=1\r\nchunked \r\n' +
        '5\r\nworld\r\n' +
        '0\r\nX-Trailer: yes\r\n\r\n';
      respondNow(s);
      sock.end();
      return;
    }

    case '/close': {
      // No Content-Length, no chunked: body ends when the server closes.
      respondNow('HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nConnection: close\r\n\r\n' +
        'close-delimited body');
      sock.end();
      return;
    }

    case '/http10':
      respondNow('HTTP/1.0 200 OK\r\nContent-Type: text/plain\r\n\r\nold school');
      sock.end();
      return;

    case '/204':
      respondNow('HTTP/1.1 204 No Content\r\nContent-Length: 0\r\nConnection: close\r\n\r\n');
      sock.end();
      return;

    case '/head': {
      // HEAD: advertise a large Content-Length but send no body and keep the
      // socket open for 3s. A correct client returns immediately for HEAD.
      respondNow('HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 12345\r\n' +
        'Connection: close\r\n\r\n');
      if (method === 'HEAD') { endLater(3000); return; }
      respondNow('body-should-not-be-read');
      sock.end();
      return;
    }

    case '/keepopen-length':
      // Complete Content-Length body, but the server does not close for 3s:
      // the client must finish as soon as Content-Length bytes arrive.
      respondNow(fixed(200, 'keepalive-length-body'));
      endLater(3000);
      return;

    case '/keepopen-chunked':
      // Complete chunked body (terminal 0 chunk), socket stays open 3s.
      respondNow('HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n' +
        '5\r\nkeep-\r\n' + '4\r\nopen\r\n' + '0\r\n\r\n');
      endLater(3000);
      return;

    case '/drip': {
      // Headers + "drip body!!" (11 bytes) delivered one byte at a time.
      respondNow('HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 11\r\nConnection: close\r\n\r\n');
      const body = Buffer.from('drip body!!');
      let i = 0;
      const t = setInterval(() => {
        if (i >= body.length) { clearInterval(t); sock.end(); return; }
        try { sock.write(Buffer.from([body[i++]])); } catch (_) { clearInterval(t); }
      }, 20);
      t.unref();
      return;
    }

    case '/slow': {
      // Never answer within the client's 500ms budget; respond at 4s.
      const t = setTimeout(() => {
        try { sock.write(fixed(200, 'late')); } catch (_) {}
        try { sock.end(); } catch (_) {}
      }, 4000);
      t.unref();
      return;
    }

    case '/garbage':
      respondNow('THIS IS NOT AN HTTP RESPONSE\r\n\r\n');
      sock.end();
      return;

    case '/truncated':
      // Content-Length promises 100 bytes; only 10 arrive before EOF.
      respondNow('HTTP/1.1 200 OK\r\nContent-Length: 100\r\nConnection: close\r\n\r\n0123456789');
      endLater(30);
      return;

    case '/big': {
      const body = 'A'.repeat(10000);
      respondNow(fixed(200, body, { extra: 'Connection: close\r\n' }));
      sock.end();
      return;
    }

    case '/chunk-bad':
      respondNow('HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\nZZZ\r\nhello\r\n0\r\n\r\n');
      sock.end();
      return;

    case '/echo-method': {
      const body = `method=${method} path=${rawPath}`;
      respondNow(fixed(200, body, { extra: 'Connection: close\r\n' }));
      sock.end();
      return;
    }

    case '/100': {
      respondNow('HTTP/1.1 100 Continue\r\n\r\n');
      respondNow(fixed(200, 'after continue', { extra: 'Connection: close\r\n' }));
      sock.end();
      return;
    }

    case '/418':
      respondNow(fixed(418, 'teapot', { extra: 'Connection: close\r\n' }));
      sock.end();
      return;

    case '/redirect':
      respondNow('HTTP/1.1 302 Found\r\nLocation: /length\r\nContent-Length: 0\r\nConnection: close\r\n\r\n');
      sock.end();
      return;

    default:
      respondNow(fixed(404, 'notfound', { extra: 'Connection: close\r\n' }));
      sock.end();
      return;
  }
}

function makeServer() {
  return net.createServer((sock) => {
    sock.on('error', () => {});
    let buf = '';
    sock.on('data', (chunk) => {
      buf += chunk.toString('latin1');
      const idx = buf.indexOf('\r\n\r\n');
      if (idx < 0) return;
      const reqRaw = buf.slice(0, idx);
      buf = '';
      try { handle(sock, reqRaw); } catch (e) {
        try { sock.end(); } catch (_) {}
      }
      sock.removeAllListeners('data');
    });
  });
}

const server4 = makeServer();
server4.on('error', (e) => { console.error('v4 listen error: ' + e.message); process.exit(1); });
server4.listen(port, HOST, () => {
  console.log('READY ' + port);
  if (process.env.DSWAN_FIXTURE_VERBOSE) logLine({ event: 'listening', host: HOST, port });
});

// Optional IPv6 listener on port+1 (loopback ::1). Failure is non-fatal.
// Skipped when bound to a non-loopback address (e.g. 0.0.0.0 for emulator runs).
if (LOOPBACK_ONLY) {
  try {
    const server6 = makeServer();
    server6.on('error', () => { console.log('READY6 none'); });
    server6.listen(port + 1, '::1', () => { console.log('READY6 ' + (port + 1)); });
  } catch (_) {
    console.log('READY6 none');
  }
} else {
  console.log('READY6 none');
}

process.on('SIGTERM', () => process.exit(0));
process.on('SIGINT', () => process.exit(0));
