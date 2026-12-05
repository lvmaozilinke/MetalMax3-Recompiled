"""One-shot experiment runner: launch melonDS, attach once, run one script, close.

Important: melonDS' stub accepts exactly one connection and does not return to
accept() while that session lives. A naive "is the port open?" probe consumes the
single accept and breaks the real attach. Therefore this runner only inspects the
TCP LISTEN state (never connects) before handing control to the experiment.
"""

from __future__ import annotations

import importlib
import subprocess
import sys
import time

MELONDS = r"C:\Games\MM3\melonDS.exe"
WORKDIR = r"C:\Games\MM3"
DEFAULT_ROM = r"C:\Users\WETALWAX\Documents\重装机兵3优化\重装机兵3(汉化)联机对战修复版.nds"


def listening(port: int) -> bool:
    """Check LISTEN state without opening a data connection."""
    try:
        out = subprocess.run(
            ["powershell", "-NoProfile", "-Command",
             f"(Get-NetTCPConnection -State Listen -LocalPort {port} "
             f"-ErrorAction SilentlyContinue | Measure-Object).Count"],
            capture_output=True, text=True, timeout=20,
        ).stdout.strip()
        return out.isdigit() and int(out) > 0
    except Exception:  # noqa: BLE001
        return False


def kill_running() -> None:
    subprocess.run(["taskkill", "/F", "/IM", "melonDS.exe"],
                   capture_output=True, text=True)


def main() -> int:
    if len(sys.argv) < 2:
        print("usage: python run_experiment.py <module> [rom]")
        return 2
    module_name = sys.argv[1]
    rom = sys.argv[2] if len(sys.argv) > 2 else DEFAULT_ROM

    kill_running()
    time.sleep(2.0)

    print("[runner] launching melonDS")
    proc = subprocess.Popen([MELONDS, rom], cwd=WORKDIR,
                            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    try:
        print("[runner] waiting for boot + GDB listeners (no probe connections)")
        end = time.time() + 60.0
        ready = False
        while time.time() < end:
            if listening(3333) and listening(3334):
                ready = True
                break
            time.sleep(1.5)
        if not ready:
            print("[runner] GDB listeners never appeared")
            return 1

        print("[runner] listeners up; letting the title settle")
        time.sleep(6.0)

        print(f"[runner] running {module_name}.main()")
        mod = importlib.import_module(module_name)
        rc = mod.main() if hasattr(mod, "main") else 0
        print(f"[runner] {module_name} returned {rc}")
        return rc
    finally:
        print("[runner] terminating melonDS")
        try:
            proc.terminate()
            proc.wait(timeout=8)
        except Exception:  # noqa: BLE001
            kill_running()
        time.sleep(1.0)


if __name__ == "__main__":
    sys.exit(main())
