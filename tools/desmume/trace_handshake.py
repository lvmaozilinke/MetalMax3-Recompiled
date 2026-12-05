"""Step-by-step handshake trace with verbose byte logging.

Purpose: find the exact point where melonDS resets the connection, so the
controller's opening sequence can be made reliable rather than guessed.
"""

from __future__ import annotations

import socket
import time


def frame(payload: str) -> bytes:
    body = payload.encode()
    return b"$" + body + b"#" + b"%02x" % (sum(body) & 0xFF)


def drain(s: socket.socket, label: str, wait: float = 1.0) -> bytes:
    got = bytearray()
    end = time.time() + wait
    s.settimeout(0.2)
    while time.time() < end:
        try:
            chunk = s.recv(4096)
            if not chunk:
                print(f"    {label}: peer closed")
                break
            got += chunk
        except socket.timeout:
            continue
        except ConnectionResetError:
            print(f"    {label}: RESET")
            break
    print(f"    {label}: {bytes(got)!r}")
    return bytes(got)


def run(port: int) -> None:
    print(f"=== port {port} ===")
    s = socket.create_connection(("127.0.0.1", port), timeout=5)
    print("    connected")
    drain(s, "after connect", 0.5)

    for payload in ("qSupported:multiprocess+;swbreak+;hwbreak+",
                    "qSupported:multiprocess+",
                    "?"):
        try:
            s.sendall(frame(payload))
            print(f"    sent {payload!r}")
        except Exception as exc:  # noqa: BLE001
            print(f"    SEND FAILED {payload!r}: {type(exc).__name__}: {exc}")
            break
        drain(s, f"reply to {payload!r}", 1.0)

    s.close()


if __name__ == "__main__":
    run(3333)
