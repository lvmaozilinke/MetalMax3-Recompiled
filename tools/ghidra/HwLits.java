// Collect every literal-pool constant in 0x04000000..0x0400FFFF (the I/O page)
// regardless of which instruction consumes it. NDS code loads register addresses
// via `ldr rX,=imm`, so scanning constant operands finds the real accessors.
//@category MM3
import ghidra.app.script.GhidraScript;
import ghidra.program.model.address.Address;
import ghidra.program.model.listing.*;
import ghidra.program.model.scalar.Scalar;
import java.io.*;
import java.util.*;

public class HwLits extends GhidraScript {
    @Override
    public void run() throws Exception {
        String out = getScriptArgs().length > 0 ? getScriptArgs()[0] : "hwlits.txt";
        Listing lst = currentProgram.getListing();
        FunctionManager fm = currentProgram.getFunctionManager();

        Map<Long, List<String>> hits = new TreeMap<>();
        InstructionIterator it = lst.getInstructions(true);
        while (it.hasNext()) {
            Instruction ins = it.next();
            for (int op = 0; op < ins.getNumOperands(); op++) {
                for (Object o : ins.getOpObjects(op)) {
                    long v = -1;
                    if (o instanceof Scalar) v = ((Scalar) o).getUnsignedValue();
                    if (v < 0) continue;
                    if (v >= 0x04000000L && v < 0x04010000L) {
                        Function f = fm.getFunctionContaining(ins.getAddress());
                        hits.computeIfAbsent(v, k -> new ArrayList<>())
                            .add(String.format("0x%08X %-16s %s",
                                ins.getAddress().getOffset(),
                                f != null ? f.getName() : "?",
                                ins.toString()));
                    }
                }
            }
        }

        try (PrintWriter pw = new PrintWriter(new File(out))) {
            pw.println("# NDS I/O literals 0x04000000..0x0400FFFF   distinct=" + hits.size());
            for (Map.Entry<Long,List<String>> e : hits.entrySet()) {
                pw.printf("%n== 0x%08X : %d refs ==%n", e.getKey(), e.getValue().size());
                for (String s : e.getValue()) pw.println("  " + s);
            }
        }
        println("hwlits -> " + out + " distinct=" + hits.size());
    }
}
