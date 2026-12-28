using LibRecomp;
using LibRecomp.ARM9;
using MetalMax3.NativeGame.Service;
using MetalMax3.Features.NpcDialog;
using MetalMax3.Ui;
using F = RecompiledFuncs.ARM9.Funcs;

namespace MetalMax3.Features.ChassisRestoration;

[UiModule]
internal sealed class ChassisRestorationModule : IUiModule
{
    private const string Title = "底盘改造店";
    private const string Refusal = "什么嘛，不改啊……\n真没意思。";
    private static readonly GameDialogs.Option[] Menu =
        [new(0, "固定穴的改造"), new(2, "穴进行还原"), new(1, "穴以外")];
    private static readonly GameDialogs.Option[] YesNo = [new(0, "是"), new(1, "否")];
    private static readonly GameDialogs.Option[] Continue = [new(0, "继续")];
    [ThreadStatic] private static bool s_skipNativeFarewell;

    public void Install(UiModuleContext context)
    {
        if ((!context.Settings.RmiWindowed && !context.Settings.RmiWindowedDebug) ||
            context.RomHash is not (RomVersions.ChineseMerged or RomVersions.ChineseBase)) return;

        var menu = F.Patches.FUN_02045898;
        F.Patches.FUN_02045898 = ctx =>
        {
            if (ctx.R14 != 0x02048369 || Recomp.IsUnwinding || Recomp.HasPendingResume)
            {
                menu(ctx);
                return;
            }

            s_skipNativeFarewell = false;
            int? result = ChooseModification(ctx, context.Debug);
            if (Recomp.IsUnwinding) return;
            if (result is int choice) ctx.R0 = unchecked((uint)choice);
            else menu(ctx);
        };

        var message = F.Patches.FUN_0203C0D8;
        F.Patches.FUN_0203C0D8 = ctx =>
        {
            if (s_skipNativeFarewell && ctx.R14 == 0x02048939 && ctx.R0 == 0x4D57C0DC &&
                !Recomp.IsUnwinding && !Recomp.HasPendingResume)
            {
                s_skipNativeFarewell = false;
                return;
            }
            message(ctx);
        };
    }

    private static int? ChooseModification(RecompContext ctx, bool debug)
    {
        bool opened = false;
        while (true)
        {
            int choice = -1;
            bool shown = !opened && NativeNpcChoices.TryChoose(ctx, Title, Menu, out choice, debug);
            if (!shown && !NativeDialogPresentation.TryChoose(ctx, Title, "那，想让这孩子变成什么样？", Menu, out choice))
                return opened ? -1 : null;
            if (Recomp.IsUnwinding || choice != 2) return choice;
            opened = true;
            // FUN_02048284 在此调用点用 r6 保存选中的战车记录。
            if (!Restore(ctx, ctx.R6, debug))
            {
                s_skipNativeFarewell = !Recomp.IsUnwinding;
                return -1;
            }
        }
    }

    private static bool Restore(RecompContext ctx, uint address, bool debug)
    {
        string name = NativeChassisRestoration.ReadName(address);
        if (!Ask(ctx, $"{name}的穴要还原到原本的面貌吗？", out bool confirmed)) return false;
        if (!confirmed) return Say(ctx, Refusal);

        var status = NativeChassisRestoration.Prepare(ctx, address, out var plan);
        if (Recomp.IsUnwinding) return false;
        if (debug) GameLogger.Info("CHASSIS", $"战车 {name} 还原试算 {status}，费用 {plan?.Price} G");
        if (status == NativeChassisRestoration.Status.CargoFull)
        {
            if (Say(ctx, "将这个穴还原的话，装备会从物品中多出来！"))
                Say(ctx, "卸下装备，减轻物品重量后再来吧！");
            return false;
        }
        if (plan is null)
            return Say(ctx, status == NativeChassisRestoration.Status.AlreadyOriginal
                ? "这辆战车的穴已经是原来的样子了。" : "这辆战车的原始穴无法确认。");

        if (!Ask(ctx, $"这样啊，将穴还原的话需要 {plan.Price:N0} G。\n其中有 {plan.ChangedHoles} 个穴需要调整。", out confirmed)) return false;
        if (!confirmed) return Say(ctx, Refusal);
        if (!plan.CanAfford) return Say(ctx, "钱不够哦！");
        if (!Ask(ctx, "以防万一，我还是要再好好提醒你一下，\n你确定要进行调整吗？", out confirmed)) return false;
        if (!confirmed) return Say(ctx, Refusal);
        if (!Say(ctx, "好了！交给我吧！\n我不会捣蛋的！")) return false;
        uint returnAddress = ctx.R14;
        if (!NativeSe.Play(ctx, returnAddress, NativeSe.Repair_Vehicle4)) return true;
        if (!NativeDialogPresentation.TryChoose(ctx, Title, "正在调整中~~", Continue, out _,
                autoAdvance: TimeSpan.FromSeconds(2)) || Recomp.IsUnwinding) return false;
        if (!plan.TryApply()) return Say(ctx, "战车状态或金钱变了，请重新确认。");
        if (debug) GameLogger.Info("CHASSIS", $"战车 {name} 已还原，扣费 {plan.Price} G，减重 {plan.WeightSaved} × 0.01 t");

        string weight = plan.WeightSaved switch
        {
            > 0 => $"重量减轻了 {plan.WeightSaved / 100m:0.00} t。",
            < 0 => $"重量增加了 {-plan.WeightSaved / 100m:0.00} t。",
            _ => "重量没有变化。",
        };
        if (!Say(ctx, weight) ||
            !Say(ctx, string.Join('\n', plan.Holes.Take(3))) ||
            !Say(ctx, string.Join('\n', plan.Holes.Skip(3))) ||
            !Say(ctx, "对了，要改造的时候装备会卸下哦！\n重新装备上就能立刻出发了！") ||
            !Say(ctx, $"好了，完成！\n这样一来，{name}变得更有魅力了！") ||
            !Ask(ctx, "那么……就这样结束了吗？\n还让我多调整下吧！", out confirmed)) return false;
        if (confirmed) return true;
        Say(ctx, "哦哦，那再见啊！");
        return false;
    }

    private static bool Ask(RecompContext ctx, string body, out bool yes)
    {
        bool shown = NativeDialogPresentation.TryChoose(ctx, Title, body, YesNo, out int choice);
        yes = choice == 0;
        return shown && !Recomp.IsUnwinding;
    }

    private static bool Say(RecompContext ctx, string body) =>
        NativeDialogPresentation.TryChoose(ctx, Title, body, Continue, out _) && !Recomp.IsUnwinding;
}
