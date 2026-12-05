// List functions, optional name-substring filter.
//@category MM3
import ghidra.app.script.GhidraScript;
import ghidra.program.model.listing.*;
import java.util.*;

public class Funcs extends GhidraScript {
    @Override
    public void run() throws Exception {
        String pat = getScriptArgs().length > 0 ? getScriptArgs()[0] : "";
        FunctionIterator it = currentProgram.getFunctionManager().getFunctions(true);
        int n = 0;
        List<String> keep = new ArrayList<>();
        while (it.hasNext()) {
            Function f = it.next();
            if (pat.isEmpty() || f.getName().toLowerCase().contains(pat.toLowerCase())) {
                keep.add(String.format("0x%08X %6d %s",
                    f.getEntryPoint().getOffset(), f.getBody().getNumAddresses(), f.getName()));
                n++;
            }
        }
        for (String s : keep) println(s);
        println("matched=" + n);
    }
}
