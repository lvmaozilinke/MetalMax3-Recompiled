"""Wait for the melonDS GDB stub to accept a session, retrying with backoff.

The stub holds a single ConnFd. While a previous connection is still being torn
down it does not call accept(), so a new TCP connection sits in the backlog and
never gets the handshake reply. Retrying with a short backoff is the reliable way
to attach.
"""

from __future__ import annotations

import time

from gdb_client import GdbClient, GdbError


def attach(port: int, attempts: int = 15, delay: float = 1.0) -> GdbClient:
    last: Exception | None = None
    for i in range(attempts):
        client = GdbClient(port=port, timeout=4.0)
        try:
            client.connect()
            print(f"  attached to port {port} on attempt {i + 1}")
            return client
        except (GdbError, OSError) as exc:
            last = exc
            try:
                client.close()
            except Exception:  # noqa: BLE001
                pass
            time.sleep(delay)
    raise GdbError(f"could not attach to port {port} after {attempts} attempts: {last}")
