"""Ghidra headless loader for raw NDS core images (ARM9 / ARM7).

The raw binary importer in Ghidra cannot set the load address by itself, so this
script is run FIRST (`-preScript`) to create a properly based block, and the image
bytes are then filled in from the file. Everything downstream (disassembly, auto
analysis) sees the correct virtual addresses.

Usage (from analyzeHeadless):
  -import <empty placeholder>  ...  is impractical, so instead we use the
  BinaryLoader with the base as the image base, which Ghidra supports via
  -loader BinaryLoader -loader-baseAddr <addr>

Hence this script only needs to fix up permissions and report what it sees.
"""

# Ghidra script. @category MM3
import os

from ghidra.program.model.address import AddressSet
from ghidra.program.model.symbol import SourceType

args = getScriptArgs()
base = int(args[0], 16) if args else 0
entry = int(args[1], 16) if len(args) > 1 else base

print("=== FixupBase ===")
print("args base=0x%08X entry=0x%08X" % (base, entry))
print("current image base = 0x%08X" % currentProgram.getImageBase().getOffset())

mem = currentProgram.getMemory()
space = currentProgram.getAddressFactory().getDefaultAddressSpace()

blocks = list(mem.getBlocks())
print("blocks: %d" % len(blocks))
for blk in blocks:
    print("  %-16s start=0x%08X size=0x%X r=%s w=%s x=%s"
          % (blk.getName(), blk.getStart().getOffset(), blk.getSize(),
             blk.isRead(), blk.isWrite(), blk.isExecute()))
    if blk.getName() in (".data", ".text", "ram", "image", ".bss") or True:
        try:
            blk.setPermissions(True, True, True)
            blk.setExecute(True)
        except Exception as exc:
            print("    setPermissions failed: %s" % exc)

entry_addr = space.getAddress(entry)
try:
    createLabel(entry_addr, "entry", True, SourceType.IMPORTED)
    print("labeled entry at 0x%08X" % entry)
except Exception as exc:
    print("label entry failed: %s" % exc)

try:
    disassemble(entry_addr)
    print("disassembled at entry")
except Exception as exc:
    print("disassemble failed: %s" % exc)
