"""Probe how melonDS' GDB stub expects the session to start.

melonDS does not emit a banner on accept, so the client must speak first. This script
tries several opening styles and reports which one the stub answers.
"""

from __future__ import annotations

import socket
import time


def probe(port: int, label: str, opener: bytes | None, timeout: float = 5.0) -> None:
    print(f"--- {label} (port {port}) ---")
    try:
        s = socket.create_connection(("127.0.0.1", port), timeout=timeout)
    except Exception as exc:  # noqa: BLE001
        print(f"    connect failed: {type(exc).__name__}: {exc}")
        return

    s.settimeout(timeout)
    try:
        if opener is not None:
            s.sendall(opener)
            print(f"    sent: {opener!r}")
        else:
            print("    sent: nothing (waiting for banner)")

        time.sleep(0.4)
        try:
            data = s.recv(4096)
        except socket.timeout:
            print("    recv: TIMEOUT (no bytes, connection stayed open)")
            data = b"<timeout>"
        print(f"    recv: {data!r}")
    except Exception as exc:  # noqa: BLE001
        print(f"    error: {type(exc).__name__}: {exc}")
    finally:
        s.close()


def main() -> None:
    # 1) wait for a banner
    probe(3333, "wait for banner", None)

    # 2) classic qSupported handshake
    body = b"qSupported:multiprocess+;swbreak+;hwbreak+"
    csum = b"%02x" % (sum(body) & 0xFF)
    probe(3333, "qSupported first", b"$" + body + b"#" + csum)

    # 3) bare stop-reason query
    body = b"?"
    probe(3333, "'?' first", b"$" + body + b"#" + b"%02x" % (sum(body) & 0xFF))

    # 4) same for ARM7
    body = b"qSupported:multiprocess+;swbreak+;hwbreak+"
    csum = b"%02x" % (sum(body) & 0xFF)
    probe(3334, "ARM7 qSupported first", b"$" + body + b"#" + csum)


if __name__ == "__main__":
    main()
