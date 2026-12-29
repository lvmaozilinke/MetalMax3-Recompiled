using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using MetalMax3.Ui;

namespace MetalMax3.Experimental;

internal static partial class SoldierTrial
{
    private static ManagerView? drawn;
    private static OverlayRect lastUpper, lastLower;

    // SDL thread only. The emulation thread publishes immutable snapshots.
    private static unsafe void DrawManager()
    {
        var page = Volatile.Read(ref view);
        var upper = OverlayViewport.MainScreen;
        var lower = OverlayViewport.ListTarget;
        if (page == null || page.Choice == -2 || !lower.IsValid)
        {
            if (drawn != null) UiBridge.mm3_ui_subjob(null, null, 0);
            drawn = null;
            return;
        }
        if (!upper.IsValid) upper = lower;
        if (ReferenceEquals(page, drawn) && upper == lastUpper && lower == lastLower) return;
        int* bounds = stackalloc int[] { (int)upper.X0, (int)upper.Y0, (int)(upper.X1-upper.X0), (int)(upper.Y1-upper.Y0),
            (int)lower.X0, (int)lower.Y0, (int)(lower.X1-lower.X0), (int)(lower.Y1-lower.Y0) };
        var options = new StringBuilder();
        if (page.Choice >= 0)
            for (int i = 0; i < Names.Length; i++)
            {
                string active = page.Choice == i ? " selected" : "";
                string cursor = page.Choice == i ? "▶" : "";
                options.Append($"<div class='option{active}'><div class='cursor'>{cursor}</div><div class='option-name'>{Names[i]}</div></div>");
            }
        var skills = new StringBuilder();
        for (int i = 0; i < page.Skills.Length; i++)
        {
            if (i % 2 == 0) skills.Append("<div class='pair'>");
            var skill = page.Skills[i];
            bool known = page.Level >= skill.Required;
            string state = known ? " known" : "";
            skills.Append($"<div class='skill{state}'><div class='name'>{WebUtility.HtmlEncode(skill.Name)}</div>");
            if (known && skill.Max > 0) skills.Append($"<div class='uses'>{skill.Left}/{skill.Max}</div>");
            skills.Append("</div>");
            if (i % 2 == 1 || i == page.Skills.Length - 1) skills.Append("</div>");
        }
        int lit = page.Level * 8 / 99;
        string stars = $"<span class='lit'>{new string('★',lit)}</span>{new string('★',8-lit)}";
        int percent = page.Level == 99 ? 100 : (int)((page.Exp-page.Start)*100L/(page.Next-page.Start));
        string[] values = [options.ToString(), $"副职　{Names[page.Job]}", stars, $"LV　{page.Level}",
            page.Exp.ToString(), page.Level == 99 ? "已满级" : (page.Next-page.Exp).ToString(), skills.ToString()];
        nint* strings = stackalloc nint[values.Length];
        int count = 0;
        try
        {
            for (; count < values.Length; count++) strings[count] = Marshal.StringToCoTaskMemUTF8(values[count]);
            UiBridge.mm3_ui_subjob(bounds, strings, percent);
            (drawn, lastUpper, lastLower) = (page, upper, lower);
        }
        finally { while (count > 0) Marshal.FreeCoTaskMem(strings[--count]); }
    }
}
