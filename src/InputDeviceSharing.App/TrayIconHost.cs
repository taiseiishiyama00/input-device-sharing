using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using InputDeviceSharing.Protocol;
using WinForms = System.Windows.Forms;

namespace InputDeviceSharing.App;

/// <summary>
/// Windows タスクトレイ常駐アイコンと右クリックメニューを管理する。
/// 状態（停止・待機/再接続・ローカル接続・リモート操作中）に応じてバッジ色付きアイコンを動的に切り替える。
/// </summary>
public sealed class TrayIconHost : IDisposable
{
    private readonly WinForms.NotifyIcon _notifyIcon;
    private readonly WinForms.ToolStripMenuItem _statusItem;
    private readonly WinForms.ToolStripMenuItem _sharingToggleItem;
    private readonly WinForms.ToolStripMenuItem _audioPinMenu;
    private readonly WinForms.ToolStripMenuItem _pinFollowItem;
    private readonly WinForms.ToolStripMenuItem _pinHostItem;
    private readonly WinForms.ToolStripMenuItem _pinClientItem;

    private Icon? _currentIcon;
    private int _disposed;

    public event Action? OpenSettingsRequested;
    public event Action<bool>? SharingToggled;
    public event Action<AudioRoutingMode>? AudioModeChanged;
    public event Action? EmergencyReturnRequested;
    public event Action? ExitRequested;

    public TrayIconHost()
    {
        var menu = new WinForms.ContextMenuStrip();

        _statusItem = new WinForms.ToolStripMenuItem("停止中") { Enabled = false };
        var openItem = new WinForms.ToolStripMenuItem("設定画面を開く", null, (_, _) => OpenSettingsRequested?.Invoke())
        {
            Font = new Font(menu.Font, FontStyle.Bold),
        };

        _sharingToggleItem = new WinForms.ToolStripMenuItem("共有を有効にする")
        {
            CheckOnClick = false,
        };
        _sharingToggleItem.Click += (_, _) => SharingToggled?.Invoke(!_sharingToggleItem.Checked);

        _pinFollowItem = new WinForms.ToolStripMenuItem("カーソルに追従", null, (_, _) => AudioModeChanged?.Invoke(AudioRoutingMode.FollowCursor));
        _pinHostItem = new WinForms.ToolStripMenuItem("親 PC に固定（ミュート）", null, (_, _) => AudioModeChanged?.Invoke(AudioRoutingMode.PinToHost));
        _pinClientItem = new WinForms.ToolStripMenuItem("子 PC に固定（常時送信）", null, (_, _) => AudioModeChanged?.Invoke(AudioRoutingMode.PinToClient));

        _audioPinMenu = new WinForms.ToolStripMenuItem("マイク出力先（ピン留め）");
        _audioPinMenu.DropDownItems.AddRange([_pinFollowItem, _pinHostItem, _pinClientItem]);

        var emergencyItem = new WinForms.ToolStripMenuItem("緊急復帰（ローカル操作に戻す）", null, (_, _) => EmergencyReturnRequested?.Invoke());
        var exitItem = new WinForms.ToolStripMenuItem("終了", null, (_, _) => ExitRequested?.Invoke());

        menu.Items.Add(_statusItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(openItem);
        menu.Items.Add(_sharingToggleItem);
        menu.Items.Add(_audioPinMenu);
        menu.Items.Add(emergencyItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(exitItem);

        _currentIcon = CreateTrayIcon(SupervisorState.Disabled);

        _notifyIcon = new WinForms.NotifyIcon
        {
            Icon = _currentIcon,
            Text = "Input Device Sharing",
            ContextMenuStrip = menu,
            Visible = true,
        };

        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == WinForms.MouseButtons.Left)
            {
                OpenSettingsRequested?.Invoke();
            }
        };
        _notifyIcon.DoubleClick += (_, _) => OpenSettingsRequested?.Invoke();
    }

    public void UpdateState(
        SupervisorState state,
        string statusText,
        bool sharingEnabled,
        bool isHostRole,
        AudioRoutingMode audioMode)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _statusItem.Text = Truncate(statusText, 64);
        _sharingToggleItem.Checked = sharingEnabled;
        _audioPinMenu.Visible = isHostRole;
        _pinFollowItem.Checked = audioMode == AudioRoutingMode.FollowCursor;
        _pinHostItem.Checked = audioMode == AudioRoutingMode.PinToHost;
        _pinClientItem.Checked = audioMode == AudioRoutingMode.PinToClient;

        string tooltip = $"Input Device Sharing - {statusText}";
        _notifyIcon.Text = Truncate(tooltip, 63);

        var nextIcon = CreateTrayIcon(state);
        var prevIcon = _currentIcon;
        _currentIcon = nextIcon;
        _notifyIcon.Icon = nextIcon;
        prevIcon?.Dispose();
    }

    public void ShowTrayHintBalloon(string title, string message)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _notifyIcon.ShowBalloonTip(2500, title, message, WinForms.ToolTipIcon.Info);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _currentIcon?.Dispose();
        _currentIcon = null;
    }

    private static Icon CreateTrayIcon(SupervisorState state)
    {
        const int sz = 32;
        using var bmp = new Bitmap(sz, sz, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        using var bgPath = CreateRoundedRect(new RectangleF(1.5f, 1.5f, sz - 3f, sz - 3f), 7f);
        using var bgBrush = new LinearGradientBrush(
            new PointF(0, 0),
            new PointF(sz, sz),
            Color.FromArgb(255, 37, 99, 235),
            Color.FromArgb(255, 79, 70, 229));
        g.FillPath(bgBrush, bgPath);

        using var whitePen = new Pen(Color.White, 2f) { LineJoin = LineJoin.Round };
        g.DrawRectangle(whitePen, 5f, 8f, 8.5f, 9.5f);
        g.DrawRectangle(whitePen, 18.5f, 8f, 8.5f, 9.5f);

        using var bridgePen = new Pen(Color.FromArgb(255, 56, 189, 248), 2.3f)
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
        };
        g.DrawLine(bridgePen, 11f, 12.8f, 21f, 12.8f);

        // 右下ステータスバッジ
        Color badgeColor = state switch
        {
            SupervisorState.ConnectedLocal => Color.FromArgb(255, 34, 197, 94),   // 緑: 接続済
            SupervisorState.ConnectedRemote => Color.FromArgb(255, 56, 189, 248), // 水色: リモート操作中
            SupervisorState.Listening or SupervisorState.Connecting or SupervisorState.Reconnecting
                => Color.FromArgb(255, 245, 158, 11),                              // 黄: 待機/再接続中
            _ => Color.FromArgb(255, 148, 163, 184),                               // 灰: 停止中
        };

        using var outlineBrush = new SolidBrush(Color.FromArgb(255, 15, 23, 42));
        using var badgeBrush = new SolidBrush(badgeColor);
        g.FillEllipse(outlineBrush, 18.5f, 18.5f, 12.5f, 12.5f);
        g.FillEllipse(badgeBrush, 20.5f, 20.5f, 8.5f, 8.5f);

        nint hIcon = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            _ = DestroyIcon(hIcon);
        }
    }

    private static GraphicsPath CreateRoundedRect(RectangleF bounds, float radius)
    {
        float d = radius * 2f;
        var path = new GraphicsPath();
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..(maxLength - 1)] + "…";

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint hIcon);
}
