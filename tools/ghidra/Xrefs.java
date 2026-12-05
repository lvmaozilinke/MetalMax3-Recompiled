// Incoming references to an address.
//@category MM3
import ghidra.app.script.GhidraScript;
import ghidra.program.model.address.*;
import ghidra.program.model.listing.*;
import ghidra.program.model.symbol.*;

public class Xrefs extends GhidraScript {
    @Override
    public void run() throws Exception {
        long a = Long.parseLong(getScriptArgs()[0], 16);
        AddressSpace sp = currentProgram.getAddressFactory().getDefaultAddressSpace();
        Address addr = sp.getAddress(a);
        ReferenceManager rm = currentProgram.getReferenceManager();
        FunctionManager fm = currentProgram.getFunctionManager();
        ReferenceIterator it = rm.getReferencesTo(addr);
        int n = 0;
        println(String.format("=== xrefs to 0x%08X ===", a));
        while (it.hasNext()) {
            Reference r = it.next();
            Address from = r.getFromAddress();
            Function f = fm.getFunctionContaining(from);
            println(String.format("  0x%08X %-8s %-18s from %s",
                from.getOffset(), r.getReferenceType().toString(),
                f != null ? f.getName() : "?", r.toString()));
            n++;
        }
        println("total=" + n);
    }
}
