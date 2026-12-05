"""Minimal handshake test: send '+' then read the stub's '+', then qSupported."""

import socket
import time

HOST, PORT = "127.0.0.1", 3333


def frame(payload: str) -> bytes:
    body = payload.encode()
    return b"$" + body + b"#" + b"%02x" % (sum(body) & 0xFF)


s = socket.create_connection((HOST, PORT), timeout=5)
s.settimeout(3)
print("connected")

s.sendall(b"+")
print("sent '+'")
try:
    ack = s.recv(1)
    print("stub replied:", ack)
except socket.timeout:
    print("stub replied: TIMEOUT")
    s.close()
    raise SystemExit(1)

s.sendall(frame("qSupported:multiprocess+;swbreak+;hwbreak+"))
print("sent qSupported")
time.sleep(0.4)
try:
    data = s.recv(4096)
    print("reply:", data)
except socket.timeout:
    print("reply: TIMEOUT")
except ConnectionResetError:
    print("reply: RESET")

s.close()
