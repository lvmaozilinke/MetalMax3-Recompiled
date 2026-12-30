#include "game_dialog.hpp"
#include "input.hpp"
#include "modal.hpp"
#include "prompts.hpp"
#include "ui_i18n.hpp"
#include <SDL3/SDL.h>
#include <RmlUi/Core/Factory.h>
#include <RmlUi/Core/FileInterface.h>
#include <RmlUi/Core/StyleSheetContainer.h>
#include <filesystem>
#include <fstream>
#include <iterator>

namespace ui::game_dialog {
namespace {
struct DialogScreen { uint32_t x0, y0, x1, y1; } sDialogScreen{};

class GameDialog final : public ui::Modal {
public:
    GameDialog(Props props, uint64_t id, bool hasSpeaker, bool passive) : Modal(std::move(props)), session(id), mHasOptions(!passive) {
        if (passive) {
            if (auto* actions = raw()->QuerySelector("modal-actions")) {
                actions->SetProperty("display", "none");
            }
            for (const char* selector : {"modal-dialog", "modal-header", "modal-body"}) {
                if (auto* element = raw()->QuerySelector(selector)) {
                    element->SetProperty("pointer-events", "none");
                }
            }
        }
        if (!hasSpeaker) {
            if (auto* header = raw()->QuerySelector("modal-header")) header->SetProperty("display", "none");
        }
        if (const char* path = SDL_getenv("MM3_DIALOG_THEME"); path && *path) {
            themePath = std::filesystem::u8path(path);
        } else if (const char* base = SDL_GetBasePath()) {
            themePath = std::filesystem::u8path(base) / "data" / "dialog-theme.rcss";
        }
        if (const auto* style = raw()->GetStyleSheetContainer()) {
            baseStyle = Rml::MakeShared<Rml::StyleSheetContainer>();
            baseStyle->MergeStyleSheetContainer(*style);
        }
        if (auto theme = Rml::Factory::InstanceStyleSheetFile("res/components/game-dialog/theme.rcss")) {
            if (!baseStyle) baseStyle = Rml::MakeShared<Rml::StyleSheetContainer>();
            baseStyle->MergeStyleSheetContainer(*theme);
        }
        if (baseStyle) raw()->SetStyleSheetContainer(baseStyle);
        // 所有 NPC 接管对话（包括纯文字翻页与选项菜单）都显示底部按键提示栏。
        Rml::Element* container = raw()->QuerySelector("modal-dialog");
        if (!container) container = raw()->QuerySelector("modal-body");
        if (container) {
            auto bar = raw()->CreateElement("div");
            bar->SetClassNames("prompt-bar dialog-prompt-bar");
            mPromptBar = container->AppendChild(std::move(bar));
            update_prompt_bar();
        }
    }
    const uint64_t session;
    bool allows_menu_above() const override { return true; }

    void update_body(const char* body) {
        if (!body) return;
        const Rml::String next = ui::escape_lines(quote_body(body));
        if (next == mLastBodyRml) return;
        mLastBodyRml = next;
        set_body(next);
        scrollBody = true;
    }

    static Rml::String quote_body(std::string_view text) {
        constexpr char kQuote[] = "\xE3\x80\x8C";  // U+300C 「
        Rml::String out;
        out.reserve(text.size() + 16);
        size_t start = 0;
        while (start <= text.size()) {
            const size_t end = text.find('\n', start);
            const std::string_view line = text.substr(start, (end == std::string_view::npos ? text.size() : end) - start);
            const bool has_quote = line.size() >= 3 && static_cast<unsigned char>(line[0]) == 0xE3 &&
                                   static_cast<unsigned char>(line[1]) == 0x80 &&
                                   static_cast<unsigned char>(line[2]) == 0x8C;
            if (!line.empty() && !has_quote) out += kQuote;
            out += line;
            if (end == std::string_view::npos) break;
            out += '\n';
            start = end + 1;
        }
        return out;
    }

