namespace MetalMax3;

internal static class I18n
{
    public static AppLanguage Current { get; set; } = AppLanguage.ZhCn;

    private static readonly Dictionary<string, (string ZhCn, string ZhTw, string En, string Ja)> Strings = new()
    {
        ["app.title"] = ("重装机兵3 - 静态重编译 PC 版", "重裝機兵3 - 靜態重編譯 PC 版", "Metal Max 3 - Static Recompilation", "メタルマックス3 - 静的リコンパイル版"),

        // Top Menu
        ["menu.file"] = ("文件(&F)", "檔案(&F)", "&File", "ファイル(&F)"),
        ["menu.file.settings"] = ("设置(&S)...\tF10", "設定(&S)...\tF10", "&Settings...\tF10", "設定(&S)...\tF10"),
        ["menu.file.exit"] = ("退出(&X)", "結束(&X)", "E&xit", "終了(&X)"),
        ["menu.view"] = ("画面(&V)", "畫面(&V)", "&View", "表示(&V)"),
        ["menu.view.stacked"] = ("上下双屏", "上下雙螢幕", "Stacked (Top + Bottom)", "上下2画面"),
        ["menu.view.top"] = ("仅上屏", "僅上螢幕", "Top Screen Only", "上画面のみ"),
        ["menu.view.bottom"] = ("仅下屏", "僅下螢幕", "Bottom Screen Only", "下画面のみ"),
        ["menu.view.auto"] = ("自动 3D 屏", "自動 3D 螢幕", "Auto 3D Screen", "自動 3D 画面"),
        ["menu.view.swap"] = ("交换主副屏\tF3", "交換主副螢幕\tF3", "Swap Screens\tF3", "上下画面入替\tF3"),
        ["menu.view.fullscreen"] = ("全屏切换\tF11", "全螢幕切換\tF11", "Fullscreen\tF11", "フルスクリーン\tF11"),
        ["menu.audio"] = ("音频(&A)", "音訊(&A)", "&Audio", "オーディオ(&A)"),
        ["menu.audio.mute"] = ("静音\tM", "靜音\tM", "Mute\tM", "ミュート\tM"),
        ["menu.lang"] = ("语言(&L)", "語言(&L)", "&Language", "言語(&L)"),

        // Settings Window
        ["settings.title"] = ("设置", "設定", "Settings", "設定"),
        ["settings.ok"] = ("确定", "確定", "OK", "OK"),
        ["settings.apply"] = ("应用", "套用", "Apply", "適用"),
        ["settings.cancel"] = ("取消", "取消", "Cancel", "キャンセル"),
        ["settings.defaults"] = ("恢复默认", "恢復預設", "Restore Defaults", "デフォルトに戻す"),

        // Tabs
        ["tab.display"] = ("显示", "顯示", "Display", "表示"),
        ["tab.audio"] = ("音频", "音訊", "Audio", "オーディオ"),
        ["tab.controls"] = ("按键", "按鍵", "Controls", "操作"),
        ["tab.language"] = ("语言 / Language", "語言 / Language", "Language", "言語 / Language"),

        // Display Tab
        ["disp.layout"] = ("屏幕布局", "螢幕佈局", "Screen Layout", "画面レイアウト"),
        ["disp.layout.desc"] = ("选择双屏排列方式：上下双屏、仅上屏、仅下屏或自动识别 3D 画面。下屏可直接用鼠标点击触控。",
                                "選擇雙螢幕排列方式：上下雙螢幕、僅上螢幕、僅下螢幕或自動識別 3D 畫面。下螢幕可直接用滑鼠點擊觸控。",
                                "Choose how the two DS screens are arranged: stacked, single screen, or automatic 3D screen. Click the bottom screen with the mouse for touch.",
                                "上下2画面、片画面のみ、または3D画面の自動選択を切り替えます。下画面はマウスでタッチ操作できます。"),
        ["disp.swap"] = ("交换主副屏 (F3)", "交換主副螢幕 (F3)", "Swap Top / Bottom (F3)", "上下画面を入れ替え (F3)"),
        ["disp.swap.desc"] = ("在单屏模式下切换上下屏，或在双屏模式下对调上下显示位置。",
                              "在單螢幕模式下切換上下螢幕，或在雙螢幕模式下對調上下顯示位置。",
                              "Swaps which screen is shown in single-screen mode, or swaps top and bottom positions.",
                              "1画面モードで表示する画面を切り替え、2画面モードで上下を入れ替えます。"),
        ["disp.scale"] = ("窗口缩放倍率", "視窗縮放倍率", "Window Scale", "ウィンドウ倍率"),
        ["disp.scale.desc"] = ("设置窗口相对于 NDS 原生分辨率 (256x192) 的整数放大倍数。",
                               "設定視窗相對於 NDS 原生解析度 (256x192) 的整數放大倍數。",
                               "Integer window size multiplier relative to native DS resolution (256x192).",
                               "DSネイティブ解像度 (256x192) に対するウィンドウ倍率を設定します。"),
        ["disp.aspect"] = ("宽屏扩展 (Margins)", "寬螢幕擴展 (Margins)", "Widescreen Margins", "ワイド画面拡張"),
        ["disp.aspect.desc"] = ("在支持的场景中向画面两侧扩展显示更多背景图块（实验性）。",
                                "在支援的場景中向畫面兩側擴展顯示更多背景圖塊（實驗性）。",
                                "Extends background tiles beyond the 4:3 edges in supported scenes (experimental).",
                                "対応シーンで4:3の左右に背景タイルを拡張表示します（実験的）。"),
        ["disp.aspect.4_3"] = ("4:3 (原生)", "4:3 (原生)", "4:3 (Original)", "4:3 (オリジナル)"),
        ["disp.aspect.16_10"] = ("16:10", "16:10", "16:10", "16:10"),
        ["disp.aspect.16_9"] = ("16:9 (宽屏)", "16:9 (寬螢幕)", "16:9 (Widescreen)", "16:9 (ワイド)"),
        ["disp.fullscreen"] = ("无边框全屏 (F11)", "無邊框全螢幕 (F11)", "Borderless Fullscreen (F11)", "ボーダーレス全画面 (F11)"),
        ["disp.fullscreen.desc"] = ("切换无边框全屏显示。游戏中可随时按 F11 切换。",
                                    "切換無邊框全螢幕顯示。遊戲中可隨時按 F11 切換。",
                                    "Toggles borderless fullscreen mode. Press F11 anytime in-game.",
                                    "ボーダーレス全画面表示を切り替えます。ゲーム中は F11 キーでいつでも切替可能です。"),

        // Audio Tab
        ["audio.volume"] = ("主音量", "主音量", "Master Volume", "マスター音量"),
        ["audio.volume.desc"] = ("调整游戏音频输出音量 (0% - 100%)。",
                                 "調整遊戲音訊輸出音量 (0% - 100%)。",
                                 "Adjusts game audio output volume (0% - 100%).",
                                 "ゲームの音声出力音量を調整します (0% - 100%)。"),
        ["audio.mute"] = ("静音 (M)", "靜音 (M)", "Mute Audio (M)", "ミュート (M)"),
        ["audio.mute.desc"] = ("暂时关闭音频输出，保留音量设置。",
                               "暫時關閉音訊輸出，保留音量設定。",
                               "Mutes audio output without changing your volume slider.",
                               "音量設定を保ったまま音声を一時停止します。"),

        // Controls Tab
        ["ctrl.hint"] = ("点击右侧按钮后按下新按键进行绑定（Esc 取消）。下屏支持鼠标左键触控。",
                         "點擊右側按鈕後按下新按鍵進行綁定（Esc 取消）。下螢幕支援滑鼠左鍵觸控。",
                         "Click a button and press any key to rebind (Esc to cancel). Left-click the bottom screen for touch.",
                         "右側のボタンをクリックして新しいキーを押してください（Escでキャンセル）。下画面は左クリックでタッチできます。"),
        ["ctrl.press_key"] = ("请按键...", "請按鍵...", "Press a key...", "キーを押してください..."),
        ["ctrl.up"] = ("上 (Up)", "上 (Up)", "D-Pad Up", "十字キー 上"),
        ["ctrl.down"] = ("下 (Down)", "下 (Down)", "D-Pad Down", "十字キー 下"),
        ["ctrl.left"] = ("左 (Left)", "左 (Left)", "D-Pad Left", "十字キー 左"),
        ["ctrl.right"] = ("右 (Right)", "右 (Right)", "D-Pad Right", "十字キー 右"),
        ["ctrl.a"] = ("A 键", "A 鍵", "Button A", "A ボタン"),
        ["ctrl.b"] = ("B 键", "B 鍵", "Button B", "B ボタン"),
        ["ctrl.x"] = ("X 键", "X 鍵", "Button X", "X ボタン"),
        ["ctrl.y"] = ("Y 键", "Y 鍵", "Button Y", "Y ボタン"),
        ["ctrl.l"] = ("L 键", "L 鍵", "L Trigger", "L ボタン"),
        ["ctrl.r"] = ("R 键", "R 鍵", "R Trigger", "R ボタン"),
        ["ctrl.select"] = ("Select", "Select", "Select", "SELECT"),
        ["ctrl.start"] = ("Start", "Start", "Start", "START"),

        // Language Tab
        ["lang.label"] = ("界面语言", "介面語言", "Interface Language", "表示言語"),
        ["lang.desc"] = ("即时切换菜单、设置界面与提示说明的显示语言。",
                         "即時切換選單、設定介面與提示說明的顯示語言。",
                         "Immediately switches the language of menus, settings, and descriptions.",
                         "メニューや設定画面、説明文の表示言語を即座に切り替えます。"),
    };

    public static string T(string key)
    {
        if (!Strings.TryGetValue(key, out var entry)) return key;
        return Current switch
        {
            AppLanguage.ZhCn => entry.ZhCn,
            AppLanguage.ZhTw => entry.ZhTw,
            AppLanguage.En => entry.En,
            AppLanguage.Ja => entry.Ja,
            _ => entry.ZhCn,
        };
    }
}
