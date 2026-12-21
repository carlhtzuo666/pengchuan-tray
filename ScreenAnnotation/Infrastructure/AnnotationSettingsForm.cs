using System.Drawing;
using System.Windows.Forms;

namespace PengchuanTray.ScreenAnnotation.Infrastructure;

/// <summary>
/// 屏幕批注设置窗口（UI 规范 v1 §⑦·设置）：全局热键、保存位置、自动清理、语音写说明。
/// 保存即写入 settings.json 并通过 onSaved 回调让宿主应用（重注册热键等）。
/// </summary>
internal sealed class AnnotationSettingsForm : Form
{
    private const int W = 520;
    private const int H = 470;

    private readonly AppSettings _settings;
    private readonly Action _onSaved;
    private readonly Action<string> _onOpenFolder;
    private readonly Action? _onOpenMaterials;
    private readonly Font _font = AnnotationTheme.PixelFont(AnnotationTheme.FontUi, 13f);
    private readonly Font _fontSmall = AnnotationTheme.PixelFont(AnnotationTheme.FontUi, 12f);
    private readonly Font _fontHint = AnnotationTheme.PixelFont(AnnotationTheme.FontUi, 11f);
    private readonly Font _fontTitle = AnnotationTheme.PixelFont(AnnotationTheme.FontUi, 14f, FontStyle.Bold);

    private readonly TextBox _hotkeyBox = new();
    private readonly TextBox _dirBox = new();
    private readonly ComboBox _cleanBox = new();
    private readonly CheckBox _voiceBox = new();
    private readonly Label _errorLabel = new();

    public AnnotationSettingsForm(AppSettings settings, Action onSaved, Action<string> onOpenFolder, Action? onOpenMaterials = null)
    {
        _settings = settings;
        _onSaved = onSaved;
        _onOpenFolder = onOpenFolder;
        _onOpenMaterials = onOpenMaterials;

        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        ShowInTaskbar = false;
        Text = "屏幕批注设置";
        BackColor = Color.FromArgb(247, 249, 252);
        ClientSize = new Size(W, H);
        KeyPreview = true;

        BuildUi();
        LoadFromSettings();
    }

    private void BuildUi()
    {
        var title = new Label { Text = "屏幕批注", Font = _fontTitle, ForeColor = Color.FromArgb(30, 36, 44), AutoSize = true, Location = new Point(22, 16) };
        Controls.Add(title);
        var sub = new Label { Text = "FR-61 · 批注结果只保存在本机，不前台上传", Font = _fontSmall, ForeColor = Color.FromArgb(110, 122, 138), AutoSize = true, Location = new Point(22, 42) };
        Controls.Add(sub);

        // ── 截图与批注 ──
        var g1 = Group("截图与批注", 66, 190);
        Controls.Add(g1);
        Controls.Add(new Label { Text = "全局热键", Font = _font, ForeColor = Color.FromArgb(30, 36, 44), AutoSize = true, Location = new Point(36, 96) });
        _hotkeyBox.Font = AnnotationTheme.PixelFont(AnnotationTheme.FontUi, 13f);
        _hotkeyBox.Location = new Point(150, 92);
        _hotkeyBox.Size = new Size(200, 28);
        Controls.Add(_hotkeyBox);
        Controls.Add(new Label { Text = "按下热键直接全屏截图并进入批注（如 Ctrl+Alt+S；需至少带一个 Ctrl/Alt/Shift/Win 修饰键）", Font = _fontHint, ForeColor = Color.FromArgb(110, 122, 138), AutoSize = true, Location = new Point(36, 126) });

        Controls.Add(new Label { Text = "保存位置", Font = _font, ForeColor = Color.FromArgb(30, 36, 44), AutoSize = true, Location = new Point(36, 156) });
        _dirBox.Font = AnnotationTheme.PixelFont(AnnotationTheme.FontUi, 13f);
        _dirBox.Location = new Point(150, 152);
        _dirBox.Size = new Size(230, 28);
        Controls.Add(_dirBox);
        var browse = new Button { Text = "选择…", Font = _fontSmall, Location = new Point(388, 151), Size = new Size(96, 30), FlatStyle = FlatStyle.Flat, BackColor = Color.White };
        browse.FlatAppearance.BorderColor = Color.FromArgb(208, 216, 226);
        browse.Click += (_, _) => BrowseFolder();
        Controls.Add(browse);

        Controls.Add(new Label { Text = "自动清理", Font = _font, ForeColor = Color.FromArgb(30, 36, 44), AutoSize = true, Location = new Point(36, 204) });
        _cleanBox.DropDownStyle = ComboBoxStyle.DropDownList;
        _cleanBox.Font = AnnotationTheme.PixelFont(AnnotationTheme.FontUi, 13f);
        _cleanBox.Items.AddRange(new object[] { "不自动清理", "保留最近 7 天", "保留最近 30 天" });
        _cleanBox.Location = new Point(150, 200);
        _cleanBox.Size = new Size(200, 30);
        Controls.Add(_cleanBox);
        Controls.Add(new Label { Text = "开启后每次保存截图自动删除早于保留期的素材", Font = _fontSmall, ForeColor = Color.FromArgb(110, 122, 138), AutoSize = true, Location = new Point(36, 232) });

        // ── 语音写说明 ──
        var g2 = Group("语音写说明（实验）", 270, 92);
        Controls.Add(g2);
        _voiceBox.Text = "批注会话期间，语音转写写入当前选中标记的说明";
        _voiceBox.Font = _font;
        _voiceBox.AutoSize = true;
        _voiceBox.Location = new Point(36, 300);
        Controls.Add(_voiceBox);
        Controls.Add(new Label { Text = "会话外语音注入行为不变；可在工具条点麦克风按住说话，或沿用 F8 / 中键手势说话", Font = _fontSmall, ForeColor = Color.FromArgb(110, 122, 138), AutoSize = true, Location = new Point(36, 330) });

        _errorLabel.Font = _fontSmall;
        _errorLabel.ForeColor = AnnotationTheme.Red;
        _errorLabel.AutoSize = true;
        _errorLabel.Location = new Point(24, 374);
        Controls.Add(_errorLabel);

        // 素材入口（UI 规范 v2）：底部文字按钮，样式与取消/保存一致
        var materials = new Button { Text = "打开批注素材…", Font = _font, Location = new Point(22, 408), Size = new Size(150, 34), FlatStyle = FlatStyle.Flat, BackColor = Color.White, ForeColor = Color.FromArgb(60, 70, 84) };
        materials.FlatAppearance.BorderColor = Color.FromArgb(208, 216, 226);
        materials.Click += (_, _) => _onOpenMaterials?.Invoke();
        Controls.Add(materials);

        var save = new Button { Text = "保存", Font = _font, Location = new Point(W - 122, 408), Size = new Size(96, 34), FlatStyle = FlatStyle.Flat, BackColor = AnnotationTheme.Green, ForeColor = Color.White };
        save.FlatAppearance.BorderSize = 0;
        save.Click += (_, _) => TrySave();
        Controls.Add(save);
        var cancel = new Button { Text = "取消", Font = _font, Location = new Point(W - 224, 408), Size = new Size(92, 34), FlatStyle = FlatStyle.Flat, BackColor = Color.White, ForeColor = Color.FromArgb(60, 70, 84) };
        cancel.FlatAppearance.BorderColor = Color.FromArgb(208, 216, 226);
        cancel.Click += (_, _) => Close();
        Controls.Add(cancel);

        AcceptButton = save;
        CancelButton = cancel;

        // WinForms 后加入的控件 Z 序更低：分组框先加入会盖住其上的输入控件，沉底后字段才可见
        g1.SendToBack();
        g2.SendToBack();
    }

