#include "mm3_ui_api.h"
#include "host.hpp"
#include "ui_i18n.hpp"
#include <RmlUi/Core/FileInterface.h>
#include <RmlUi/Core/Factory.h>
#include <RmlUi/Core/StyleSheetContainer.h>
#include <filesystem>
#include <fstream>
#include <iterator>
#include <algorithm>
#include <sstream>
#include "settings_window.hpp"
#include "ui.hpp"

// 战斗菜单的动态布局入口见 mm3_ui_battle_commands。静态结构在 panel.rml，配色与动画在 theme.rcss。
static std::string px(int value) { return std::to_string(value) + "px"; }

// 主题热刷新。文档创建时先检查一次，此后仅在主栏显示期间轮询。
static void refresh_theme(Rml::ElementDocument* doc, bool created) {
    namespace fs = std::filesystem;
    // 调试脚本指定完整主题路径。普通启动时查找游戏目录下的增量样式。
    static const fs::path path = []() -> fs::path {
        if (const char* file = SDL_getenv("MM3_BATTLE_COMMAND_THEME"); file && *file)
            return fs::path(reinterpret_cast<const char8_t*>(file));
        if (const char* base = SDL_GetBasePath())
            return fs::path(reinterpret_cast<const char8_t*>(base)) / "data" / "battle-command-theme.rcss";
        return {};
    }();
    static uint64_t nextCheck = 0;
    static auto loaded = fs::file_time_type::min();
    const auto now = SDL_GetTicks();
    // 文档重建后，即使文件时间戳未变，也要给新文档重新应用主题。
    if (created) {
        loaded = fs::file_time_type::min();
        nextCheck = 0;
    }
    if (path.empty() || now < nextCheck) return;
    // 轮询间隔为 500 毫秒。没有修改时跳过文件读取和样式解析。
    nextCheck = now + 500;
    std::error_code error;
    const auto modified = fs::last_write_time(path, error);
    if (error && error != std::errc::no_such_file_or_directory) return;
    if (modified == loaded) return;
    // 文件被移走后恢复内置主题。每次都从内置版本开始，避免反复叠加旧规则。
    auto theme = Rml::Factory::InstanceStyleSheetFile("res/components/battle-command/theme.rcss");
    if (!theme) return;
    if (!error) {
        std::ifstream file(path, std::ios::binary);
        if (!file) return;
        const std::string css{std::istreambuf_iterator<char>(file), {}};
        if (css.empty() || file.bad()) return;
        auto custom = Rml::Factory::InstanceStyleSheetString(css);
        if (!custom) return;
        // 调试时替换整份样式，删除规则也能生效。普通启动只覆盖外部文件指定的属性。
        const auto* source = SDL_getenv("MM3_BATTLE_COMMAND_THEME");
        theme = source && *source ? custom : theme->CombineStyleSheetContainer(*custom);
    }
    doc->SetStyleSheetContainer(theme);
    loaded = modified;
}

// 这里写入的行内像素值优先于 RCSS。同一属性改样式无效时，先检查调用方。
static void position(Rml::Element* e, int x, int y, int width, int height) {
    e->SetProperty("left", px(x));
    e->SetProperty("top", px(y));
    e->SetProperty("width", px(width));
    e->SetProperty("height", px(height));
}

// 横向手指用于展开的列表和“其他”弹窗。缓存命中时只更新手指，不重建列表。
static int handLeft, handStep, handPhase = -1;
static void animate_hand(Rml::ElementDocument* doc) {
    // 每 65 毫秒走一步，10 步往返一次。减小 65 可加快摆动。
    int phase = int(SDL_GetTicks() / 65 % 10);
    if (phase == handPhase) return;
    handPhase = phase;
    int offset = (phase <= 5 ? phase : 10 - phase) * handStep / 5;
    doc->GetElementById("hand")->SetProperty("left", px(handLeft - offset));
}

// 以 x + size 为手指右边缘，cy 为垂直中心。size 取主栏高度或当前行高。
static void hand(Rml::ElementDocument* doc, int x, int cy, int size) {
    // 这里只定位一行高的方形容器，图片由 .hand-icon 等比缩放。
    handLeft = x;
    // 最大水平摆幅为行高的五分之一，最少 3 像素。换行后立即重新计算位置。
    handStep = std::max(3, size / 5);
    handPhase = -1;
    position(doc->GetElementById("hand"), handLeft, cy - size / 2, size, size);
}

