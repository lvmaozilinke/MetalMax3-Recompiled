// Adapted from Dusklight (CC0), src/dusk/ui/window.cpp
#include "window.hpp"

#include "host.hpp"
#include "pane.hpp"
#include "ui.hpp"

#include <SDL3/SDL_timer.h>
#include <format>

#include <algorithm>
#include <cmath>
#if defined(MM3_UI_ANDROID)
#include <android/log.h>
#endif

namespace ui {
namespace {

float base_body_padding(Rml::Context* context) noexcept {
    const float dpRatio = context->GetDensityIndependentPixelRatio();
    const auto dimensions = context->GetDimensions();  // Vector2<int> in RmlUi 6.3
    const float heightDp = static_cast<float>(dimensions.y) / dpRatio;
    const float widthDp = static_cast<float>(dimensions.x) / dpRatio;
#if defined(MM3_UI_ANDROID)
    // Tablet / phone landscape: the composited viewport is a fixed ~1280x782dp and every dp of padding costs layout
    // area twice. The 64dp desktop framing left the settings window only 1152x654dp of usable space (and the window
    // then had to be sized below the padding box), so use a tight 12dp frame here instead. window.rcss sizes the
    // frame to exactly fill this padded area.
    if (widthDp >= 1000.0f && heightDp <= 820.0f) {
        return 12.0f * dpRatio;
    }
#endif
    if (heightDp <= 640.0f) {
        return 16.0f * dpRatio;
    }
    return 32.0f * dpRatio;
}

Rml::String window_document_source(const std::vector<Rml::String>& styleSheets) {
    Rml::String links;
    for (const auto& sheet : styleSheets) {
        links += std::format("    <link type=\"text/rcss\" href=\"{}\" />\n", sheet);
    }
    return std::format(R"RML(
<rml>
<head>
    <link type="text/rcss" href="res/rml/theme.rcss" />
    <link type="text/rcss" href="res/rml/controls.rcss" />
    <link type="text/rcss" href="res/rml/tabbing.rcss" />
    <link type="text/rcss" href="res/rml/window.rcss" />
{}</head>
<body>
    <window id="window"></window>
</body>
</rml>
)RML",
        links);
}

const Rml::String kDocumentSourceSmall = R"RML(
<rml>
<head>
    <link type="text/rcss" href="res/rml/theme.rcss" />
    <link type="text/rcss" href="res/rml/controls.rcss" />
    <link type="text/rcss" href="res/rml/window.rcss" />
</head>
<body>
    <window id="window" class="small">
        <modal-dialog id="dialog"/>
    </window>
</body>
</rml>
)RML";

}  // namespace

Window::Window(Props props)
    : Document(window_document_source(props.styleSheets), false, DocumentScope::Window),
      mRoot(mDocument->GetElementById("window")) {
    if (props.tabBar) {
        // A narrow field-terminal header plate above the cartridge-tab rail.
        auto plate = mDocument->CreateElement("window-plate");
        plate->SetInnerRML(
            "<window-mark>MM3</window-mark>"
            "<window-kicker>重编译版设置界面</window-kicker>"
            "<window-rule></window-rule>"
            "<window-code>CONFIG // NDS-03</window-code>");
        mRoot->AppendChild(std::move(plate));
        mTabBar = std::make_unique<TabBar>(mRoot, TabBar::Props{
                                                      .onClose = [this] { request_close(); },
                                                      .selectedTabIndex = 0,
                                                      .autoSelect = true,
                                                  });
    } else {
        mCloseButton = std::make_unique<Button>(mRoot, Button::Props{}, "close");
        mCloseButton->on_nav_command([this](Rml::Event&, NavCommand cmd) {
            if (cmd == NavCommand::Confirm) {
                request_close();
                return true;
            }
            return false;
        });
    }

    auto elem = mDocument->CreateElement("content");
    elem->SetAttribute("id", "content");
    mContentRoot = mRoot->AppendChild(std::move(elem));

    listen(Rml::EventId::Keydown, [this](Rml::Event& event) {
        // 1-9 for quick switching tabs
        const auto key = static_cast<Rml::Input::KeyIdentifier>(
            event.GetParameter<int>("key_identifier", Rml::Input::KI_UNKNOWN));
        if (key >= Rml::Input::KeyIdentifier::KI_1 && key <= Rml::Input::KeyIdentifier::KI_9) {
            if (set_active_tab(key - Rml::Input::KeyIdentifier::KI_1)) {
                if (!mContentComponents.empty()) {
                    mContentComponents.front()->focus();
                }
                event.StopPropagation();
            }
        }
    });

    // Hide document after transition completion
    listen(mRoot, Rml::EventId::Transitionend, [this](Rml::Event& event) {
        if (event.GetTargetElement() == mRoot && !mRoot->HasAttribute("open") &&
            Document::visible())
        {
            Document::hide(mPendingClose);
        }
    });

    // If an item is selected in a pane, focus the next pane in the tree
    listen(mRoot, Rml::EventId::Submit, [this](Rml::Event& event) {
        int paneIndex = -1;
        for (int i = 0; i < mContentComponents.size(); i++) {
            if (mContentComponents[i]->contains(event.GetTargetElement())) {
                paneIndex = i;
                break;
            }
        }
        if (paneIndex >= 0 && paneIndex < mContentComponents.size() - 1) {
            mContentComponents[paneIndex + 1]->focus();
        }
    });
}

