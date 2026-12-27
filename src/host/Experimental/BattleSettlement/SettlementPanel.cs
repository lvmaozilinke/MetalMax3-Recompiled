using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using MetalMax3.Ui;
using MetalMax3.NativeGame.Entity.Vehicle;
using NTRModern;

namespace MetalMax3.Experimental;

internal sealed class SettlementPanel(BattleSettlement.Summary summary) : IOverlayController
{
    private const int Width = 1024, Height = 768, Slot = 1;
    private OverlayRect last;

    public bool HandleButtons(GameDialogs.Session session, Buttons pressed, Buttons held)
    {
        if (!session.OverlayDirty && (pressed & (Buttons.A | Buttons.B)) != 0)
            session.Result = new(DialogCode.Selected);
        return true;
    }
    public bool ApplyResult(GameDialogs.Session session, int code, int optionId) => false;
    public void Close() => BitmapOverlay.Hide(Slot);
    public void Tick(GameDialogs.Session session)
    {
        if (last != OverlayViewport.MainScreen) session.OverlayDirty = true;
    }

    public void Paint(GameDialogs.Session session)
    {
        last = OverlayViewport.MainScreen;
        if (!last.IsValid) return;
        double scale = Math.Min((last.X1-last.X0)/(double)Width, (last.Y1-last.Y0)/(double)Height);
        uint w = (uint)(Width*scale), h = (uint)(Height*scale);
        uint x = (last.X0+last.X1-w)/2, y = (last.Y0+last.Y1-h)/2;
        BitmapOverlay.Show(Slot, $"settlement-{session.Id}", new(x,y,x+w,y+h), Width, Height, Draw);
    }