static bool has_icon(const char* path) {
    auto* files = Rml::GetFileInterface();
    auto handle = files->Open(path);
    if (!handle) return false;
    files->Close(handle);
    return true;
}

// 摩托武器页显示摩托和步行两种模式。优先加载 PNG，缺图时使用字体符号。
static std::string mode_icon(bool bike, bool active) {
    static const bool customBike = has_icon("res/static/icons/mode_motorcycle.png");
    static const bool customHuman = has_icon("res/static/icons/mode_human.png");
    const std::string classes = std::string(bike ? " motorcycle" : " human") + (active ? " active" : "");
    if (bike ? customBike : customHuman)
        return "<span class='mode" + classes + "'></span>";
    return "<span class='mode-symbol" + classes + "'>" + (bike ? "&#xe91b;" : "&#xe7fd;") + "</span>";
}

// 宿主用换行分隔各行，用制表符分隔名称、数值、可选图标键及标题翻页方向。
// 波奇两级选择共用“其他”的右边缘，不留标题行或数量栏。
static void draw_ride_picker(Rml::ElementDocument* doc, Rml::Element* panel, int x, int y,
                             int w, int h, const std::string& rows, int selected) {
    const int count = 1 + int(std::count(rows.begin(), rows.end(), '\n'));
    const int line = std::max(1, std::min(h, (y - 6) / 5));
    const int font = std::max(1, line * 58 / 100);
    int width = w / 5;
    std::istringstream input(rows);
    std::string text, markup;
    int i = 0;
    while (std::getline(input, text)) {
        auto tab = text.find('\t');
        auto name = text.substr(0, tab);
        auto art = tab == std::string::npos ? "" : text.substr(tab + 1);
        bool vehicle = art.starts_with("ride_vehicle_") && art.size() > 13 &&
            art.find_first_not_of("0123456789", 13) == std::string::npos;
        int chars = int(std::count_if(name.begin(), name.end(), [](unsigned char c){ return (c & 0xc0) != 0x80; }));
        int inset = vehicle ? line * 8 / 5 : 0;
        width = std::max(width, inset + (chars + 1) * font + 10);
        markup += "<div class='row ride-row" + std::string(i == selected && vehicle ? " active" : "") +
            "' style='top:" + px(i * line) + ";height:" + px(line) + "'>";
        if (vehicle)
            markup += "<div class='ride-icon' style='width:" + px(inset) +
                ";decorator: image(/res/static/icons/" + art + ".png contain)'></div>";
        if (vehicle)
            markup += "<div style='margin-left:" + px(inset) + ";text-align:left'>";
        else
            markup += "<div class='choice' style='position:absolute;left:8%;width:84%;top:0'>";
        markup += Rml::StringUtilities::EncodeRml(name) + "</div></div>";
        ++i;
    }
    width = std::min(width, w - line);
    int left = x + w - width - 4, top = y - line * count - 5;
    position(panel, left, top, width, line * count + 5);
    panel->SetProperty("font-size", px(font));
    panel->SetProperty("line-height", px(line));
    panel->SetInnerRML(markup + "<div class='rim'></div>");
    hand(doc, left - line * 7 / 8, top + 2 + selected * line + line / 2, line);
}

