"""Try a wide set of opening packets, one fresh connection each.

melonDS ACKs then resets for some packets, so the goal is to find any packet that
produces a real reply frame (`$...#xx`) instead of a reset.
"""

from __future__ import annotations

import socket
import time


def frame(payload: str) -> bytes:
    body = payload.encode()
    return b"$" + body + b"#" + b"%02x" % (sum(body) & 0xFF)


def attempt(port: int, payload: str, wait: float = 1.5) -> str:
    try:
        s = socket.create_connection(("127.0.0.1", port), timeout=5)
    except Exception as exc:  # noqa: BLE001
        return f"connect failed: {type(exc).__name__}"
    try:
        s.settimeout(0.2)
        s.sendall(frame(payload))
        got = bytearray()
        end = time.time() + wait
        while time.time() < end:
            try:
                chunk = s.recv(4096)
                if not chunk:
                    got += b"<closed>"
                    break
                got += chunk
            except socket.timeout:
                continue
            except ConnectionResetError:
                got += b"<reset>"
                break
        return repr(bytes(got))
    finally:
        s.close()


CANDIDATES = [
    "qSupported",
    "qSupported:multiprocess+",
    "qSupported:xmlRegisters=arm",
    "?",
    "g",
    "p0",
    "H",
    "Hc0",
    "Hg0",
    "qAttached",
    "qC",
    "qfThreadInfo",
    "qsThreadInfo",
    "qTStatus",
    "qXfer:features:read:target.xml:0,ffb",
    "vMustReplyEmpty",
    "D",
    "k",
    "s",
]


def main() -> None:
    for payload in CANDIDATES:
        print(f"{payload!r:52} -> {attempt(3333, payload)}")


if __name__ == "__main__":
    main()
