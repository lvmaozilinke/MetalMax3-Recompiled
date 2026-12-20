import android.content.ClipData;
import android.content.ClipboardManager;
import android.content.Context;
import java.lang.reflect.Method;

/**
 * Test helper: set the Android system clipboard from an adb shell `app_process` invocation.
 * Used only to drive the "paste room code from clipboard and join" flow of the WAN window on a
 * headless emulator, where `cmd clipboard` is not implemented and there is no GUI clipboard sync.
 *
 * ActivityThread is a hidden API, so it is reached through reflection and the class is compiled
 * against the public SDK stubs only.
 *
 *   javac -source 8 -target 8 -cp android.jar -d out ClipSet.java
 *   d8 --lib android.jar --output out out/ClipSet.class
 *   adb push out/classes.dex /data/local/tmp/clipset.dex
 *   adb shell "CLASSPATH=/data/local/tmp/clipset.dex app_process /system/bin ClipSet ABC123"
 */
public class ClipSet {
    public static void main(String[] args) throws Exception {
        String text = args.length > 0 ? args[0] : "";
        android.os.Looper.prepareMainLooper();
        Class<?> atClass = Class.forName("android.app.ActivityThread");
        Method systemMain = atClass.getMethod("systemMain");
        Object thread = systemMain.invoke(null);
        Method getSystemContext = atClass.getMethod("getSystemContext");
        Context ctx = (Context) getSystemContext.invoke(thread);
        ClipboardManager cm = (ClipboardManager) ctx.getSystemService(Context.CLIPBOARD_SERVICE);
        cm.setPrimaryClip(ClipData.newPlainText("mm3", text));
        System.out.println("ClipSet: clipboard <- [" + text + "]");
        System.exit(0);
    }
}
