namespace PengchuanTray.VoiceInput.Infrastructure;

/// <summary>
/// 语音输入的浮动指示器（2026-12-07 新增）。
///
/// 存在的理由：用户实测反馈「长按中键后没有任何语音输入的标识，只看到滚动的图标」——
/// 功能其实在录音，但**界面上完全看不出来**，用户只能靠猜。
/// 因此给一个明确的、不抢焦点的悬浮提示：
///   · 录音中：绿色圆点 + 「正在听…」+ 动态点
///   · 识别中：琥珀色 + 「识别中…」
///   · 出字成功：绿色 + 「已输入」并自动消失
///   · 失败：红色 + 一句原因（如「没听到声音」）
///
/// 关键实现约束（都踩过坑）：
///   · **不抢焦点**：ShowWithoutActivation + WS_EX_NOACTIVATE，否则会把用户正在打字的输入框抢走；
///   · **不进任务栏、不进 Alt+Tab**：ShowInTaskbar=false + WS_EX_TOOLWINDOW；
///   · 用定时器做淡出，不用动画 API（托盘是 WinForms，越简单越稳）；
///   · 所有入口都可能从后台线程调用 → 统一 Invoke 回 UI 线程。
/// </summary>
internal sealed class VoiceIndicator : IDisposable
{
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_TOPMOST = 0x00000008;

    private readonly Action<string> _log;
    private readonly SynchronizationContext? _ui;
    private readonly object _gate = new();
    private Form? _form;
    private Label? _text;
    private Label? _dot;
    private System.Windows.Forms.Timer? _hideTimer;
    private System.Windows.Forms.Timer? _dotTimer;
    private int _dotPhase;
    private string _baseText = string.Empty;
    private bool _disposed;

    public VoiceIndicator(Action<string> log)
    {
        _log = log;
        // 在 UI 线程构造：把上下文缓存下来。
        // 后台线程里 SynchronizationContext.Current 是 null，
        // 若在调用点现取，浮层会静默不显示（2026-12-07 实测踩到）。
        _ui = SynchronizationContext.Current;
    }

    /// <summary>显示「正在听…」。可重复调用（幂等）。</summary>
    public void ShowListening()
    {
        Show("正在听", Color.FromArgb(46, 204, 113), autoHide: false, animateDots: true);
    }

    /// <summary>显示「识别中…」。</summary>
    public void ShowDecoding()
    {
        Show("识别中", Color.FromArgb(241, 196, 15), autoHide: false, animateDots: true);
    }

    /// <summary>短暂显示结果（成功/失败），到点自动隐藏。</summary>
    public void ShowResult(bool ok, string message, int holdMs = 1200)
    {
        Show(message, ok ? Color.FromArgb(46, 204, 113) : Color.FromArgb(231, 76, 60),
            autoHide: true, animateDots: false, holdMs);
    }

    public void Hide()
    {
        RunOnUi(() =>
        {
            _hideTimer?.Stop();
            _dotTimer?.Stop();
            _form?.Hide();
        });
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        try
        {
            RunOnUi(() =>
            {
                _hideTimer?.Stop();
                _hideTimer?.Dispose();
                _dotTimer?.Stop();
                _dotTimer?.Dispose();
                _form?.Close();
                _form?.Dispose();
                _form = null;
            });
        }
        catch
        {
            // 退出路径忽略
        }
    }

    private void Show(string text, Color color, bool autoHide, bool animateDots, int holdMs = 0)
    {
        if (_disposed)
        {
            return;
        }
        RunOnUi(() =>
        {
            EnsureForm();
            if (_form is null || _text is null || _dot is null)
            {
                return;
            }

            _baseText = text;
            _dotPhase = 0;
            _dot.ForeColor = color;
            _text.Text = animateDots ? text + "…" : text;
            _text.ForeColor = Color.White;

            // 位置：屏幕底部居中偏上，避开任务栏
            var screen = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
            _form.Location = new Point(
                screen.Left + (screen.Width - _form.Width) / 2,
                screen.Bottom - _form.Height - 80);

            _form.Show();
            _form.TopMost = true;

            _dotTimer?.Stop();
            if (animateDots)
            {
                _dotTimer ??= new System.Windows.Forms.Timer { Interval = 400 };
                _dotTimer.Tick -= OnDotTick;
                _dotTimer.Tick += OnDotTick;
                _dotTimer.Start();
            }

            _hideTimer?.Stop();
            if (autoHide)
            {
                _hideTimer ??= new System.Windows.Forms.Timer();
                _hideTimer.Stop();
                _hideTimer.Interval = Math.Max(300, holdMs);
                _hideTimer.Tick -= OnHideTick;
                _hideTimer.Tick += OnHideTick;
                _hideTimer.Start();
            }
        });
    }

