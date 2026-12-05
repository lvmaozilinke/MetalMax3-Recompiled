"""Query the Ghidra MM3 databases from the command line.

Wraps analyzeHeadless with small Java scripts so the workflow from the task
description (ndstool -> Ghidra -> registers -> cross-check with the emulator) stays
repeatable.

Subcommands:
  dis    <entry_hex> [count]   disassemble from an address
  xrefs  <addr_hex>            incoming references to an address
  funcs  [pattern]             list functions (optional name substring)
  regs   <hex>                 report I/O literals around a register
"""

from __future__ import annotations

import subprocess
import sys

GHIDRA = r"C:\ghidra122\support\analyzeHeadless.bat"
PROJ = r"C:\Games\MM3\work\ghidra_mm3\proj"
SCRIPTS = r"C:\Games\MM3\work\ghidra_mm3\ghidra_scripts"

SCRIPTS_JAVA = {
    "dis": "Dis1.java",
    "xrefs": "Xrefs.java",
    "funcs": "Funcs.java",
}


def run(project: str, script: str, args: list[str]) -> str:
    cmd = [GHIDRA, PROJ, project, "-process", "arm9.bin" if project == "MM3_ARM9" else "arm7.bin",
           "-noanalysis", "-scriptPath", SCRIPTS, "-postScript", script, *args]
    out = subprocess.run(cmd, capture_output=True, text=True, timeout=900)
    text = out.stdout + out.stderr
    lines = []
    for line in text.splitlines():
        if "GhidraScript>" in line:
            payload = line.split("GhidraScript>", 1)[1].strip()
            if payload:
                lines.append(payload)
        elif "ERROR" in line and "GhidraScript" not in line:
            lines.append(line.strip())
    return "\n".join(lines)


def main() -> int:
    if len(sys.argv) < 2:
        print(__doc__)
        return 2
    sub = sys.argv[1]
    if sub == "dis":
        addr = sys.argv[2]
        count = sys.argv[3] if len(sys.argv) > 3 else "60"
        print(run("MM3_ARM9", "Dis1.java", [addr, count]))
    elif sub == "xrefs":
        addr = sys.argv[2]
        print(run("MM3_ARM9", "Xrefs.java", [addr]))
    elif sub == "funcs":
        pat = sys.argv[2] if len(sys.argv) > 2 else ""
        print(run("MM3_ARM9", "Funcs.java", [pat]))
    else:
        print(f"unknown subcommand: {sub}")
        return 2
    return 0


if __name__ == "__main__":
    sys.exit(main())
