"""Ghidra import script for MM3 ARM9/ARM7.

Loaded by analyzeHeadless -postScript. Language and base address are taken from the
command line so one script serves both cores:

    -processor ARM:LE:32:v5t   base 0x02000000  (ARM9)
    -processor ARM:LE:32:v4t   base 0x02380000  (ARM7)

Actions:
  * create a memory block covering the whole image at its load address
  * disassemble from the entry point and from offset 0
  * run auto-analysis (function identification, references, constants)
  * write a compact report of what was found
"""

# Ghidra script (Jython). @category MM3
import os
import struct

from ghidra.program.model.address import AddressSet
from ghidra.program.model.symbol import SourceType

args = getScriptArgs()
if len(args) < 3:
    printerr("usage: ImportImage.py <image_path> <base_hex> <entry_hex>")
    exit()

image_path = args[0]
base = int(args[1], 16)
entry = int(args[2], 16)

data = open(image_path, 'rb').read()
print("image=%s size=%d base=0x%08X entry=0x%08X" % (image_path, len(data), base, entry))

# --- memory block ---------------------------------------------------------
mem = currentProgram.getMemory()
space = currentProgram.getAddressFactory().getDefaultAddressSpace()
start = space.getAddress(base)
end = space.getAddress(base + len(data) - 1)

# The headless loader may already have created a block; drop ours if duplicate.
try:
    blk = mem.createInitializedBlock("image", start, len(data), (byte) 0,
                                     monitor, False)
except Exception as exc:
    print("createInitializedBlock failed (%s); reusing existing block" % exc)
    blk = mem.getBlock(start)

blk.setPermissions(True, True, True)
blk.setRead(True)
blk.setWrite(False)
blk.setExecute(True)

# Write bytes.
mem.setBytes(start, data)
print("wrote %d bytes into block %s" % (len(data), blk.getName()))

# --- entry symbol + disassembly ------------------------------------------
entry_addr = space.getAddress(entry)
createLabel(entry_addr, "entry", True, SourceType.IMPORTED)

for addr in (space.getAddress(base), entry_addr):
    try:
        disassemble(addr)
    except Exception as exc:
        print("disassemble(0x%08X) failed: %s" % (addr.getOffset(), exc))

print("analysis starting...")
analyzeAll(currentProgram)
print("analysis done")

# --- report ---------------------------------------------------------------
fm = currentProgram.getFunctionManager()
funcs = list(fm.getFunctions(True))
print("FUNCTIONS=%d" % len(funcs))

refs = currentProgram.getReferenceManager().getReferenceCount()
print("REFERENCES=%d" % refs)

# Report the first N functions with their addresses/sizes for sanity checking.
out_path = os.path.join(os.path.dirname(image_path),
                        "ghidra_report_%08X.txt" % base)
with open(out_path, 'w') as fh:
    fh.write("image=%s size=%d base=0x%08X entry=0x%08X\n"
             % (image_path, len(data), base, entry))
    fh.write("functions=%d references=%d\n" % (len(funcs), refs))
    fh.write("\n# address size name\n")
    for fn in funcs[:4000]:
        body = fn.getBody()
        fh.write("%08X %6d %s\n" % (fn.getEntryPoint().getOffset(),
                                    body.getNumAddresses(), fn.getName()))
print("report written to %s" % out_path)