    private byte[] Draw()
    {
        using var bmp = new Bitmap(Width,Height,PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using var normal = new Font("Microsoft YaHei UI",26,FontStyle.Bold,GraphicsUnit.Pixel);
        using var small = new Font(normal.FontFamily,23,FontStyle.Regular,GraphicsUnit.Pixel);
        using var title = new Font(normal.FontFamily,37,FontStyle.Bold,GraphicsUnit.Pixel);
        using var amber = new SolidBrush(Color.FromArgb(255,210,110));
        using var mint = new SolidBrush(Color.FromArgb(122,242,187));
        using var pale = new SolidBrush(Color.FromArgb(197,215,223));
        using var row = new SolidBrush(Color.FromArgb(37,55,64));
        using var bar = new SolidBrush(Color.FromArgb(53,77,86));
        using var format = new StringFormat { LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap,
            Trimming = StringTrimming.EllipsisCharacter };
        void Text(string text,int x,int y,int w,Brush color,Font? font=null,bool right=false)
        {
            format.Alignment = right ? StringAlignment.Far : StringAlignment.Near;
            g.DrawString(text,font??normal,color,new RectangleF(x,y,w,52),format);
        }
        g.Clear(Color.Transparent);
        int rows = Math.Max(1, (summary.Drops.Count + 1) / 2);
        int growthHeight = summary.Growth.Count == 0 ? 0 : 50 + 52 * summary.Growth.Count;
        bool showTank = summary.TankBefore != null || summary.TankExpGain > 0;
        int fixedHeight = 98 + growthHeight + (showTank ? 56 : 0) + 12 + 51 + 6;
        int rowHeight = Math.Min(45, (Height - fixedHeight - 64) / rows);
        int footer = fixedHeight + rows * rowHeight;
        int panelHeight = footer + 60;
        g.TranslateTransform(0, (Height - panelHeight) / 2 - 12);
        g.FillRectangle(amber,14,12,996,panelHeight);
        using var surface = new SolidBrush(Color.FromArgb(250,18,33,41));
        g.FillRectangle(surface,18,16,988,panelHeight - 8);
        Text("战斗结算",42,29,255,amber,title);
        Text($"EXP  +{summary.Experience:N0}",295,30,335,Brushes.White,normal,true);
        Text($"+{summary.Gold:N0}  G",645,30,330,amber,normal,true);
        int top = 98;
        if (summary.Growth.Count != 0)
        {
            g.FillRectangle(bar,32,top,960,48);
            Text("队员",45,top-2,90,pale,small);
            Text("等级变化",183,top-2,164,pale,small);
            string[] labels = ["HP上限","腕力","体力","速度","战斗","驾驶","男子气概"];
            for(int i=0;i<labels.Length;i++) Text(labels[i],329+i*91,top-2,i==6?106:89,pale,small,true);
            top+=50;
            foreach (var growth in summary.Growth)
            {
                var a=growth.Before;
                var b=growth.After;
                if ((top-148)%104==0) g.FillRectangle(row,32,top,960,52);
                Text(growth.Name,43,top,135,Brushes.White,small);
                Text($"{a.Level}→{b.Level} (+{b.Level-a.Level})",183,top,164,amber,small);
                int[] delta = [b.MaxHp-a.MaxHp,b.BaseAttack-a.BaseAttack,b.BaseDefense-a.BaseDefense,
                    b.BaseSpeed-a.BaseSpeed,b.BattleLevel-a.BattleLevel,b.DrivingLevel-a.DrivingLevel,b.BaseManliness-a.BaseManliness];
                for(int i=0;i<delta.Length;i++)
                    Text(delta[i].ToString("+0;-0;—"),329+i*91,top,i==6?106:89,delta[i]>0?mint:delta[i]<0?amber:pale,normal,true);
                top+=52;
            }
        }
        if (showTank)
        {
            top+=4;
            g.FillRectangle(bar,32,top,960,52);
            Text($"生物战车 {summary.TankBefore?.Name}",43,top,255,Brushes.White,small);
            int gain = summary.FinalLevel - summary.InitialLevel;
            Text(gain > 0 ? $"Lv.{summary.InitialLevel}→{summary.FinalLevel} (+{gain})" : $"Lv.{summary.FinalLevel}",
                302,top,207,amber,small);
            if (summary.TankBefore is { } first && summary.TankAfter is { } lastTank)
            {
                Text($"防御 {lastTank.Defense-first.Defense:+0;-0;—}",515,top,128,mint,small);
                Text($"弹仓 {lastTank.Ammo-first.Ammo:+0;-0;—}",645,top,128,mint,small);
                if (lastTank.Chassis != first.Chassis)
                {
                    string model = VehicleEquipmentCatalog.GetName(lastTank.Chassis);
                    Text(string.IsNullOrWhiteSpace(model) || model.Contains('?') ? "底盘进化" : $"进化为{model}",
                        775,top,206,amber,small,true);
                }
            }
            else Text($"EXP  +{summary.TankExpGain:N0}",515,top,461,mint,small,true);
            top+=52;
        }
        top+=12;
        g.FillRectangle(bar,32,top,960,48);
        Text($"战利品   {summary.Drops.Count} 件",47,top-2,390,amber);
        top+=51;
        if (summary.Drops.Count==0) Text("本次没有掉落道具",47,top,880,pale,small);
        for(int i=0;i<summary.Drops.Count;i++)
        {
            int x=32+(i%2)*482, y=top+(i/2)*rowHeight;
            if(i%4<2) g.FillRectangle(row,x,y,478,rowHeight);
            Text($"{i+1:00}",x+12,y+(rowHeight-52)/2,50,pale,small);
            Text(summary.Drops[i],x+64,y+(rowHeight-52)/2,409,Brushes.White,small);
        }
        Text("A / B   继续",42,footer,932,amber,normal,true);
        g.Flush();
        var bits=bmp.LockBits(new Rectangle(0,0,Width,Height),ImageLockMode.ReadOnly,bmp.PixelFormat);
        try
        {
            byte[] rgba=new byte[Width*Height*4];
            Marshal.Copy(bits.Scan0,rgba,0,rgba.Length);
            for(int i=0;i<rgba.Length;i+=4) (rgba[i],rgba[i+2])=(rgba[i+2],rgba[i]);
            return rgba;
        }
        finally { bmp.UnlockBits(bits); }
    }
}