void Window::show() {
    mHiding = false;
    Document::show();
    mRoot->SetAttribute("open", "");
    if (mInitialOpen) {
        play_sound(kSoundWindowOpen);
        mInitialOpen = false;
    }
}

void Window::hide(bool close) {
    mRoot->RemoveAttribute("open");
    mPendingClose = close;
    mHiding = true;
    mHideStartMs = SDL_GetTicks();
    if (!host::animations_enabled()) {
        mHiding = false;
        Document::hide(close);
    }
}

void Window::update() {
    if (mHiding && SDL_GetTicks() - mHideStartMs >= 260) {
        mHiding = false;
        Document::hide(mPendingClose);
        return;
    }
    update_safe_area();
    for (const auto& component : mContentComponents) {
        component->update();
    }
    Document::update();
}

void Window::update_safe_area() noexcept {
    if (mDocument == nullptr) {
        return;
    }

    Rml::Context* context = mDocument->GetContext();
    const float dpRatio = std::max(0.01f, context->GetDensityIndependentPixelRatio());
    const auto dimensions = context->GetDimensions();
    const float widthDp = static_cast<float>(dimensions.x) / dpRatio;
    const float heightDp = static_cast<float>(dimensions.y) / dpRatio;

#if defined(MM3_UI_ANDROID)
    const float padHDp = (widthDp < 900.0f) ? 8.0f : (heightDp <= 760.0f ? 10.0f : 12.0f);
    const float padVDp = (heightDp <= 760.0f) ? 6.0f : 12.0f;
    const float padHPx = padHDp * dpRatio;
    const float padVPx = padVDp * dpRatio;
    Insets safeInsets = safe_area_insets(context);
    safeInsets = {
        std::round(std::max(padVPx, safeInsets.top)),
        std::round(std::max(padHPx, safeInsets.right)),
        std::round(std::max(padVPx, safeInsets.bottom)),
        std::round(std::max(padHPx, safeInsets.left)),
    };

    const int dpKey = static_cast<int>(std::lround(dpRatio * 100.0f));
    const bool viewportChanged =
        mRoot != nullptr &&
        (mRoot->GetAttribute<int>("data-aw", 0) != dimensions.x ||
         mRoot->GetAttribute<int>("data-ah", 0) != dimensions.y ||
         mRoot->GetAttribute<int>("data-adp", 0) != dpKey);

    if (safeInsets == mBodyPadding && !viewportChanged) {
        return;
    }

    mBodyPadding = safeInsets;
    mDocument->SetProperty("box-sizing", "border-box");
    mDocument->SetProperty(
        Rml::PropertyId::PaddingTop, Rml::Property(safeInsets.top, Rml::Unit::PX));
    mDocument->SetProperty(
        Rml::PropertyId::PaddingRight, Rml::Property(safeInsets.right, Rml::Unit::PX));
    mDocument->SetProperty(
        Rml::PropertyId::PaddingBottom, Rml::Property(safeInsets.bottom, Rml::Unit::PX));
    mDocument->SetProperty(
        Rml::PropertyId::PaddingLeft, Rml::Property(safeInsets.left, Rml::Unit::PX));

    // Dynamically size <window> in explicit px directly from the real viewport on Android.
    // This eliminates reliance on brittle @media (max-height: 800dp) breakpoints that failed on
    // high-res/low-DPI tablets (e.g. Lenovo Y700) and square-ish foldables (e.g. Xiaomi 18 Fold),
    // preventing RmlUi's percentage-flex window collapse to 0x0 in the top-left corner.
    if (mRoot != nullptr && dimensions.x > 0 && dimensions.y > 0) {
        mRoot->SetAttribute("data-aw", dimensions.x);
        mRoot->SetAttribute("data-ah", dimensions.y);
        mRoot->SetAttribute("data-adp", dpKey);

        const float availW = std::max(1.0f, static_cast<float>(dimensions.x) - safeInsets.left - safeInsets.right);
        const float availH = std::max(1.0f, static_cast<float>(dimensions.y) - safeInsets.top - safeInsets.bottom);
        const bool isSmall = mRoot->IsClassSet("small") || mRoot->IsClassSet("modal");

        if (isSmall) {
            mRoot->SetProperty(Rml::PropertyId::MaxWidth, Rml::Property(availW, Rml::Unit::PX));
            mRoot->SetProperty(Rml::PropertyId::MaxHeight, Rml::Property(availH, Rml::Unit::PX));
            mRoot->SetProperty("margin", "auto");
        } else {
            const float winW = std::floor(std::min(availW, 1260.0f * dpRatio));
            const float winH = std::floor(std::min(availH, 820.0f * dpRatio));
            mRoot->SetProperty(Rml::PropertyId::FlexGrow, Rml::Property(0.0f, Rml::Unit::NUMBER));
            mRoot->SetProperty(Rml::PropertyId::FlexShrink, Rml::Property(0.0f, Rml::Unit::NUMBER));
            mRoot->SetProperty(Rml::PropertyId::FlexBasis, Rml::Property(winW, Rml::Unit::PX));
            mRoot->SetProperty(Rml::PropertyId::Width, Rml::Property(winW, Rml::Unit::PX));
            mRoot->SetProperty(Rml::PropertyId::Height, Rml::Property(winH, Rml::Unit::PX));
            mRoot->SetProperty(Rml::PropertyId::MaxWidth, Rml::Property(winW, Rml::Unit::PX));
            mRoot->SetProperty(Rml::PropertyId::MaxHeight, Rml::Property(winH, Rml::Unit::PX));
            mRoot->SetProperty("margin", "auto");
            __android_log_print(ANDROID_LOG_INFO, "mm3ui",
                "win-size: vp=%dx%d dp=%.2f pad=%.0f,%.0f,%.0f,%.0f avail=%.0fx%.0f win=%.0fx%.0f",
                dimensions.x, dimensions.y, dpRatio,
                safeInsets.top, safeInsets.right, safeInsets.bottom, safeInsets.left,
                availW, availH, winW, winH);
        }
    }
#else
    (void)widthDp;
    (void)heightDp;
    const float basePadding = base_body_padding(context);
    Insets safeInsets = safe_area_insets(context);
    safeInsets = {
        std::round(std::max(basePadding, safeInsets.top)),
        std::round(std::max(basePadding, safeInsets.right)),
        std::round(std::max(basePadding, safeInsets.bottom)),
        std::round(std::max(basePadding, safeInsets.left)),
    };
    if (safeInsets == mBodyPadding) {
        return;
    }

    mBodyPadding = safeInsets;
    mDocument->SetProperty(
        Rml::PropertyId::PaddingTop, Rml::Property(safeInsets.top, Rml::Unit::PX));
    mDocument->SetProperty(
        Rml::PropertyId::PaddingRight, Rml::Property(safeInsets.right, Rml::Unit::PX));
    mDocument->SetProperty(
        Rml::PropertyId::PaddingBottom, Rml::Property(safeInsets.bottom, Rml::Unit::PX));
    mDocument->SetProperty(
        Rml::PropertyId::PaddingLeft, Rml::Property(safeInsets.left, Rml::Unit::PX));
#endif
}

