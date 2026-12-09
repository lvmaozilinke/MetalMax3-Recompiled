using System.Drawing;
using System.Windows.Forms;
using NTRModern;

namespace MetalMax3;

internal sealed class SettingsForm : Form
{
    private readonly HostSettings _working;
    private readonly Action<HostSettings> _onApply;

    private TabControl _tabs = null!;
    private TabPage _tabDisplay = null!;
    private TabPage _tabAudio = null!;
    private TabPage _tabControls = null!;
    private TabPage _tabLanguage = null!;

    private ComboBox _cbLayout = null!;
    private CheckBox _chkSwap = null!;
    private ComboBox _cbScale = null!;
    private ComboBox _cbMargin = null!;
    private CheckBox _chkFullscreen = null!;

    private TrackBar _tbVolume = null!;
    private Label _lblVolumeVal = null!;
    private CheckBox _chkMute = null!;

    private ComboBox _cbLanguage = null!;
    private Label _lblDesc = null!;

    private Button _btnDefaults = null!;
    private Button _btnOk = null!;
    private Button _btnCancel = null!;
    private Button _btnApply = null!;

    private readonly Dictionary<Buttons, Button> _bindButtons = new();
    private readonly Dictionary<Buttons, Label> _bindLabels = new();
    private Buttons? _capturingBtn;

    private Label _lblLayout = null!, _lblScale = null!, _lblMargin = null!, _lblVolume = null!, _lblCtrlHint = null!, _lblLang = null!;
    private bool _suppressEvents;

    public SettingsForm(HostSettings current, Action<HostSettings> onApply)
    {
        _working = current.Clone();
        _onApply = onApply;

        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(560, 470);
        Font = new Font("Segoe UI", 9.5f);
        KeyPreview = true;

        BuildUi();
        LoadValues();
        ApplyLocalization();
    }