    /// <summary>分组框（带标题的细线边框）。</summary>
    private GroupBox Group(string text, int y, int height) => new()
    {
        Text = text,
        Font = AnnotationTheme.PixelFont(AnnotationTheme.FontUi, 12f, FontStyle.Bold),
        ForeColor = Color.FromArgb(70, 82, 98),
        Location = new Point(22, y),
        Size = new Size(W - 44, height)
    };

    private void LoadFromSettings()
    {
        _hotkeyBox.Text = string.IsNullOrWhiteSpace(_settings.ScreenAnnotationHotkey) ? "Ctrl+Alt+S" : _settings.ScreenAnnotationHotkey;
        _dirBox.Text = _settings.ResolvedScreenAnnotationDir;
        _cleanBox.SelectedIndex = _settings.ScreenAnnotationAutoCleanDays switch { 7 => 1, 30 => 2, _ => 0 };
        _voiceBox.Checked = _settings.ScreenAnnotationVoiceNoteEnabled;
    }

    private void BrowseFolder()
    {
        using var dialog = new FolderBrowserDialog { Description = "选择批注素材保存位置", SelectedPath = Directory.Exists(_dirBox.Text) ? _dirBox.Text : _settings.ResolvedScreenAnnotationDir, UseDescriptionForTitle = true };
        if (dialog.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.SelectedPath))
        {
            _dirBox.Text = dialog.SelectedPath;
        }
    }

    private void TrySave()
    {
        var normalized = GlobalHotkey.Normalize(_hotkeyBox.Text);
        if (normalized is null)
        {
            _errorLabel.Text = "热键格式无效：请写成 Ctrl+Alt+S 这样的组合（至少带一个修饰键）";
            return;
        }
        var dir = _dirBox.Text.Trim();
        if (dir.Length == 0)
        {
            _errorLabel.Text = "保存位置不能为空";
            return;
        }
        try
        {
            Directory.CreateDirectory(dir);
        }
        catch
        {
            _errorLabel.Text = "保存位置无法创建，请换一个目录";
            return;
        }
        _settings.ScreenAnnotationHotkey = normalized;
        _settings.ScreenAnnotationSaveDir = dir;
        _settings.ScreenAnnotationAutoCleanDays = _cleanBox.SelectedIndex switch { 1 => 7, 2 => 30, _ => 0 };
        _settings.ScreenAnnotationVoiceNoteEnabled = _voiceBox.Checked;
        _settings.Save();
        _onSaved();
        Close();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Escape)
        {
            Close();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _font.Dispose();
            _fontSmall.Dispose();
            _fontHint.Dispose();
            _fontTitle.Dispose();
        }
        base.Dispose(disposing);
    }
}
