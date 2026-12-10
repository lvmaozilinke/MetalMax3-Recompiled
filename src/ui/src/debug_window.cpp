#include "debug_window.hpp"

#include "app.hpp"
#include "button.hpp"
#include "pane.hpp"
#include "select_button.hpp"
#include "ui.hpp"
#include "ui_i18n.hpp"

#include <cstdio>
#include <format>

namespace ui {

DebugWindow::DebugWindow() {
    add_tab(i18n::pick("调试工具", "除錯工具", "Debug Tools", "デバッグツール"),
            [this](Rml::Element* content) { build_tab(content); });
}

void DebugWindow::build_tab(Rml::Element* content) {
    auto& left = add_child<Pane>(content, Pane::Type::Controlled);
    auto& right = add_child<Pane>(content, Pane::Type::Uncontrolled);
    mLeftPane = &left;

    auto set_help = [&right](const Rml::String& text) {
        clear_children(right.root());
        auto* div = append(right.root(), "pane-description");
        if (div) div->SetInnerRML(text);
    };

    auto add_stat = [&](const Rml::String& key, std::function<Rml::String()> getVal, Rml::String help) {
        auto& row = left.add_select_button({
            .key = key,
            .getValue = std::move(getVal),
            .submit = false,
        });
        row.listen(Rml::EventId::Focus, [set_help, help](Rml::Event&) { set_help(help); });
        row.listen(Rml::EventId::Mouseover, [set_help, help](Rml::Event&) { set_help(help); });
        return &row;
    };

    add_stat(i18n::pick("运行状态 / 帧率", "運行狀態 / 幀率", "FPS / Emulation", "FPS / 動作速度"),
        [] {
            const auto& t = app().telemetry;
            if (!t.game_running) return Rml::String(i18n::pick("未启动", "未啟動", "Idle", "停止中"));
            return Rml::String(std::format("{:.1f} FPS ({:.1f}%){}",
                t.fps, t.cpu_speed_pct, t.paused ? " [PAUSED]" : ""));
        },
        i18n::pick("显示实时渲染帧率、ARM9 时钟推进倍率及暂停状态。",
                   "顯示即時渲染幀率、ARM9 時脈推進倍率與暫停狀態。",
                   "Live Vulkan presentation FPS, ARM9 guest speed %, and pause state.",
                   "リアルタイムFPS、ARM9動作速度倍率、一時停止状態を表示します。"));

    add_stat("ARM9 / ARM7 PC",
        [] {
            const auto& t = app().telemetry;
            return Rml::String(std::format("{:08X} / {:08X}", t.arm9_pc, t.arm7_pc));
        },
        i18n::pick("当前 ARM9 与 ARM7 处理器程序计数器。",
                   "目前 ARM9 與 ARM7 處理器程式計數器。",
                   "Current ARM9 and ARM7 instruction pointers.",
                   "現在のARM9/ARM7プログラムカウンタ。"));

    add_stat("DISPCNT A / B",
        [] {
            const auto& t = app().telemetry;
            return Rml::String(std::format("{:08X} / {:08X}", t.disp_a, t.disp_b));
        },
        i18n::pick("上下屏幕 2D 引擎显示控制寄存器 (Engine A & B)。",
                   "上下螢幕 2D 引擎顯示控制暫存器 (Engine A & B)。",
                   "Display Control registers for Engine A (top/3D) and Engine B (sub).",
                   "上下画面2Dエンジン表示制御レジスタ (Engine A & B)。"));

    add_stat("MASTER_BRIGHT / BLD",
        [] {
            const auto& t = app().telemetry;
            return Rml::String(std::format("MB {:04X}/{:04X}  BLD {:04X}/{:04X}",
                t.bright_a, t.bright_b, t.bld_cnt_a, t.bld_cnt_b));
        },
        i18n::pick("主亮度遮罩 (MASTER_BRIGHT) 与色彩混合 (BLDCNT) 寄存器状态。",
                   "主亮度遮罩 (MASTER_BRIGHT) 與色彩混合 (BLDCNT) 暫存器狀態。",
                   "Master Brightness and Alpha/Fade Blend Control registers.",
                   "マスターブライトネスおよびブレンド制御レジスタ。"));

    add_stat("3D Engine",
        [] {
            const auto& t = app().telemetry;
            return Rml::String(std::format("3DCNT={:08X}  Polys={}", t.disp3d_cnt, t.polygon_count));
        },
        i18n::pick("DISP3DCNT 3D 控制寄存器及当前提交多边形数量。",
                   "DISP3DCNT 3D 控制暫存器及目前提交多邊形數量。",
                   "DISP3DCNT flags and active polygon count per frame.",
                   "DISP3DCNTフラグおよび現在のポリゴン数。"));

    add_stat("VRAM / Pal / OAM",
        [] {
            const auto& t = app().telemetry;
            return Rml::String(std::format("{} / {} / {}", t.vram_nz, t.pal_nz, t.oam_nz));
        },
        i18n::pick("非零字节计数：VRAM、调色板 RAM、OAM 精灵表。",
                   "非零位元組計數：VRAM、調色盤 RAM、OAM 精靈表。",
                   "Non-zero byte counters across VRAM, Palette RAM, and OAM.",
                   "VRAM / パレットRAM / OAMの非ゼロバイト数。"));

    left.add_section(i18n::pick("调试操作", "除錯操作", "Actions", "操作"));

    auto add_btn = [&](const Rml::String& text, Mm3Action act, Rml::String help) {
        auto& btn = left.add_button(text);
        btn.on_pressed([act] {
            play_sound(kSoundClick);
            app().emit(act);
        });
        btn.listen(Rml::EventId::Focus, [set_help, help](Rml::Event&) { set_help(help); });
        btn.listen(Rml::EventId::Mouseover, [set_help, help](Rml::Event&) { set_help(help); });
    };

    add_btn(i18n::pick("暂停 / 继续执行", "暫停 / 繼續執行", "Pause / Resume", "一時停止 / 再開"),
        MM3_ACT_PAUSE_GAME,
        i18n::pick("冻结或恢复 ARM9/ARM7 模拟步进。",
                   "凍結或恢復 ARM9/ARM7 模擬步進。",
                   "Toggle CPU execution pause for inspecting registers.",
                   "CPU実行の一時停止/再開を切り替えます。"));

    add_btn(i18n::pick("单帧步进 (Step Frame)", "單幀步進 (Step Frame)", "Step 1 Frame", "1フレーム進める"),
        MM3_ACT_STEP_FRAME,
        i18n::pick("暂停状态下向前推进一帧 (1 VBlank)。",
                   "暫停狀態下向前推進一幀 (1 VBlank)。",
                   "Advance simulation by a single frame while paused.",
                   "一時停止中に1フレームだけ進めます。"));

    add_btn(i18n::pick("清除屏幕亮度遮罩", "清除螢幕亮度遮罩", "Clear Master Brightness", "ブライトネス遮罩解除"),
        MM3_ACT_FORCE_BRIGHT_CLEAR,
        i18n::pick("临时将 Engine A/B 的 MASTER_BRIGHT 归零（用于黑/白屏排查）。",
                   "暫時將 Engine A/B 的 MASTER_BRIGHT 歸零（用於黑/白屏排查）。",
                   "Clears Engine A/B MASTER_BRIGHT to 0 for debugging black/white fades.",
                   "Engine A/BのMASTER_BRIGHTを強制的に0へリセットします。"));

    add_btn(i18n::pick("导入 / 加载存档 (.sav)...", "匯入 / 載入存檔 (.sav)...", "Load / Import Save (.sav)...", "セーブデータ読込 (.sav)..."),
        MM3_ACT_IMPORT_SAVE,
        i18n::pick("打开文件选择器选取外部 .sav 存档并导入到 data/saves/mm3.sav（原有存档自动备份为 .bak；若游戏运行中将自动重启生效）。",
                   "開啟檔案選擇器選取外部 .sav 存檔並匯入到 data/saves/mm3.sav。",
                   "Open a file dialog to choose a .sav file, import it to data/saves/mm3.sav (backing up .bak), and reload if running.",
                   "ファイル選択ダイアログから外部の.savを読み込み、適用します（実行中の場合は自動再起動）。"));

    add_btn(i18n::pick("导出 / 备份存档 (.sav)...", "匯出 / 備份存檔 (.sav)...", "Export / Backup Save (.sav)...", "セーブデータ書き出し (.sav)..."),
        MM3_ACT_EXPORT_SAVE,
        i18n::pick("打开保存文件对话框，将当前电池存档另存为指定 .sav 文件。",
                   "開啟儲存檔案對話方塊，將目前電池存檔另存為指定 .sav 檔案。",
                   "Save a copy of the active SRAM/EEPROM save data to a chosen .sav path.",
                   "現在のセーブデータを指定した.savファイルへ書き出します。"));

    add_btn(i18n::pick("立即写入当前存档到磁盘", "立即寫入目前存檔到磁碟", "Flush Battery Save to Disk", "現在のセーブをディスクへ書込"),
        MM3_ACT_SAVE_BATTERY,
        i18n::pick("立即将内存中的 EEPROM 存档写入 data/saves/mm3.sav（注意：需先在游戏内的记忆中心存档）。",
                   "立即將記憶體中的 EEPROM 存檔寫入 data/saves/mm3.sav。",
                   "Flush active EEPROM memory to data/saves/mm3.sav (requires saving in-game first).",
                   "メモリ上のEEPROMデータを即座にディスクへ書き込みます。"));

    set_help(i18n::pick("选择左侧项目以查看硬件状态或执行调试指令。",
                        "選擇左側項目以檢視硬體狀態或執行除錯指令。",
                        "Select an item on the left to inspect live NDS state or run debug actions.",
                        "左側の項目を選択すると詳細情報やデバッグ操作を利用できます。"));
}

void DebugWindow::update() {
    refresh_telemetry();
    Window::update();
}

void DebugWindow::refresh_telemetry() {
    // ControlledSelectButton::update() refreshes values inside Window::update() automatically!
}

}  // namespace ui