    private void OnDotTick(object? sender, EventArgs e)
    {
        if (_text is null)
        {
            return;
        }
        _dotPhase = (_dotPhase + 1) % 4;
        _text.Text = _baseText + new string('.', _dotPhase);
    }

    private void OnHideTick(object? sender, EventArgs e)
    {
        _hideTimer?.Stop();
        _dotTimer?.Stop();
        _form?.Hide();
    }

    /// <summary>懒建窗口：只有真正用到语音时才创建，正常使用不占资源。</summary>
    private void EnsureForm()
    {
        if (_form is not null)
        {
            return;
        }
        var form = new NoActivateForm
        {
            FormBorderStyle = FormBorderStyle.None,
            ShowInTaskbar = false,
            StartPosition = FormStartPosition.Manual,
            Size = new Size(220, 48),
            BackColor = Color.FromArgb(28, 32, 38),
            Opacity = 0.94,
            TopMost = true,
        };

        var dot = new Label
        {
            Text = "●",
            ForeColor = Color.FromArgb(46, 204, 113),
            Font = new Font("Segoe UI", 14f, FontStyle.Bold),
            AutoSize = false,
            TextAlign = ContentAlignment.MiddleCenter,
            Location = new Point(6, 8),
            Size = new Size(24, 32),
            BackColor = Color.Transparent,
        };
        var text = new Label
        {
            Text = "正在听…",
            ForeColor = Color.White,
            Font = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Regular),
            AutoSize = false,
            TextAlign = ContentAlignment.MiddleLeft,
            Location = new Point(32, 8),
            Size = new Size(182, 32),
            BackColor = Color.Transparent,
        };
        form.Controls.Add(dot);
        form.Controls.Add(text);

        // 圆角：用 Region 裁一下，观感比直角好很多
        try
        {
            var path = new System.Drawing.Drawing2D.GraphicsPath();
            const int r = 12;
            var w = form.Width;
            var h = form.Height;
            path.AddArc(0, 0, r, r, 180, 90);
            path.AddArc(w - r, 0, r, r, 270, 90);
            path.AddArc(w - r, h - r, r, r, 0, 90);
            path.AddArc(0, h - r, r, r, 90, 90);
            path.CloseFigure();
            form.Region = new Region(path);
        }
        catch
        {
            // 圆角失败就用直角，不影响功能
        }

        form.HandleCreated += (_, _) =>
        {
            // 不激活 + 不进 Alt+Tab
            try
            {
                var ex = GetWindowLong(form.Handle, GWL_EXSTYLE);
                SetWindowLong(form.Handle, GWL_EXSTYLE,
                    ex | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST);
            }
            catch (Exception err)
            {
                _log($"指示器设置窗口样式失败：{err.GetType().Name}");
            }
        };

        _form = form;
        _dot = dot;
        _text = text;
    }

    /// <summary>统一切回 UI 线程；已在 UI 线程则直接执行。</summary>
    private void RunOnUi(Action action)
    {
        // 优先当前上下文（若调用方本身就在 UI 线程），否则用构造时缓存的
        var ctx = SynchronizationContext.Current ?? _ui;
        if (ctx is null)
        {
            // 完全没有 UI 上下文（自检模式）：静默跳过，不抛异常
            return;
        }
        ctx.Post(_ => action(), null);
    }

    private const int GWL_EXSTYLE = -20;

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
}

/// <summary>
/// 不抢焦点的窗体：ShowWithoutActivation 是 protected，只能用子类重写。
/// 这是「浮层出现时不能把用户正在打字的输入框切走」的关键。
/// </summary>
internal sealed class NoActivateForm : Form
{
    protected override bool ShowWithoutActivation => true;
}