static void draw_list(Rml::ElementDocument* doc, int x, int y, int w, int h, int cursor,
                      const std::string& rows, int selected) {
    auto* panel = doc->GetElementById("battle-list");
    panel->SetProperty("display", rows.empty() ? "none" : "block");
    if (rows.empty()) return;
    // selected 为负时显示单行武器预览。展开后首行为标题，数据行从 0 开始编号。
    const bool preview = selected < 0;
    panel->SetClass("weapon-preview", preview);
    if (!preview && cursor == 4) return draw_ride_picker(doc, panel, x, y, w, h, rows, selected);
    const int count = 1 + int(std::count(rows.begin(), rows.end(), '\n'));
    // 特技和道具按一行标题加九行数据计算行高。末页只缩短面板，避免放大剩余几行。
    const int capacity = !preview && (cursor == 3 || cursor == 2) ? 10 : count;
    const int line = std::max(1, std::min(h, (y - 10) / capacity));
    // 宽度占主栏的比例依次为预览 79%、道具 71%、其他列表 78%。预览靠左，展开列表靠右。
    const int width = w * (preview ? 79 : cursor == 3 ? 71 : 78) / 100;
    const int left = x + (preview ? w * 9 / 100 : w - width - w / 25);
    // 从主栏上沿 y 向上排布，面板上下共留 6 像素，底部距主栏 3 像素。
    const int top = y - line * count - 9;
    position(panel, left, top, width, count * line + 6);
    const int font = preview ? std::min(line * 68 / 100, width / 15) : std::min(line * 62 / 100, width / 14);
    panel->SetProperty("font-size", px(std::max(1, font)));
    panel->SetProperty("line-height", px(line));
    std::istringstream input(rows);
    std::string markup, text;
    if (preview) {
        // 预览没有标题栏，额外绘制金属内框。粗细随行高缩放，颜色见 .rim.preview。
        const auto edge = px(std::max(3, line / 7));
        markup = "<div class='frame-h upper'></div><div class='frame-h lower'></div>"
                 "<div class='frame-v west'></div><div class='frame-v east'></div>"
                 "<div class='rim preview' style='border-width:" + edge + "'></div>";
    }
    for (int i = 0; std::getline(input, text); ++i) {
        auto tab = text.find('\t');
        if (tab == std::string::npos) continue;
        auto end = text.find('\t', tab + 1);
        bool head = !preview && i == 0;
        std::string art = end == std::string::npos ? "" : text.substr(end + 1);
        // 标题最后一列为按键反馈，-1 表示左键，1 表示右键。先分离它再拼图标路径。
        const auto split = art.find('\t');
        const auto press = split == std::string::npos ? "" : art.substr(split+1);
        if (split != std::string::npos) art.resize(split);
        const bool face = art.starts_with("eye_");
        const std::string root = "res/static/icons/";
        auto label = Rml::StringUtilities::EncodeRml(text.substr(0, tab));
        auto value = Rml::StringUtilities::EncodeRml(text.substr(tab+1, end-tab-1));
        // 宿主用乘号标识道具数量。去掉标记后在右侧单独绘制冒号和数字。
        bool quantity = value.starts_with("×");
        if (quantity) value.erase(0, std::string("×").size());
        markup += "<div class='row " + std::string(head ? "head" : "") + "' style='top:" + px(i*line) + ";height:" + px(line) + "'>";
        if (head) markup += "<div class='band'></div>";
        // VehicleTitle 在武器和特殊炮弹页发送 “No.X  车名”。仅拆分编号，保留车名中的空格。
        const auto space = label.find(' ');
        const bool vehicle = head && cursor == 0 && label.starts_with("No.") &&
            space != std::string::npos && space > 3 && label.find_first_not_of("0123456789", 3) == space;
        if (vehicle) {
            const auto number = label.substr(0, space);
            // 合并中文版的显示编号从 1 开始。摩托的编号与多人载具模块的单座车一致。
            const char* type = number == "No.2" ? "racer" :
                (number == "No.1" || number == "No.3" || number == "No.9") ? "bike" : "tank";
            markup += "<div class='vehicle-badge " + std::string(type) + "'>"
                "<div class='vehicle-icon'></div><div class='vehicle-number'>" + number + "</div></div>";
            label.erase(0, label.find_first_not_of(' ', space));
        }
        bool weapon = face || art.starts_with("weapon_") || art.starts_with("w_") || art.starts_with("ammo_");
        // 图标键只允许小写字母、数字和下划线，避免将路径或标签直接拼进 RML。
        if (!art.empty() && art.find_first_not_of("abcdefghijklmnopqrstuvwxyz0123456789_") == std::string::npos)
        {
            // 标题与数据行分开选类。图标键也作为类名，便于单独调某张图的尺寸。
            const char* kind = face ? "actor-icon" : head ? "item-header-icon" :
                preview ? "preview-icon" : cursor == 2 ? "skill-icon" : cursor == 3 ? "item-icon" :
                art.starts_with("ammo_") ? "ammo-icon" : "weapon-icon";
            markup += "<div class='list-icon " + std::string(kind) + " " + art +
                "' style='decorator: image(/" + root + art + ".png contain)'></div>";
        }
        const bool limited = preview && value.find('/') != std::string::npos;
        markup += "<div class='label" + std::string(limited ? " limited" : vehicle ? " vehicle-name" : art.empty() ? "" : weapon ? " weapon" : " with-icon") +
            "' style='height:" + px(line) + "'>" + label + "</div>";
        if (head)
        {
            const std::string leftClass = press == "-1" ? "pressed" : "arr";
            const std::string rightClass = press == "1" ? "pressed" : "arr";
            const bool bike = value == "motorcycle";
            // 摩托与步行切换用模式图标，其余标题显示页码。左右箭头共用按下反馈。
            const auto indicator = bike || value == "human"
                ? mode_icon(true, bike) + " " + mode_icon(false, !bike)
                : "<span class='page'> " + value + " </span>";
            markup += "<div class='count'><span class='" + leftClass + "'>◀ </span>" +
                indicator + "<span class='" + rightClass + "'> ▶</span></div>";
        }
        // 数量用 .qty 对齐冒号。弹药与技能次数拆成当前值、斜杠和上限三列，其他文本原样显示。
        else if (quantity)
            markup += "<div class='count qty'><span class='colon'>:</span>" + value + "</div>";
        else if (auto slash = value.find('/'); slash != std::string::npos)
            markup += "<div class='count ratio'><span class='current'>" + value.substr(0, slash) +
                "</span><span class='slash'>/</span><span class='maximum'>" + value.substr(slash + 1) + "</span></div>";
        else markup += "<div class='count" + std::string(preview && value == "∞" ? " unlimited" : "") + "'>" + value + "</div>";
        markup += "</div>";
    }
    panel->SetInnerRML(markup + "<div class='rim'></div>");
    // 选中行加 1 跳过标题，再加半行高，让手指指向数据行中心。
    if (!preview) hand(doc, left - line/2, top + 3 + (selected+1)*line + line/2, line);
}

