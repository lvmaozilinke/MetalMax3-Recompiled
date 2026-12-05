"""GDB Remote Serial Protocol client for melonDS' built-in stub.

Protocol facts verified against melonDS source (src/debug/GdbStub.cpp):

  * melonDS sends **no banner**. On accept it calls `WaitAckBlocking(&a, 1000)`
    and expects a single `'+'` byte within one second, then replies with its own
    `'+'`. A client that starts with `$qSupported...#xx` has its leading `$`
    swallowed as the handshake ack and every later byte shifts -> the stub logs a
    checksum error and drops the connection.
  * Therefore: connect -> send b'+' -> read b'+' -> then speak RSP.
  * `QStartNoAckMode` is supported; enabling it removes all `+`/`-` noise.
  * Register payload for `g` is 48 x 32-bit little-endian words.
"""

from __future__ import annotations

import socket
import time

ACK = b"+"
NACK = b"-"


class GdbError(RuntimeError):
    pass


class GdbClient:
    def __init__(self, host: str = "127.0.0.1", port: int = 3333, timeout: float = 10.0):
        self.host = host
        self.port = port
        self.timeout = timeout
        self.sock: socket.socket | None = None
        self._buf = b""
        self.no_ack = False

    # ------------------------------------------------------------ byte plumbing
    @staticmethod
    def _checksum(body: bytes) -> bytes:
        return b"%02x" % (sum(body) & 0xFF)

    def _send_frame(self, payload: str) -> None:
        assert self.sock is not None
        body = payload.encode("ascii")
        self.sock.sendall(b"$" + body + b"#" + self._checksum(body))

    def _recv_byte(self, deadline: float) -> bytes:
        assert self.sock is not None
        while not self._buf:
            remaining = deadline - time.time()
            if remaining <= 0:
                raise GdbError("timeout waiting for byte")
            self.sock.settimeout(max(remaining, 0.05))
            chunk = self.sock.recv(65536)
            if not chunk:
                raise GdbError("connection closed by stub")
            self._buf += chunk
        out, self._buf = self._buf[:1], self._buf[1:]
        return out

    def _read_frame(self, deadline: float | None = None) -> bytes:
        if deadline is None:
            deadline = time.time() + self.timeout
        while True:
            b = self._recv_byte(deadline)
            if b == b"$":
                break
            if b == NACK:
                raise GdbError("stub sent NACK")
        body = bytearray()
        while True:
            b = self._recv_byte(deadline)
            if b == b"#":
                break
            body += b
        got = b""
        while len(got) < 2:
            got += self._recv_byte(deadline)
        want = self._checksum(bytes(body))
        if got != want:
            if not self.no_ack:
                assert self.sock is not None
                self.sock.sendall(NACK)
            raise GdbError(f"checksum mismatch got={got!r} want={want!r} body={bytes(body)!r}")
        if not self.no_ack:
            assert self.sock is not None
            self.sock.sendall(ACK)
        return bytes(body)

    def command(self, payload: str, deadline: float | None = None) -> str:
        self._send_frame(payload)
        return self._read_frame(deadline).decode("ascii", "replace")

    # ------------------------------------------------------------ lifecycle
    def connect(self) -> str:
        self.sock = socket.create_connection((self.host, self.port), timeout=self.timeout)
        self.sock.settimeout(self.timeout)
        # Handshake the stub expects: client '+' first, then stub replies '+'.
        self.sock.sendall(ACK)
        deadline = time.time() + self.timeout
        got = self._recv_byte(deadline)
        if got != ACK:
            raise GdbError(f"handshake: expected '+', got {got!r}")

        supported = self.command("qSupported:multiprocess+;swbreak+;hwbreak+")
        if "QStartNoAckMode" in supported:
            if self.command("QStartNoAckMode") == "OK":
                self.no_ack = True
        return supported

    def close(self) -> None:
        if self.sock is not None:
            try:
                self._send_frame("D")
                if not self.no_ack:
                    self.sock.recv(64)
            except Exception:
                pass
            try:
                self.sock.close()
            finally:
                self.sock = None

    # ------------------------------------------------------------ registers
    def read_registers(self) -> dict[str, int]:
        raw = self.command("g")
        if raw.startswith("E") or not raw:
            raise GdbError(f"g failed: {raw!r}")
        vals = [int.from_bytes(bytes.fromhex(raw[i:i + 8]), "little")
                for i in range(0, len(raw) - 7, 8)]
        names = ["r0", "r1", "r2", "r3", "r4", "r5", "r6", "r7",
                 "r8", "r9", "r10", "r11", "r12", "sp", "lr", "pc", "cpsr"]
        out = {n: vals[i] for i, n in enumerate(names) if i < len(vals)}
        out["_all"] = vals
        return out

    def read_pc(self) -> int:
        regs = self.read_registers()
        return regs.get("pc", 0)

    # ------------------------------------------------------------ memory
    def read_memory(self, addr: int, length: int) -> bytes:
        out = bytearray()
        while length > 0:
            n = min(length, 0x200)
            raw = self.command(f"m{addr:x},{n:x}")
            if raw.startswith("E") or not raw:
                raise GdbError(f"m{addr:x},{n:x} failed: {raw!r}")
            out += bytes.fromhex(raw)
            addr += n
            length -= n
        return bytes(out)

    def read_u32(self, addr: int) -> int:
        return int.from_bytes(self.read_memory(addr, 4), "little")

    def write_memory(self, addr: int, data: bytes) -> str:
        return self.command(f"M{addr:x},{len(data):x}:{data.hex()}")

    # ------------------------------------------------------------ breakpoints
    # melonDS maps Z0 addr kind: kind is the ARM/Thumb flag width, 4 = 32-bit.
    def insert_breakpoint(self, addr: int, kind: int = 4) -> str:
        return self.command(f"Z0,{addr:x},{kind}")

    def remove_breakpoint(self, addr: int, kind: int = 4) -> str:
        return self.command(f"z0,{addr:x},{kind}")

    # ------------------------------------------------------------ control
    def continue_(self, deadline_s: float | None = None) -> str:
        """Continue and block until the target stops again."""
        self._send_frame("c")
        deadline = time.time() + (deadline_s if deadline_s is not None else self.timeout)
        return self._read_frame(deadline).decode("ascii", "replace")

    def step(self, deadline_s: float | None = None) -> str:
        self._send_frame("s")
        deadline = time.time() + (deadline_s if deadline_s is not None else self.timeout)
        return self._read_frame(deadline).decode("ascii", "replace")

    def interrupt(self) -> str:
        assert self.sock is not None
        self.sock.sendall(b"\x03")
        return self._read_frame().decode("ascii", "replace")