    void update() override {
        const auto ticks = SDL_GetTicks();
        if (baseStyle && !themePath.empty() && ticks >= nextThemeCheck) {
            nextThemeCheck = ticks + 500;
            std::error_code error;
            const auto modified = std::filesystem::last_write_time(themePath, error);
            if (error) {
                if (themeModified != std::filesystem::file_time_type::min()) {
                    raw()->SetStyleSheetContainer(baseStyle);
                    themeModified = std::filesystem::file_time_type::min();
                }
            } else if (modified != themeModified) {
                std::ifstream file(themePath, std::ios::binary);
                if (file) {
                    const std::string css{std::istreambuf_iterator<char>(file), {}};
                    if (auto theme = Rml::Factory::InstanceStyleSheetString(css)) {
                        raw()->SetStyleSheetContainer(baseStyle->CombineStyleSheetContainer(*theme));
                        themeModified = modified;
                    }
                }
            }
        }
        const auto [x0, y0, x1, y1] = sDialogScreen;
        const bool valid = x1 > x0 && y1 > y0;
        if (valid != mScreenVisible || x0 != mLast.x0 || y0 != mLast.y0 || x1 != mLast.x1 || y1 != mLast.y1) {
            mLast = sDialogScreen;
            mScreenVisible = valid;
            mRoot->SetProperty("visibility", valid ? "visible" : "hidden");
            
            if (valid) {
                const float w = static_cast<float>(x1 - x0);
                const float h = static_cast<float>(y1 - y0);
                mRoot->SetProperty("left", std::to_string(x0) + "px");
                mRoot->SetProperty("top", std::to_string(y0) + "px");
                mRoot->SetProperty("width", std::to_string(w) + "px");
                mRoot->SetProperty("height", std::to_string(h) + "px");
                const float scale = std::min(w / 256.0f, h / 192.0f);
                const std::string baseFont = std::to_string(12.0f * scale) + "px";
                raw()->SetProperty("font-size", baseFont);    // 这一行：让 1rem = 12 * scale，跟随窗口缩放
                mRoot->SetProperty("font-size", baseFont);
            }
            // if (valid) {
            //     mRoot->SetProperty("left", std::to_string(x0) + "px");
            //     mRoot->SetProperty("top", std::to_string(y0) + "px");
            //     mRoot->SetProperty("width", std::to_string(x1 - x0) + "px");
            //     mRoot->SetProperty("height", std::to_string(y1 - y0) + "px");
            //     // 以 DS 屏幕的 192 行为基准缩放 12 像素对白字。
            //     mRoot->SetProperty("font-size", std::to_string((y1 - y0) / 16.0f) + "px");
            // }
        }
        Modal::update();
        update_prompt_bar();
        if (scrollBody) {
            scrollBody = false;
            if (auto* element = raw()->QuerySelector("modal-body")) {
                element->SetScrollTop(element->GetScrollHeight());
            }
        }
    }
private:
    void update_prompt_bar() {
        if (!mPromptBar) return;
        const uint64_t rev = ui::prompts::device_revision();
        if (mLastPromptRev == rev) return;
        mLastPromptRev = rev;
        ui::clear_children(mPromptBar);

        const auto device = ui::prompts::active_device();
        const char* confirmFallback = device == ui::prompts::DeviceKind::Keyboard ? "K" : "A";
        const char* cancelFallback = device == ui::prompts::DeviceKind::Keyboard ? "J" : "B";
        if (mHasOptions) {
            ui::prompts::append_prompt_item(mPromptBar, ui::prompts::vertical_move_icon_path(device), "↑↓",
                                            ui::i18n::pick("选择", "選擇", "Select", "選択"));
            ui::prompts::append_prompt_item(mPromptBar, ui::prompts::action_icon_path(::input::Action::A, device),
                                            confirmFallback, ui::i18n::pick("确认", "確認", "Confirm", "決定"));
            ui::prompts::append_prompt_item(mPromptBar, ui::prompts::action_icon_path(::input::Action::B, device),
                                            cancelFallback, ui::i18n::pick("取消", "取消", "Cancel", "キャンセル"));
        } else {
            ui::prompts::append_prompt_item(mPromptBar, ui::prompts::action_icon_path(::input::Action::A, device),
                                            confirmFallback, ui::i18n::pick("继续", "繼續", "Next", "次へ"));
        }
    }

