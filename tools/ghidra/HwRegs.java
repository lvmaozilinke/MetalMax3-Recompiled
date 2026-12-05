// Find all references to NDS hardware registers in the 0x04000000 page.
//@category MM3
import ghidra.app.script.GhidraScript;
import ghidra.program.model.address.Address;
import ghidra.program.model.address.AddressSpace;
import ghidra.program.model.listing.*;
import ghidra.program.model.scalar.Scalar;
import java.io.*;
import java.util.*;

public class HwRegs extends GhidraScript {
    @Override
    public void run() throws Exception {
        String out = getScriptArgs().length > 0 ? getScriptArgs()[0] : "hwregs.txt";
        AddressSpace sp = currentProgram.getAddressFactory().getDefaultAddressSpace();
        Listing lst = currentProgram.getListing();

        // name the well-known IRQ / display registers we care about
        Map<Long,String> names = new TreeMap<>();
        long[][] regs = {
            {0x04000004L}, {0x04000006L}, {0x04000050L}, {0x04000054L},
            {0x04000180L}, {0x04000184L},
            {0x04000208L}, {0x04000210L}, {0x04000214L},
            {0x04000304L}
        };
        String[] rn = {"DISPSTAT","VCOUNT","BLDCNT","BLDY","IPCSYNC","IPCFIFOCNT",
                       "IME","IE","IF","POWCNT1"};
        for (int i = 0; i < regs.length; i++) names.put(regs[i][0], rn[i]);

        Map<Long, Integer> counts = new TreeMap<>();
        Map<Long, List<String>> sites = new TreeMap<>();

        InstructionIterator it = lst.getInstructions(true);
        FunctionManager fm = currentProgram.getFunctionManager();
        while (it.hasNext()) {
            Instruction ins = it.next();
            for (int op = 0; op < ins.getNumOperands(); op++) {
                Object[] objs = ins.getOpObjects(op);
                for (Object o : objs) {
                    long v = -1;
                    if (o instanceof Scalar) v = ((Scalar) o).getUnsignedValue();
                    else if (o instanceof Address) v = ((Address) o).getOffset();
                    if (v < 0) continue;
                    if (v >= 0x04000000L && v < 0x04001000L) {
                        counts.merge(v, 1, Integer::sum);
                        Function f = fm.getFunctionContaining(ins.getAddress());
                        sites.computeIfAbsent(v, k -> new ArrayList<>())
                             .add(String.format("0x%08X %s (%s)",
                                 ins.getAddress().getOffset(),
                                 (f != null ? f.getName() : "?"),
                                 ins.toString()));
                    }
                }
            }
        }

        try (PrintWriter pw = new PrintWriter(new File(out))) {
            pw.println("# NDS hardware register references (0x04000000..0x04000FFF)");
            pw.println("# addr count name");
            for (Map.Entry<Long,Integer> e : counts.entrySet()) {
                String nm = names.getOrDefault(e.getKey(), "");
                pw.printf("%08X %5d %s%n", e.getKey(), e.getValue(), nm);
            }
            pw.println();
            pw.println("# detail for registers of interest");
            for (long r : names.keySet()) {
                List<String> s = sites.get(r);
                if (s == null) { pw.printf("%n== 0x%08X %s : NO REFERENCES ==%n", r, names.get(r)); continue; }
                pw.printf("%n== 0x%08X %s : %d refs ==%n", r, names.get(r), s.size());
                for (String line : s) pw.println("  " + line);
            }
        }
        println("hwregs -> " + out + "  distinct=" + counts.size());
    }
}