bool Window::set_active_tab(int index) {
    return mTabBar && mTabBar->set_active_tab(index);
}

void Window::request_close() {
    if (!consume_close_request()) {
        play_sound(kSoundWindowClose);
        pop();
    }
}

bool Window::consume_close_request() {
    return false;
}

void Window::refresh_active_tab() {
    if (mTabBar) {
        mTabBar->refresh_active_tab();
    } else {
        rebuild_content();
    }
}

void Window::add_tab(const Rml::String& title, TabBuilder builder) {
    if (!mTabBar) {
        return;
    }
    mTabBar->add_tab(title, [this, builder = std::move(builder)] {
        clear_content();
        if (builder) {
            builder(mContentRoot);
        }
    });
}

void Window::set_content(TabBuilder builder) {
    mContentBuilder = std::move(builder);
    rebuild_content();
}

void Window::rebuild_content() {
    clear_content();
    if (mContentBuilder) {
        mContentBuilder(mContentRoot);
    }
}

void Window::clear_content() noexcept {
    mContentComponents.clear();
    while (mContentRoot->GetNumChildren() != 0) {
        mContentRoot->RemoveChild(mContentRoot->GetFirstChild());
    }
}

bool Window::focus() {
    if (mTabBar) {
        return mTabBar->focus();
    }
    for (const auto& component : mContentComponents) {
        if (component->focus()) {
            return true;
        }
    }
    return mCloseButton && mCloseButton->focus();
}

