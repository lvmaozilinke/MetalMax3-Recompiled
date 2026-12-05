"""Controller: owns one GDB session end-to-end for melonDS.

melonDS stub semantics verified against src/debug/{GdbStub,GdbCmds}.cpp:

  * The stub keeps ONE ConnFd. The acceptor stops while a session is open, and if
    the peer vanishes mid-session the listener must be restarted by the emulator.
  * Handshake: client sends '+' first; the stub replies '+' (WaitAckBlocking).
  * `c` returns StubState::Continue and the CPU resumes. A stop reply ($S.. /$T..)
    only arrives after the target actually halts again (breakpoint / 0x03 / step).
  * Because the target is running when we attach, sampling state requires sending
    0x03 (interrupt) and reading the resulting stop frame.
"""

from __future__ import annotations

import time
from dataclasses import dataclass, field

from gdb_client import GdbClient, GdbError


@dataclass
class Hit:
    seq: int
    pc: int
    lr: int
    sp: int
    cpsr: int
    regs: list[int]
    elapsed: float


@dataclass
class WatchResult:
    target: int
    hits: list[Hit] = field(default_factory=list)
    stopped_reason: str = "max-hits"
    total_seconds: float = 0.0

    @property
    def count(self) -> int:
        return len(self.hits)


def attach(port: int = 3333, attempts: int = 3, delay: float = 1.5,
           timeout: float = 6.0) -> GdbClient:
    last: Exception | None = None
    for _ in range(attempts):
        client = GdbClient(port=port, timeout=timeout)
        try:
            client.connect()
            return client
        except (GdbError, OSError) as exc:
            last = exc
            try:
                client.close()
            except Exception:  # noqa: BLE001
                pass
            time.sleep(delay)
    raise GdbError(f"attach to {port} failed after {attempts} attempts: {last}")


class Session:
    def __init__(self, port: int = 3333, timeout: float = 6.0):
        self.port = port
        self.timeout = timeout
        self.client: GdbClient | None = None

    def __enter__(self) -> GdbClient:
        self.client = attach(self.port, timeout=self.timeout)
        return self.client

    def __exit__(self, *exc_info) -> None:
        if self.client is not None:
            try:
                self.client.close()
            except Exception:  # noqa: BLE001
                pass
            self.client = None


def halt_and_sample(client: GdbClient) -> Hit:
    """Stop the running target and read its registers."""
    client.interrupt()
    regs = client.read_registers()
    return Hit(seq=0, pc=regs["pc"], lr=regs["lr"], sp=regs["sp"],
               cpsr=regs["cpsr"], regs=regs["_all"], elapsed=0.0)


def resume_for(client: GdbClient, seconds: float) -> None:
    """Let the emulator run for `seconds`, then halt it again.

    `c` does not reply until the target stops, so the run window is enforced by
    interrupting from a helper thread.
    """
    import threading

    done = threading.Event()

    def interrupter() -> None:
        time.sleep(seconds)
        try:
            client.interrupt()
        except Exception:  # noqa: BLE001
            pass
        finally:
            done.set()

    t = threading.Thread(target=interrupter, daemon=True)
    t.start()
    try:
        client.continue_(deadline_s=seconds + 5.0)
    except Exception:  # noqa: BLE001 - interrupt may abort the wait
        pass
    done.wait(timeout=2.0)


def watch(client: GdbClient, target: int, max_hits: int = 8,
          run_seconds: float = 20.0, kind: int = 4) -> WatchResult:
    """Set a breakpoint and sample registers on every hit."""
    result = WatchResult(target=target)
    if client.insert_breakpoint(target, kind) != "OK":
        result.stopped_reason = "breakpoint-rejected"
        return result

    t0 = time.time()
    try:
        # Resume so the target can reach the breakpoint.
        client.continue_(deadline_s=min(run_seconds, 10.0))
        while result.count < max_hits and (time.time() - t0) < run_seconds:
            regs = client.read_registers()
            result.hits.append(Hit(
                seq=result.count + 1,
                pc=regs["pc"], lr=regs["lr"], sp=regs["sp"], cpsr=regs["cpsr"],
                regs=regs["_all"], elapsed=time.time() - t0,
            ))
            if result.count >= max_hits:
                break
            remaining = run_seconds - (time.time() - t0)
            if remaining <= 0:
                result.stopped_reason = "timeout"
                break
            # continue to the next hit
            client.continue_(deadline_s=min(remaining, 8.0))
    except Exception as exc:  # noqa: BLE001
        result.stopped_reason = f"{type(exc).__name__}"
    finally:
        try:
            client.remove_breakpoint(target, kind)
        except Exception:  # noqa: BLE001
            pass
        result.total_seconds = time.time() - t0
    return result