// “其他 → 设定”复用系统设置窗口，已有窗口时按当前语言刷新。
MM3_UI_API void mm3_ui_battle_settings() {
    if (ui::host::context())
        ui::pop_to_or_push<ui::SettingsWindow>([](auto& w) { w.rebuild_for_language(); });
}
// 宿主逐帧提交主栏矩形 x、y、w、h 和指令状态。cursor 为 0 至 4，越界或空矩形时隐藏。
// other 为负时关闭弹窗，dog 控制波奇是否可见。返回 0 表示 UI 未就绪或文档加载失败。
MM3_UI_API int mm3_ui_battle_commands(int cursor, int x, int y, int w, int h, int other, int dog, const char* rows, int selected) {
    auto* context = ui::host::context();
    if (!context) return 0;
    auto* doc = context->GetDocument("battle-command");
    const bool created = !doc;
    // 缓存上一次的布局、语言、列表文本和选中行，避免插帧时反复创建相同的 RML。
    struct Layout { int x, y, w, h, cursor, other, dog; ui::i18n::Lang language; };
    static Layout last{};
    static std::string previous;
    static int previous_selection = -1;
    if (!doc) {
        last = {};
        Rml::String source;
        if (!Rml::GetFileInterface()->LoadFile("res/components/battle-command/panel.rml", source)) return 0;
        doc = context->LoadDocumentFromMemory(source);
        if (!doc) return 0;
        doc->SetId("battle-command");
    }
    // 热刷新必须在缓存提前返回之前执行，这样光标停在同一格时改颜色也会生效。
    if (created || (cursor >= 0 && cursor < 5 && w > 0 && h > 0)) refresh_theme(doc, created);
    if (cursor < 0 || cursor >= 5 || w <= 0 || h <= 0) {
        if (doc->IsVisible()) doc->Hide();
        return 1;
    }
    const auto lang = ui::i18n::current_lang();
    bool resized = x != last.x || y != last.y || w != last.w || h != last.h;
    bool relabel = !last.w || lang != last.language;
    if (doc->IsVisible() && !resized && !relabel && last.cursor == cursor && last.other == other && last.dog == dog &&
        previous == rows && previous_selection == selected) {
        if (selected >= 0 || other >= 0) animate_hand(doc);
        return 1;
    }
    previous = rows;
    previous_selection = selected;
    doc->SetProperty("font-effect", "outline(" + px(std::max(1,h/24)) + " #080706)");
    // 五格等宽。调整分栏时同步检查 theme.rcss 的 .cell、#cmd0 至 #cmd4 和这里的光标定位。
    const int button = x + cursor * w / 5;
    auto* tip = doc->GetElementById("tip");
    tip->SetProperty("display", cursor == 0 ? "block" : "none");
    const int size = std::max(8, h/2);
    position(tip, button + w*56/500 - size/2, y - size*3/4, size, size);
    tip->SetProperty("font-size", px(size));
    tip->SetProperty("line-height", px(size));
    tip->SetInnerRML("▲");
    // 主栏的斜指动画由 RCSS 控制。先按主栏定位，展开列表或弹窗后再移到对应行。
    doc->GetElementById("hand")->SetClass("diagonal", selected < 0 && other < 0);
    hand(doc, button + w/60, y + h/7, h);
    draw_list(doc, x, y, w, h, cursor, previous, selected);
    last = { x, y, w, h, cursor, other, dog, lang };
    using ui::i18n::pick;
    const char* labels[] = {
        pick("攻击","攻擊","Attack","攻撃"), pick("乘降","乘降","Ride","乗降"),
        pick("特技","特技","Skill","特技"), pick("道具","道具","Item","道具"),
        pick("其他","其他","More","その他")
    };
    auto* bar = doc->GetElementById("bar");
    // 各格图标的尺寸与对齐交给 RCSS，热刷新时无需重建主栏。
    bar->SetProperty("left", px(x));
    bar->SetProperty("top", px(y));
    bar->SetProperty("width", px(w));
    bar->SetProperty("height", px(h));
    // 字号同时受栏宽和栏高限制，英文标签较长，宽度方向预留更多字符。
    bar->SetProperty("font-size", px(std::max(1, std::min(w / (lang == ui::i18n::Lang::En ? 28 : 21), h * 62 / 100))));
    bar->SetProperty("line-height", px(h * 92 / 100));
    for (int i = 0; i < 5; ++i) {
        const auto index = std::to_string(i);
        if (relabel) doc->GetElementById("name" + index)->SetInnerRML(labels[i]);
        doc->GetElementById("cmd" + index)->SetClass("selected", i == cursor);
    }
    auto* popup = doc->GetElementById("other");
    popup->SetProperty("display", other >= 0 ? "block" : "none");
    if (other >= 0) {
        const char* ids[] = {"flee", "defend", "protect", "dog", "settings"
           }; //
        const char* choices[] = {
            pick("逃走","逃走","Flee","逃走"), pick("防御","防禦","Defend","防御"),
            pick("保护","保護","Protect","かばう"),
            pick("波奇","波奇","Pochi","ポチ"),
            pick("设定","設定","Settings","設定")
        };
        // “其他”贴主栏右侧，英文版加宽。按波奇是否可见分配五行或四行。
        const int pw = lang == ui::i18n::Lang::En ? w / 4 : w / 5;
        const int row = std::max(1, std::min(h, (y - 6) / (dog ? 5 : 4)));
        // 隐藏波奇时，设定的逻辑编号仍为 4，显示位置和手指都要向上移一行。
        hand(doc, x+w-pw-row/3-4, y-row*(dog?5:4)-3 + (other-(!dog && other==4 ? 1 : 0))*row + row/2, row);
        popup->SetProperty("left", px(x + w - pw - 4));
        popup->SetProperty("top", px(y - row * (dog ? 5 : 4) - 5));
        popup->SetProperty("width", px(pw));
        popup->SetProperty("font-size", px(std::max(1, std::min(row * 58 / 100, pw / (lang == ui::i18n::Lang::En ? 5 : 3)))));
        popup->SetProperty("line-height", px(row));
        for (int i = 0; i < 5; ++i) {
            auto* item = doc->GetElementById(ids[i]);
            item->SetProperty("display", i == 3 && !dog ? "none" : "block");
            item->SetProperty("height", px(row));
            item->SetInnerRML(choices[i]);
        }
    }
    if (selected >= 0 || other >= 0) animate_hand(doc);
    // 显示菜单时不抢输入焦点，放到文档后方，让设置等窗口能正常覆盖它。
    if (!doc->IsVisible()) {
        doc->Show(Rml::ModalFlag::None, Rml::FocusFlag::None);
        doc->PushToBack();
    }
    return 1;
}