    private void BuildUi()
    {
        _tabs = new TabControl { Location = new Point(12, 12), Size = new Size(536, 336) };
        _tabDisplay = new TabPage();
        _tabAudio = new TabPage();
        _tabControls = new TabPage();
        _tabLanguage = new TabPage();
        _tabs.TabPages.AddRange([_tabDisplay, _tabAudio, _tabControls, _tabLanguage]);

        // Display tab
        _lblLayout = new Label { Location = new Point(18, 24), Size = new Size(170, 24), TextAlign = ContentAlignment.MiddleLeft };
        _cbLayout = new ComboBox { Location = new Point(195, 24), Size = new Size(300, 26), DropDownStyle = ComboBoxStyle.DropDownList };
        _cbLayout.SelectedIndexChanged += (_, _) => { if (!_suppressEvents) _working.Layout = (ScreenLayoutMode)_cbLayout.SelectedIndex; };
        AttachDesc(_cbLayout, "disp.layout.desc");

        _chkSwap = new CheckBox { Location = new Point(195, 64), Size = new Size(300, 24) };
        _chkSwap.CheckedChanged += (_, _) => { if (!_suppressEvents) _working.SwapScreens = _chkSwap.Checked; };
        AttachDesc(_chkSwap, "disp.swap.desc");

        _lblScale = new Label { Location = new Point(18, 102), Size = new Size(170, 24), TextAlign = ContentAlignment.MiddleLeft };
        _cbScale = new ComboBox { Location = new Point(195, 102), Size = new Size(300, 26), DropDownStyle = ComboBoxStyle.DropDownList };
        _cbScale.Items.AddRange(["1x (256x192)", "2x (512x384)", "3x (768x576)", "4x (1024x768)"]);
        _cbScale.SelectedIndexChanged += (_, _) => { if (!_suppressEvents) _working.Scale = _cbScale.SelectedIndex + 1; };
        AttachDesc(_cbScale, "disp.scale.desc");

        _lblMargin = new Label { Location = new Point(18, 142), Size = new Size(170, 24), TextAlign = ContentAlignment.MiddleLeft };
        _cbMargin = new ComboBox { Location = new Point(195, 142), Size = new Size(300, 26), DropDownStyle = ComboBoxStyle.DropDownList };
        _cbMargin.SelectedIndexChanged += (_, _) =>
        {
            if (_suppressEvents) return;
            _working.MarginWidth = _cbMargin.SelectedIndex switch { 1 => 26, 2 => 43, _ => 0 };
        };
        AttachDesc(_cbMargin, "disp.aspect.desc");

        _chkFullscreen = new CheckBox { Location = new Point(195, 182), Size = new Size(300, 24) };
        _chkFullscreen.CheckedChanged += (_, _) => { if (!_suppressEvents) _working.Fullscreen = _chkFullscreen.Checked; };
        AttachDesc(_chkFullscreen, "disp.fullscreen.desc");

        _tabDisplay.Controls.AddRange([_lblLayout, _cbLayout, _chkSwap, _lblScale, _cbScale, _lblMargin, _cbMargin, _chkFullscreen]);

        // Audio tab
        _lblVolume = new Label { Location = new Point(18, 28), Size = new Size(150, 24), TextAlign = ContentAlignment.MiddleLeft };
        _tbVolume = new TrackBar { Location = new Point(175, 24), Size = new Size(260, 45), Minimum = 0, Maximum = 100, TickFrequency = 10 };
        _lblVolumeVal = new Label { Location = new Point(445, 28), Size = new Size(60, 24), TextAlign = ContentAlignment.MiddleLeft };
        _tbVolume.ValueChanged += (_, _) =>
        {
            _lblVolumeVal.Text = $"{_tbVolume.Value}%";
            if (!_suppressEvents) _working.Volume = _tbVolume.Value;
        };
        AttachDesc(_tbVolume, "audio.volume.desc");

        _chkMute = new CheckBox { Location = new Point(180, 82), Size = new Size(300, 24) };
        _chkMute.CheckedChanged += (_, _) => { if (!_suppressEvents) _working.Muted = _chkMute.Checked; };
        AttachDesc(_chkMute, "audio.mute.desc");

        _tabAudio.Controls.AddRange([_lblVolume, _tbVolume, _lblVolumeVal, _chkMute]);

        // Controls tab
        _lblCtrlHint = new Label { Location = new Point(14, 12), Size = new Size(500, 34) };
        _tabControls.Controls.Add(_lblCtrlHint);

        Buttons[] order =
        [
            Buttons.Up, Buttons.Down, Buttons.Left, Buttons.Right,
            Buttons.A, Buttons.B, Buttons.X, Buttons.Y,
            Buttons.L, Buttons.R, Buttons.Select, Buttons.Start,
        ];
        for (int i = 0; i < order.Length; i++)
        {
            Buttons btn = order[i];
            int col = i / 6;
            int row = i % 6;
            int x = 18 + col * 256;
            int y = 54 + row * 38;

            var lbl = new Label { Location = new Point(x, y), Size = new Size(115, 26), TextAlign = ContentAlignment.MiddleLeft };
            var b = new Button { Location = new Point(x + 120, y), Size = new Size(110, 28) };
            b.Click += (_, _) => StartCapture(btn);
            AttachDesc(b, "ctrl.hint");
            _bindLabels[btn] = lbl;
            _bindButtons[btn] = b;
            _tabControls.Controls.Add(lbl);
            _tabControls.Controls.Add(b);
        }

        // Language tab
        _lblLang = new Label { Location = new Point(18, 28), Size = new Size(170, 24), TextAlign = ContentAlignment.MiddleLeft };
        _cbLanguage = new ComboBox { Location = new Point(195, 28), Size = new Size(300, 26), DropDownStyle = ComboBoxStyle.DropDownList };
        _cbLanguage.Items.AddRange(["简体中文 (Simplified Chinese)", "繁體中文 (Traditional Chinese)", "English", "日本語 (Japanese)"]);
        _cbLanguage.SelectedIndexChanged += (_, _) =>
        {
            if (_suppressEvents) return;
            _working.Language = (AppLanguage)_cbLanguage.SelectedIndex;
            I18n.Current = _working.Language;
            ApplyLocalization();
            LoadValues();
        };
        AttachDesc(_cbLanguage, "lang.desc");
        _tabLanguage.Controls.AddRange([_lblLang, _cbLanguage]);

        // Description box (FFCCEOT-Recomp style)
        var descBox = new GroupBox { Location = new Point(12, 354), Size = new Size(536, 62) };
        _lblDesc = new Label { Location = new Point(10, 14), Size = new Size(516, 42) };
        descBox.Controls.Add(_lblDesc);

        // Bottom buttons
        _btnDefaults = new Button { Location = new Point(12, 428), Size = new Size(125, 30) };
        _btnDefaults.Click += (_, _) =>
        {
            var lang = _working.Language;
            _working.CopyFrom(new HostSettings { Language = lang });
            LoadValues();
        };

        _btnOk = new Button { Location = new Point(290, 428), Size = new Size(80, 30) };
        _btnOk.Click += (_, _) => { _onApply(_working.Clone()); DialogResult = DialogResult.OK; Close(); };

        _btnCancel = new Button { Location = new Point(378, 428), Size = new Size(80, 30) };
        _btnCancel.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };

        _btnApply = new Button { Location = new Point(466, 428), Size = new Size(82, 30) };
        _btnApply.Click += (_, _) => _onApply(_working.Clone());

        Controls.AddRange([_tabs, descBox, _btnDefaults, _btnOk, _btnCancel, _btnApply]);
    }

    private void AttachDesc(Control c, string descKey)
    {
        c.MouseEnter += (_, _) => _lblDesc.Text = I18n.T(descKey);
        c.GotFocus += (_, _) => _lblDesc.Text = I18n.T(descKey);
    }

    private void StartCapture(Buttons btn)
    {
        _capturingBtn = btn;
        foreach (var kv in _bindButtons)
        {
            kv.Value.Text = kv.Key == btn ? I18n.T("ctrl.press_key") : HostSettings.KeyName(_working.KeyBindings[kv.Key]);
        }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (_capturingBtn is { } target)
        {
            Keys keyOnly = keyData & Keys.KeyCode;
            if (keyOnly != Keys.Escape && keyOnly != Keys.None)
            {
                _working.KeyBindings[target] = (int)keyOnly;
            }
            _capturingBtn = null;
            RefreshKeyLabels();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private void LoadValues()
    {
        _suppressEvents = true;
        _cbLayout.Items.Clear();
        _cbLayout.Items.AddRange([I18n.T("menu.view.stacked"), I18n.T("menu.view.top"), I18n.T("menu.view.bottom"), I18n.T("menu.view.auto")]);
        _cbLayout.SelectedIndex = (int)_working.Layout;

        _chkSwap.Checked = _working.SwapScreens;
        _cbScale.SelectedIndex = Math.Clamp(_working.Scale - 1, 0, 3);

        _cbMargin.Items.Clear();
        _cbMargin.Items.AddRange([I18n.T("disp.aspect.4_3"), I18n.T("disp.aspect.16_10"), I18n.T("disp.aspect.16_9")]);
        _cbMargin.SelectedIndex = _working.MarginWidth switch { 26 => 1, >= 40 => 2, _ => 0 };

        _chkFullscreen.Checked = _working.Fullscreen;
        _tbVolume.Value = _working.Volume;
        _lblVolumeVal.Text = $"{_working.Volume}%";
        _chkMute.Checked = _working.Muted;
        _cbLanguage.SelectedIndex = (int)_working.Language;
        RefreshKeyLabels();
        _suppressEvents = false;
    }

    private void RefreshKeyLabels()
    {
        foreach (var kv in _bindButtons)
        {
            kv.Value.Text = HostSettings.KeyName(_working.KeyBindings[kv.Key]);
        }
    }

    private void ApplyLocalization()
    {
        Text = I18n.T("settings.title");
        _tabDisplay.Text = I18n.T("tab.display");
        _tabAudio.Text = I18n.T("tab.audio");
        _tabControls.Text = I18n.T("tab.controls");
        _tabLanguage.Text = I18n.T("tab.language");

        _lblLayout.Text = I18n.T("disp.layout");
        _chkSwap.Text = I18n.T("disp.swap");
        _lblScale.Text = I18n.T("disp.scale");
        _lblMargin.Text = I18n.T("disp.aspect");
        _chkFullscreen.Text = I18n.T("disp.fullscreen");

        _lblVolume.Text = I18n.T("audio.volume");
        _chkMute.Text = I18n.T("audio.mute");

        _lblCtrlHint.Text = I18n.T("ctrl.hint");
        foreach (var kv in _bindLabels)
        {
            kv.Value.Text = I18n.T($"ctrl.{kv.Key.ToString().ToLowerInvariant()}");
        }

        _lblLang.Text = I18n.T("lang.label");
        _btnDefaults.Text = I18n.T("settings.defaults");
        _btnOk.Text = I18n.T("settings.ok");
        _btnCancel.Text = I18n.T("settings.cancel");
        _btnApply.Text = I18n.T("settings.apply");
        _lblDesc.Text = I18n.T("disp.layout.desc");
    }
}
