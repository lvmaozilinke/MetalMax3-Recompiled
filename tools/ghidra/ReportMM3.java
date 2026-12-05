// Report MM3 core analysis results.
//@category MM3
import ghidra.app.script.GhidraScript;
import ghidra.program.model.address.Address;
import ghidra.program.model.address.AddressSpace;
import ghidra.program.model.listing.Function;
import ghidra.program.model.listing.FunctionIterator;
import ghidra.program.model.mem.MemoryBlock;
import java.io.File;
import java.io.PrintWriter;

public class ReportMM3 extends GhidraScript {
    @Override
    public void run() throws Exception {
        String[] args = getScriptArgs();
        String outPath = args.length > 0 ? args[0] : "report.txt";

        AddressSpace space = currentProgram.getAddressFactory().getDefaultAddressSpace();
        println("imageBase=0x" + Long.toHexString(currentProgram.getImageBase().getOffset()));

        for (MemoryBlock b : currentProgram.getMemory().getBlocks()) {
            println(String.format("block %-12s 0x%08X size=0x%X r=%s w=%s x=%s",
                b.getName(), b.getStart().getOffset(), b.getSize(),
                b.isRead(), b.isWrite(), b.isExecute()));
        }

        FunctionIterator it = currentProgram.getFunctionManager().getFunctions(true);
        int n = 0;
        try (PrintWriter pw = new PrintWriter(new File(outPath))) {
            pw.println("imageBase=0x" + Long.toHexString(currentProgram.getImageBase().getOffset()));
            pw.println("# address size name");
            while (it.hasNext() && n < 20000) {
                Function f = it.next();
                pw.println(String.format("%08X %6d %s",
                    f.getEntryPoint().getOffset(),
                    f.getBody().getNumAddresses(),
                    f.getName()));
                n++;
            }
        }
        println("FUNCTIONS=" + n);
        println("report -> " + outPath);
    }
}
