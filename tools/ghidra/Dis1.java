// Disassemble one function by entry address and print instructions.
//@category MM3
import ghidra.app.script.GhidraScript;
import ghidra.program.model.address.Address;
import ghidra.program.model.address.AddressSpace;
import ghidra.program.model.listing.*;

public class Dis1 extends GhidraScript {
    @Override
    public void run() throws Exception {
        String[] a = getScriptArgs();
        long start = Long.parseLong(a[0], 16);
        int count = a.length > 1 ? Integer.parseInt(a[1]) : 60;
        AddressSpace sp = currentProgram.getAddressFactory().getDefaultAddressSpace();
        Listing lst = currentProgram.getListing();
        Address addr = sp.getAddress(start);
        FunctionManager fm = currentProgram.getFunctionManager();
        Function f = fm.getFunctionContaining(addr);
        println(String.format("=== 0x%08X (%s) ===", start, f != null ? f.getName() : "?"));
        Instruction ins = lst.getInstructionAt(addr);
        if (ins == null) { println("  no instruction at address"); return; }
        for (int i = 0; i < count && ins != null; i++) {
            println(String.format("  0x%08X  %-8s %s",
                ins.getAddress().getOffset(), ins.getMnemonicString(), ins.toString()));
            ins = ins.getNext();
        }
    }
}