    bool scrollBody = false;
    Rml::String mLastBodyRml;
    bool mHasOptions = false;
    Rml::Element* mPromptBar = nullptr;
    uint64_t mLastPromptRev = 0;
    std::filesystem::path themePath;
    Rml::SharedPtr<Rml::StyleSheetContainer> baseStyle;
    std::filesystem::file_time_type themeModified = std::filesystem::file_time_type::min();
    uint64_t nextThemeCheck = 0;
    DialogScreen mLast{};
    bool mScreenVisible = true;
};
}

namespace {

bool open_dialog_impl(uint64_t session, const char* title, const char* body,
    const Mm3DialogOption* options, int32_t count, Mm3DialogCallback onResult,
    bool centered, bool leftAligned) {
    if (session == 0 || (count > 0 && !options) || count < 0 || count > 12 || !onResult ||
        ui::any_document_visible()) return false;

    const auto finish = [session, onResult](ui::Modal& modal, int32_t outcome, int32_t id) {
        if (modal.pending_close() || modal.closed() || ui::top_document() != &modal) return;
        // 游戏对白独立打开，没有覆盖过菜单栏。关闭时无需恢复底层文档的焦点。
        modal.force_hide(true);
        ui::input::sync_input_block();
        onResult(session, outcome, id);
    };
    ui::Modal::Props props{};
    if (!Rml::GetFileInterface()->LoadFile("res/components/game-dialog/dialog.rml", props.layout)) return false;
    props.title = title ? title : "";
    props.bodyText = body ? body : "";
    props.variant = "game-dialog";
    props.isVertical = true;
    if (count > 0) props.onDismiss = [finish](ui::Modal& modal) { finish(modal, 1, 0); };
    for (int32_t i = 0; i < count; ++i) {
        if (!options[i].label) return false;
        props.actions.push_back({
            .label = options[i].label,
            .onPressed = [finish, id = options[i].id](ui::Modal& modal) { finish(modal, 0, id); },
        });
    }
    const bool hasSpeaker = !props.title.empty();
    auto dialog = std::make_unique<GameDialog>(std::move(props), session, hasSpeaker, count == 0);
    dialog->raw()->SetClass("centered-dialog", centered);
    dialog->raw()->SetClass("passive-dialog", count == 0);
    dialog->raw()->SetClass("centered-dialog-left", centered && leftAligned);
    if (count > 0 && (!body || !*body)) {
        if (auto* element = dialog->raw()->QuerySelector("modal-body")) element->SetProperty("display", "none");
    }
    ui::push_document(std::move(dialog));
    return true;
}

}  // namespace

bool open(uint64_t session, const char* title, const char* body,
    const Mm3DialogOption* options, int32_t count, Mm3DialogCallback onResult, bool centered, bool leftAligned) {
    return open_dialog_impl(session, title, body, options, count, onResult, centered, leftAligned);
}

void set_screen(uint32_t x0, uint32_t y0, uint32_t x1, uint32_t y1) {
    sDialogScreen = {x0, y0, x1, y1};
}

void close(uint64_t session) {
    auto* dialog = dynamic_cast<GameDialog*>(ui::top_document());
    if (dialog && dialog->session == session) {
        dialog->force_hide(true);
        ui::input::sync_input_block();
    }
}

void focus(uint64_t session, int32_t option) {
    auto* dialog = dynamic_cast<GameDialog*>(ui::top_document());
    if (dialog && dialog->session == session) dialog->focus_action(option);
}

void set_body(uint64_t session, const char* body) {
    auto* dialog = dynamic_cast<GameDialog*>(ui::top_document());
    if (dialog && dialog->session == session && body) dialog->update_body(body);
}

}