bool Window::visible() const {
    return mRoot->HasAttribute("open");
}

bool Window::handle_nav_command(Rml::Event& event, NavCommand cmd) {
    auto* target = event.GetTargetElement();
    if (cmd != NavCommand::Next && cmd != NavCommand::Previous && target->Closest("content")) {
        if (handle_content_nav(event, cmd)) {
            return true;
        }
    }
    if (cmd == NavCommand::Confirm || cmd == NavCommand::Down) {
        if (!mContentComponents.empty() && mContentComponents.front()->focus()) {
            play_sound(kSoundItemFocus);
            return true;
        }
    }
    if (cmd == NavCommand::Cancel) {
        request_close();
        return true;
    }
    if (mTabBar && mTabBar->handle_nav_command(event, cmd)) {
        return true;
    }
    return Document::handle_nav_command(event, cmd);
}

bool Window::handle_content_nav(Rml::Event& event, NavCommand cmd) noexcept {
    if (cmd == NavCommand::Up) {
        if (!mTabBar) {
            return false;
        }
        if (focus()) {
            play_sound(kSoundItemFocus);
            return true;
        }
        return false;
    } else if (cmd == NavCommand::Down) {
        // End of content, avoid looping
        return true;
    } else if (cmd == NavCommand::Cancel) {
        int currentComponent = -1;
        for (int i = 0; i < mContentComponents.size(); ++i) {
            if (mContentComponents[i]->contains(event.GetTargetElement())) {
                currentComponent = i;
                break;
            }
        }
        for (; currentComponent > 0; --currentComponent) {
            if (mContentComponents[currentComponent - 1]->focus()) {
                // When returning to a previous pane, deselect the item after focusing
                if (auto* pane =
                        dynamic_cast<Pane*>(mContentComponents[currentComponent - 1].get()))
                {
                    pane->set_selected_item(-1);
                }
                return true;
            }
        }
        if (!mTabBar) {
            return false;
        }
        return focus();
    } else if (cmd == NavCommand::Left || cmd == NavCommand::Right) {
        int currentComponent = -1;
        for (int i = 0; i < mContentComponents.size(); ++i) {
            if (mContentComponents[i]->contains(event.GetTargetElement())) {
                currentComponent = i;
                break;
            }
        }
        int direction = cmd == NavCommand::Right ? 1 : -1;
        int i = currentComponent + direction;
        if (currentComponent == -1) {
            if (cmd == NavCommand::Right) {
                return mContentComponents.front()->focus();
            }
        } else if (i >= 0 && i < mContentComponents.size()) {
            if (mContentComponents[i]->focus()) {
                if (direction == -1) {
                    // When returning to a previous pane, deselect the item after focusing
                    if (auto* pane = dynamic_cast<Pane*>(mContentComponents[i].get())) {
                        pane->set_selected_item(-1);
                    }
                }
                return true;
            }
        }
    }
    return false;
}

WindowSmall::WindowSmall(const Rml::String& windowClass)
    : Document(kDocumentSourceSmall, false, DocumentScope::Window),
      mRoot(mDocument->GetElementById("window")), mDialog(mDocument->GetElementById("dialog")) {
    listen(mRoot, Rml::EventId::Transitionend, [this](Rml::Event& event) {
        if (event.GetTargetElement() == mRoot && !mRoot->HasAttribute("open") &&
            Document::visible())
        {
            Document::hide(mPendingClose);
        }
    });

    mRoot->SetClass(windowClass, true);
}

void WindowSmall::show() {
    Document::show();
    mRoot->SetAttribute("open", "");
}

void WindowSmall::hide(bool close) {
    mRoot->RemoveAttribute("open");
    mPendingClose = close;
    if (!host::animations_enabled()) {
        // No transition will end (tests turn them off): hide right away.
        Document::hide(close);
    }
}

bool WindowSmall::visible() const {
    return mRoot->HasAttribute("open");
}

}  // namespace ui
