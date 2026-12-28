using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using MetalMax3.Ui;
using MetalMax3.NativeGame.Entity.Vehicle;
using NTRModern;

namespace MetalMax3.Experimental;

/// <summary>战斗结算面板：复古游戏 UI 风格，纯 GDI+ 绘制 RGBA 位图交给 BitmapOverlay。</summary>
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

    // 配色（对应 battle_result_mm3_refined.html 最终生效样式）
    private static readonly Color MainFill = Color.FromArgb(0xDB, 52, 82, 52);
    private static readonly Color MainBorder = Color.FromArgb(0x82, 0x93, 0x6E);
    private static readonly Color MainInsetTop = Color.FromArgb(0x55, 0xB0, 0xBD, 0x88);
    private static readonly Color MainInsetBottom = Color.FromArgb(0x18, 0x2C, 0x19);
    private static readonly Color HeaderTop = Color.FromArgb(0x62, 0x6D, 0x3B);
    private static readonly Color HeaderBottom = Color.FromArgb(0x4B, 0x55, 0x2C);
    private static readonly Color HeaderBorder = Color.FromArgb(0x20, 0x28, 0x17);
    private static readonly Color HeaderInsetTop = Color.FromArgb(0x9A, 0xA4, 0x72);
    private static readonly Color HeaderInsetBottom = Color.FromArgb(0x34, 0x3D, 0x20);
    private static readonly Color Title = Color.FromArgb(0xE0, 0xE3, 0xCE);
    private static readonly Color RewardLabel = Color.FromArgb(0xE4, 0xE5, 0xCB);
    private static readonly Color RewardValue = Color.FromArgb(0xC4, 0xE7, 0x7B);
    private static readonly Color SectionGold = Color.FromArgb(0xF0, 0xC7, 0x6A);
    private static readonly Color SectionLine = Color.FromArgb(0x55, 0xA1, 0xB1, 0x8B);
    private static readonly Color ScrollBorder = Color.FromArgb(0x84, 0x97, 0x73);
    private static readonly Color ScrollBg = Color.FromArgb(0xE6, 18, 20, 17);
    private static readonly Color ThBg = Color.FromArgb(0x34, 0x3B, 0x2C);
    private static readonly Color ThText = Color.FromArgb(0xC9, 0xD2, 0xAD);
    private static readonly Color CellGreen = Color.FromArgb(0xA9, 0xDC, 0x55);
    private static readonly Color CellLine = Color.FromArgb(0xC9, 0x0B, 0x10, 0x0B);
    private static readonly Color LevelGold = Color.FromArgb(0xE8, 0xC4, 0x6B);
    private static readonly Color UpBadgeBg = Color.FromArgb(0x44, 0x71, 0x60, 0x2B);
    private static readonly Color Muted = Color.FromArgb(0x73, 0x7C, 0x65);
    private static readonly Color LootFrame = Color.FromArgb(0x84, 0x97, 0x73);
    private static readonly Color LootCell = Color.FromArgb(0xED, 0x19, 0x1C, 0x17);
    private static readonly Color LootText = Color.FromArgb(0xA4, 0xD9, 0x4A);
    private static readonly Color ButtonTop = Color.FromArgb(0x50, 0x6A, 0x4C);
    private static readonly Color ButtonBottom = Color.FromArgb(0x30, 0x48, 0x32);
    private static readonly Color ButtonBorder = Color.FromArgb(0xA3, 0xB3, 0xA1);
    private static readonly Color ButtonInsetTop = Color.FromArgb(0xB2, 0xC1, 0xA1);

    private static GraphicsPath RoundedRect(float x, float y, float w, float h, float r)
    {
        r = Math.Min(r, Math.Min(w, h) / 2);
        var p = new GraphicsPath();
        p.AddArc(x, y, 2 * r, 2 * r, 180, 90);
        p.AddArc(x + w - 2 * r, y, 2 * r, 2 * r, 270, 90);
        p.AddArc(x + w - 2 * r, y + h - 2 * r, 2 * r, 2 * r, 0, 90);
        p.AddArc(x, y + h - 2 * r, 2 * r, 2 * r, 90, 90);
        p.CloseFigure();
        return p;
    }

    private byte[] Draw()
    {
        using var bmp = new Bitmap(Width, Height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        // 字体（按 1024x768 画布放大，保证实际显示清晰）
        using var titleFont = new Font("Microsoft YaHei", 32, FontStyle.Bold, GraphicsUnit.Pixel);
        using var rewardLabelFont = new Font("Microsoft YaHei", 18, FontStyle.Regular, GraphicsUnit.Pixel);
        using var rewardValueFont = new Font("Consolas", 30, FontStyle.Bold, GraphicsUnit.Pixel);
        using var rewardUnitFont = new Font("Microsoft YaHei", 17, FontStyle.Regular, GraphicsUnit.Pixel);
        using var sectionFont = new Font("Microsoft YaHei", 22, FontStyle.Bold, GraphicsUnit.Pixel);
        using var thFont = new Font("Microsoft YaHei", 18, FontStyle.Bold, GraphicsUnit.Pixel);
        using var cellFont = new Font("Consolas", 23, FontStyle.Bold, GraphicsUnit.Pixel);
        using var nameFont = new Font("Microsoft YaHei", 19, FontStyle.Regular, GraphicsUnit.Pixel);
        using var levelFont = new Font("Microsoft YaHei", 19, FontStyle.Regular, GraphicsUnit.Pixel);
        using var upFont = new Font("Consolas", 15, FontStyle.Bold, GraphicsUnit.Pixel);
        using var lootFont = new Font("Microsoft YaHei", 20, FontStyle.Regular, GraphicsUnit.Pixel);
        using var lootQtyFont = new Font("Consolas", 20, FontStyle.Bold, GraphicsUnit.Pixel);
        using var buttonFont = new Font("Microsoft YaHei", 20, FontStyle.Regular, GraphicsUnit.Pixel);
        using var keyFont = new Font("Microsoft YaHei", 15, FontStyle.Bold, GraphicsUnit.Pixel);

        // 画笔
        using var titleBrush = new SolidBrush(Title);
        using var rewardLabelBrush = new SolidBrush(RewardLabel);
        using var rewardValueBrush = new SolidBrush(RewardValue);
        using var sectionBrush = new SolidBrush(SectionGold);
        using var thBrush = new SolidBrush(ThText);
        using var thBg = new SolidBrush(ThBg);
        using var cellBrush = new SolidBrush(CellGreen);
        using var nameBrush = new SolidBrush(Title);
        using var levelBrush = new SolidBrush(LevelGold);
        using var mutedBrush = new SolidBrush(Muted);
        using var upBrush = new SolidBrush(LevelGold);
        using var upBg = new SolidBrush(UpBadgeBg);
        using var lootBrush = new SolidBrush(LootText);
        using var buttonTextBrush = new SolidBrush(Title);
        using var mainFill = new SolidBrush(MainFill);
        using var scrollBg = new SolidBrush(ScrollBg);
        using var lootFrame = new SolidBrush(LootFrame);
        using var lootCell = new SolidBrush(LootCell);
        using var zebra = new SolidBrush(Color.FromArgb(0x04, 0xFF, 0xFF, 0xFF));
        using var mainBorderPen = new Pen(MainBorder, 2);
        using var headerBorderPen = new Pen(HeaderBorder, 2);
        using var scrollBorderPen = new Pen(ScrollBorder, 2);
        using var cellLinePen = new Pen(CellLine, 2);
        using var buttonBorderPen = new Pen(ButtonBorder, 2);
        using var keyPen = new Pen(Title, 2);
        using var shadowPen = new Pen(Color.FromArgb(0x40, 0x20, 0x37, 0x20), 2);
        using var textShadow = new SolidBrush(Color.FromArgb(0xCC, 0x22, 0x22, 0x22));
        using var cellShadow = new SolidBrush(Color.FromArgb(0xCC, 0x0A, 0x12, 0x08));

        // 文本排版：垂直居中、不换行、超长省略
        using var fmt = (StringFormat)StringFormat.GenericTypographic.Clone();
        fmt.LineAlignment = StringAlignment.Center;
        fmt.FormatFlags |= StringFormatFlags.NoWrap;
        fmt.Trimming = StringTrimming.EllipsisCharacter;
        void Text(string text, float x, float y, float w, float h, Brush color, Font font,
            StringAlignment align = StringAlignment.Near, Brush? shadow = null)
        {
            fmt.Alignment = align;
            if (shadow != null) g.DrawString(text, font, shadow, new RectangleF(x + 1, y + 2, w, h), fmt);
            g.DrawString(text, font, color, new RectangleF(x, y, w, h), fmt);
        }
        float Measure(string text, Font font) => g.MeasureString(text, font, 1000, StringFormat.GenericTypographic).Width;
        void Inset(GraphicsPath path, float x, float y, float w, float h, Color top, Color bottom, float topW = 2, float bottomW = 3)
        {
            var st = g.Save();
            g.SetClip(path);
            using var tp = new Pen(top, topW);
            using var bp = new Pen(bottom, bottomW);
            g.DrawLine(tp, x, y + topW / 2, x + w, y + topW / 2);
            g.DrawLine(bp, x, y + h - bottomW / 2, x + w, y + h - bottomW / 2);
            g.Restore(st);
        }

        // 透明底：不绘制全屏背景，游戏画面从面板四周透出
        g.Clear(Color.Transparent);

        // ── 布局测量（内容多时压缩行高，保证 4 队员 + 1 战车 + 12 掉落不溢出）──
        const int panelX = 52, panelW = 920, contentX = 70, contentW = 884;
        const int padTop = 14, padBottom = 14, headerH = 78, footerH = 56, sectionH = 42, thH = 40;
        const int idealRowH = 50, minRowH = 36, idealLootH = 46, minLootH = 34;
        // A multi-level jump may unlock several skills. Wrap between names so none disappear.
        string[] SkillLines(string[] names)
        {
            if (names.Length == 0) return ["—"];
            List<string> lines = [];
            string line = "";
            foreach (var name in names)
            {
                string candidate = line.Length == 0 ? name : line + "、" + name;
                if (line.Length > 0 && Measure(candidate, nameFont) > 296)
                {
                    lines.Add(line);
                    line = name;
                }
                else line = candidate;
            }
            lines.Add(line);
            return lines.ToArray();
        }
        var learned = summary.Subjobs.Select(job => SkillLines(job.Learned)).ToArray();
        int growthRows = summary.Growth.Count, jobs = summary.Subjobs.Count;
        int jobRows = learned.Sum(lines => lines.Length);
        bool showTank = summary.TankBefore != null || summary.TankExpGain > 0;
        int lootRows = Math.Max(1, (summary.Drops.Count + 1) / 2);
        int sections = (jobs > 0 ? 1 : 0) + (growthRows > 0 ? 1 : 0) + (showTank ? 1 : 0) + 1;
        int tableRows = jobRows + growthRows + (showTank ? 1 : 0);
        int fixedH = padTop + padBottom + headerH + footerH + sections * sectionH
                   + (jobs > 0 ? thH : 0) + (growthRows > 0 ? thH : 0) + (showTank ? thH : 0);
        int availRowsH = (Height - 8) - fixedH;
        int idealRowsH = tableRows * idealRowH + lootRows * idealLootH;
        double k = idealRowsH > availRowsH && idealRowsH > 0 ? (double)availRowsH / idealRowsH : 1.0;
        int rowH = Math.Max(minRowH, (int)Math.Round(idealRowH * k));
        int lootRowH = Math.Max(minLootH, (int)Math.Round(idealLootH * k));
        int panelH = fixedH + tableRows * rowH + lootRows * lootRowH;
        int panelY = (Height - panelH) / 2;

        if (panelH > Height - 8)
        {
            float scale = (Height - 8f) / panelH;
            g.TranslateTransform(Width * (1 - scale) / 2, 4);
            g.ScaleTransform(scale, scale);
        }
        else g.TranslateTransform(0, panelY);

        // ── 主面板：圆角半透明绿 + 内高光/暗边 + 2px 边框 + 投影 ──────────
        using (var panel = RoundedRect(panelX, 0, panelW, panelH, 12))
        {
            for (int s = 5; s >= 1; s--)
            {
                using var sh = RoundedRect(panelX - s * 0.5f, s * 1.6f, panelW + s, panelH + s, 12 + s);
                using var sb = new SolidBrush(Color.FromArgb(0x0C, 0x00, 0x00, 0x00));
                g.FillPath(sb, sh);
            }
            g.FillPath(mainFill, panel);
            Inset(panel, panelX, 0, panelW, panelH, MainInsetTop, MainInsetBottom, 2, 3);
            g.DrawPath(mainBorderPen, panel);
        }

        // ── Header：黄绿渐变标题条 ─────────────────────────────────────
        int hy = padTop;
        using (var header = RoundedRect(contentX, hy, contentW, headerH, 6))
        {
            using (var hg = new LinearGradientBrush(new PointF(contentX, hy), new PointF(contentX, hy + headerH), HeaderTop, HeaderBottom))
                g.FillPath(hg, header);
            Inset(header, contentX, hy, contentW, headerH, HeaderInsetTop, HeaderInsetBottom, 2, 2);
            g.DrawPath(headerBorderPen, header);
        }
        Text("战斗结算", contentX + 20, hy + 2, 300, headerH - 4, titleBrush, titleFont,
            StringAlignment.Near, textShadow);

        // 右侧奖励：EXP / 金钱（横排，等宽亮绿数字，金钱带 G 后缀）
        void Reward(string label, string value, bool gold, float right)
        {
            const float gap = 12;
            float vw = Measure(value, rewardValueFont) + (gold ? Measure(" G", rewardUnitFont) : 0);
            float lw = Measure(label, rewardLabelFont);
            float left = right - vw - gap - lw;
            Text(label, left, hy + 2, lw, headerH - 4, rewardLabelBrush, rewardLabelFont, StringAlignment.Near, textShadow);
            Text(value, left + lw + gap, hy + 2, Measure(value, rewardValueFont), headerH - 4, rewardValueBrush, rewardValueFont,
                StringAlignment.Near, textShadow);
            if (gold) Text(" G", left + lw + gap + Measure(value, rewardValueFont), hy + 2, Measure(" G", rewardUnitFont), headerH - 4,
                rewardValueBrush, rewardUnitFont, StringAlignment.Near, textShadow);
        }
        Reward("金钱", $"+{summary.Gold:N0}", true, contentX + contentW - 22);
        Reward("EXP", $"+{summary.Experience:N0}", false, contentX + contentW - 22 - 300);

        int y = hy + headerH;

        // 分区标题：金色文字 + 横线
        void Section(string title)
        {
            float tw = Measure(title, sectionFont);
            Text(title, contentX + 2, y + 4, tw + 4, sectionH - 8, sectionBrush, sectionFont,
                StringAlignment.Near, cellShadow);
            float lineX = contentX + 2 + tw + 16;
            if (lineX < contentX + contentW)
            {
                using var lg = new LinearGradientBrush(new PointF(lineX, 0), new PointF(contentX + contentW, 0),
                    SectionLine, Color.Transparent);
                g.FillRectangle(lg, lineX, y + sectionH / 2, contentX + contentW - lineX, 2);
            }
            y += sectionH;
        }
        void TableFrame(int rows, float[] widths, string[] heads)
        {
            using var frame = RoundedRect(contentX, y, contentW, thH + rows * rowH, 5);
            g.FillPath(scrollBg, frame);
            g.DrawPath(scrollBorderPen, frame);
            g.DrawLine(shadowPen, contentX + 2, y + thH + rows * rowH + 1, contentX + contentW - 2, y + thH + rows * rowH + 1);
            g.FillRectangle(thBg, contentX + 2, y + 2, contentW - 4, thH - 2);
            float cx = contentX;
            for (int i = 0; i < heads.Length; i++)
            {
                Text(heads[i], cx + (i == 0 ? 12 : 2), y, widths[i] - (i == 0 ? 12 : 4), thH, thBrush, thFont,
                    i == 0 ? StringAlignment.Near : StringAlignment.Center);
                cx += widths[i];
            }
            y += thH;
        }
        void Cell(string text, float x, float w, Brush color, Font font, bool first = false, Brush? shadow = null)
        {
            Text(text, x + (first ? 12 : 2), y, w - (first ? 12 : 4), rowH, color, font,
                first ? StringAlignment.Near : StringAlignment.Center, shadow);
        }
        void LevelCell(int before, int after, float x, float w)
        {
            string lv = $"{before} → {after}";
            string up = $"▲{after - before}";
            float lw = Measure(lv, levelFont), uw = Measure(up, upFont) + 10;
            float start = x + (w - lw - 8 - uw) / 2;
            Text(lv, start, y, lw, rowH, levelBrush, levelFont, StringAlignment.Near, cellShadow);
            using var badge = RoundedRect(start + lw + 8, y + (rowH - 22) / 2, uw, 22, 3);
            g.FillPath(upBg, badge);
            Text(up, start + lw + 8, y, uw, rowH, upBrush, upFont, StringAlignment.Center);
        }
        void EndRow(int index)
        {
            if (index % 2 == 0) g.FillRectangle(zebra, contentX + 2, y, contentW - 4, rowH);
            if (index < tableRows - 1) g.DrawLine(cellLinePen, contentX + 2, y + rowH, contentX + contentW - 2, y + rowH);
            y += rowH;
        }

        // ── 队员成长 ───────────────────────────────────────────────────
        if (growthRows > 0)
        {
            Section("队员成长");
            float[] widths = [140, 196, 92, 76, 76, 76, 76, 76, 76];
            TableFrame(growthRows, widths, ["队员", "等级变化", "HP上限", "腕力", "体力", "速度", "战斗", "驾驶", "男子气概"]);
            for (int r = 0; r < growthRows; r++)
            {
                var growth = summary.Growth[r];
                var a = growth.Before;
                var b = growth.After;
                int[] delta = [b.MaxHp - a.MaxHp, b.BaseAttack - a.BaseAttack, b.BaseDefense - a.BaseDefense,
                    b.BaseSpeed - a.BaseSpeed, b.BattleLevel - a.BattleLevel, b.DrivingLevel - a.DrivingLevel,
                    b.BaseManliness - a.BaseManliness];
                Cell(growth.Name, contentX, widths[0], nameBrush, nameFont, true);
                LevelCell(a.Level, b.Level, contentX + widths[0], widths[1]);
                float cx = contentX + widths[0] + widths[1];
                for (int i = 0; i < delta.Length; i++)
                {
                    Cell(delta[i].ToString("+0;-0;—"), cx, widths[2 + i],
                        delta[i] > 0 ? cellBrush : delta[i] < 0 ? levelBrush : mutedBrush, cellFont, false,
                        delta[i] > 0 ? cellShadow : null);
                    cx += widths[2 + i];
                }
                EndRow(r);
            }
        }

        if (jobs > 0)
        {
            Section("副职业成长");
            TableFrame(jobRows, [150, 110, 200, 115, 309], ["队员", "副职业", "等级变化", "获得经验", "习得技能"]);
            for (int r = 0; r < jobs; r++)
            {
                var job = summary.Subjobs[r];
                Cell(job.Name, contentX, 150, nameBrush, nameFont, true);
                Cell(job.Job, contentX + 150, 110, levelBrush, levelFont);
                if (job.After > job.Before) LevelCell(job.Before, job.After, contentX + 260, 200);
                else Cell($"Lv.{job.After}", contentX + 260, 200, nameBrush, levelFont);
                Cell($"+{job.Gain:N0}", contentX + 460, 115, cellBrush, cellFont);
                foreach (string skills in learned[r])
                {
                    Cell(skills, contentX + 575, 309, job.Learned.Length == 0 ? mutedBrush : cellBrush, nameFont);
                    EndRow(r);
                }
            }
        }

        // ── 生物战车成长 ───────────────────────────────────────────────
        if (showTank)
        {
            Section("生物战车成长");
            float[] widths = [220, 230, 144, 144, 146];
            TableFrame(1, widths, ["生物战车", "等级变化", "防御", "弹仓", "进化 / 经验"]);
            int gain = summary.FinalLevel - summary.InitialLevel;
            Cell(summary.TankBefore?.Name ?? "生物战车", contentX, widths[0], nameBrush, nameFont, true);
            if (gain > 0)
                LevelCell(summary.InitialLevel, summary.FinalLevel, contentX + widths[0], widths[1]);
            else Cell($"Lv.{summary.FinalLevel}", contentX + widths[0], widths[1], levelBrush, levelFont);
            string defense = "—", ammo = "—", extra = "";
            Brush defenseBrush = mutedBrush, ammoBrush = mutedBrush, extraBrush = mutedBrush;
            if (summary.TankBefore is { } first && summary.TankAfter is { } afterTank)
            {
                int dDef = afterTank.Defense - first.Defense, dAmmo = afterTank.Ammo - first.Ammo;
                defense = dDef.ToString("+0;-0;—"); defenseBrush = dDef > 0 ? cellBrush : dDef < 0 ? levelBrush : mutedBrush;
                ammo = dAmmo.ToString("+0;-0;—"); ammoBrush = dAmmo > 0 ? cellBrush : dAmmo < 0 ? levelBrush : mutedBrush;
                if (afterTank.Chassis != first.Chassis)
                {
                    string model = VehicleEquipmentCatalog.GetName(afterTank.Chassis);
                    extra = string.IsNullOrWhiteSpace(model) || model.Contains('?') ? "底盘进化" : $"进化为{model}";
                    extraBrush = levelBrush;
                }
                else { extra = $"EXP +{summary.TankExpGain:N0}"; extraBrush = cellBrush; }
            }
            else { extra = $"EXP +{summary.TankExpGain:N0}"; extraBrush = cellBrush; }
            float cx2 = contentX + widths[0] + widths[1];
            Cell(defense, cx2, widths[2], defenseBrush, cellFont, false, defenseBrush == cellBrush ? cellShadow : null);
            Cell(ammo, cx2 + widths[2], widths[3], ammoBrush, cellFont, false, ammoBrush == cellBrush ? cellShadow : null);
            Cell(extra, cx2 + widths[2] + widths[3], widths[4], extraBrush,
                extra.StartsWith("进化") || extra == "底盘进化" ? levelFont : cellFont);
            EndRow(growthRows);
        }

        // ── 战利品（双列深色格子，无图标）────────────────────────────────
        Section($"战利品　{summary.Drops.Count} 件");
        if (summary.Drops.Count == 0)
        {
            using var frame = RoundedRect(contentX, y, contentW, lootRowH, 5);
            g.FillPath(lootFrame, frame);
            using var inner = RoundedRect(contentX + 2, y + 2, contentW - 4, lootRowH - 4, 3);
            g.FillPath(lootCell, inner);
            Text("本次没有掉落道具", contentX + 14, y, contentW - 28, lootRowH, mutedBrush, lootFont);
            y += lootRowH;
        }
        else
        {
            using var frame = RoundedRect(contentX, y, contentW, lootRows * lootRowH, 5);
            g.FillPath(lootFrame, frame);
            const int gap = 2;
            int cellW = (contentW - gap * 3) / 2;
            for (int i = 0; i < summary.Drops.Count; i++)
            {
                int cx = contentX + gap + (i % 2) * (cellW + gap);
                int cy = y + gap + (i / 2) * lootRowH;
                int ch = lootRowH - gap * 2;
                using var cell = RoundedRect(cx, cy, cellW, ch, 2);
                g.FillPath(lootCell, cell);
                fmt.Alignment = StringAlignment.Near;
                g.DrawString(summary.Drops[i], lootFont, lootBrush, new RectangleF(cx + 14, cy, cellW - 90, ch), fmt);
                fmt.Alignment = StringAlignment.Far;
                g.DrawString("× 1", lootQtyFont, lootBrush, new RectangleF(cx + cellW - 80, cy, 66, ch), fmt);
            }
            y += lootRows * lootRowH;
        }

        // ── Footer：右对齐「A B 继续」按钮 ──────────────────────────────
        int fy = panelH - footerH;
        const int keyD = 24, btnH = 42, keyGap = 10;
        string btnLabel = "继续";
        float btnW = 16 + keyD + keyGap + keyD + 12 + Measure(btnLabel, buttonFont) + 16;
        int bx = contentX + contentW - (int)btnW, by = fy + (footerH - btnH) / 2;
        using (var btn = RoundedRect(bx, by, btnW, btnH, 7))
        {
            using var bg = new LinearGradientBrush(new PointF(bx, by), new PointF(bx, by + btnH), ButtonTop, ButtonBottom);
            g.FillPath(bg, btn);
            Inset(btn, bx, by, btnW, btnH, ButtonInsetTop, HeaderInsetBottom, 2, 2);
            g.DrawPath(buttonBorderPen, btn);
        }
        float kx = bx + 16, ky = by + (btnH - keyD) / 2;
        foreach (char key in new[] { 'A', 'B' })
        {
            g.DrawEllipse(keyPen, kx, ky, keyD, keyD);
            Text(key.ToString(), kx, ky, keyD, keyD, buttonTextBrush, keyFont, StringAlignment.Center);
            kx += keyD + keyGap;
        }
        Text(btnLabel, kx + 2, by, Measure(btnLabel, buttonFont) + 4, btnH, buttonTextBrush, buttonFont);

        g.Flush();
        var bits = bmp.LockBits(new Rectangle(0, 0, Width, Height), ImageLockMode.ReadOnly, bmp.PixelFormat);
        try
        {
            byte[] rgba = new byte[Width * Height * 4];
            Marshal.Copy(bits.Scan0, rgba, 0, rgba.Length);
            for (int i = 0; i < rgba.Length; i += 4) (rgba[i], rgba[i + 2]) = (rgba[i + 2], rgba[i]);
            return rgba;
        }
        finally { bmp.UnlockBits(bits); }
    }
}
