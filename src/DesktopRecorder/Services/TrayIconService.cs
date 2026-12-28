using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using DesktopRecorder.Encoding;
using Forms = System.Windows.Forms;

namespace DesktopRecorder.Services;

/// <summary>
/// Manages the Windows System Tray (NotifyIcon) for background recording, live status icon indicators, and quick tray menu controls.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(nint hIcon);

    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly Forms.ToolStripMenuItem _showHideItem;
    private readonly Forms.ToolStripMenuItem _startStopItem;
    private readonly Forms.ToolStripMenuItem _pauseResumeItem;
    private readonly Forms.ToolStripMenuItem _openFolderItem;
    private readonly Forms.ToolStripMenuItem _exitItem;

    private readonly Icon _idleIcon;
    private readonly Icon _recordingIcon;
    private readonly Icon _pausedIcon;
    private bool _hasShownTrayHint;
    private bool _disposed;

    public event Action? ShowWindowRequested;
    public event Action? StartStopRequested;
    public event Action? PauseResumeRequested;
    public event Action? OpenOutputFolderRequested;
    public event Action? ExitApplicationRequested;

    public Icon WindowAppIcon => _idleIcon;

    public TrayIconService()
    {
        _idleIcon = CreateBadgeIcon(Color.FromArgb(20, 17, 21), Color.FromArgb(138, 104, 216), BadgeGlyph.IdleRing);
        _recordingIcon = CreateBadgeIcon(Color.FromArgb(48, 16, 20), Color.FromArgb(248, 113, 113), BadgeGlyph.RecordDot);
        _pausedIcon = CreateBadgeIcon(Color.FromArgb(54, 30, 8), Color.FromArgb(245, 158, 11), BadgeGlyph.PauseBars);

        var menu = new Forms.ContextMenuStrip();
        _showHideItem = new Forms.ToolStripMenuItem("Open Recorder Window", null, (_, _) => ShowWindowRequested?.Invoke())
        {
            Font = new Font(menu.Font, FontStyle.Bold)
        };
        _startStopItem = new Forms.ToolStripMenuItem("Start Recording", null, (_, _) => StartStopRequested?.Invoke());
        _pauseResumeItem = new Forms.ToolStripMenuItem("Pause Recording", null, (_, _) => PauseResumeRequested?.Invoke())
        {
            Enabled = false
        };
        _openFolderItem = new Forms.ToolStripMenuItem("Open Recordings Folder", null, (_, _) => OpenOutputFolderRequested?.Invoke());
        _exitItem = new Forms.ToolStripMenuItem("Exit Obinyx LiteCapture", null, (_, _) => ExitApplicationRequested?.Invoke());

        menu.Items.Add(_showHideItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(_startStopItem);
        menu.Items.Add(_pauseResumeItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(_openFolderItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(_exitItem);

        _notifyIcon = new Forms.NotifyIcon
        {
            Icon = _idleIcon,
            Text = "Obinyx LiteCapture — Ready",
            ContextMenuStrip = menu,
            Visible = true
        };

        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
            {
                ShowWindowRequested?.Invoke();
            }
        };
        _notifyIcon.BalloonTipClicked += (_, _) => ShowWindowRequested?.Invoke();
    }

    public void UpdateState(RecorderState state, TimeSpan elapsed)
    {
        if (_disposed)
        {
            return;
        }

        string timeText = elapsed.ToString(@"hh\:mm\:ss");

        switch (state)
        {
            case RecorderState.Recording:
                _notifyIcon.Icon = _recordingIcon;
                _notifyIcon.Text = TruncateTooltip($"Recording ({timeText}) — Obinyx LiteCapture");
                _startStopItem.Text = "Stop && Save Recording";
                _startStopItem.Enabled = true;
                _pauseResumeItem.Text = "Pause Recording";
                _pauseResumeItem.Enabled = true;
                break;

            case RecorderState.Paused:
                _notifyIcon.Icon = _pausedIcon;
                _notifyIcon.Text = TruncateTooltip($"Paused ({timeText}) — Obinyx LiteCapture");
                _startStopItem.Text = "Stop && Save Recording";
                _startStopItem.Enabled = true;
                _pauseResumeItem.Text = "Resume Recording";
                _pauseResumeItem.Enabled = true;
                break;

            case RecorderState.Stopping:
                _notifyIcon.Icon = _idleIcon;
                _notifyIcon.Text = "Saving recording — Obinyx LiteCapture";
                _startStopItem.Enabled = false;
                _pauseResumeItem.Enabled = false;
                break;

            case RecorderState.Idle:
            default:
                _notifyIcon.Icon = _idleIcon;
                _notifyIcon.Text = "Obinyx LiteCapture — Ready";
                _startStopItem.Text = "Start Recording";
                _startStopItem.Enabled = true;
                _pauseResumeItem.Text = "Pause Recording";
                _pauseResumeItem.Enabled = false;
                break;
        }
    }

    public void ShowMinimizedHintOnce(string startStopKey)
    {
        if (_hasShownTrayHint || _disposed)
        {
            return;
        }
        _hasShownTrayHint = true;

        _notifyIcon.ShowBalloonTip(
            2500,
            "Obinyx LiteCapture — Running in Background",
            $"LiteCapture is active in the system tray. Press {startStopKey} anytime to start or stop recording.",
            Forms.ToolTipIcon.Info);
    }

    public void ShowNotification(string title, string message)
    {
        if (_disposed)
        {
            return;
        }
        _notifyIcon.ShowBalloonTip(3000, title, message, Forms.ToolTipIcon.Info);
    }

    public void ShowErrorNotification(string title, string message)
    {
        if (_disposed)
        {
            return;
        }
        _notifyIcon.ShowBalloonTip(4500, title, message, Forms.ToolTipIcon.Error);
    }

    private static string TruncateTooltip(string text) =>
        text.Length <= 63 ? text : text[..63];

    private enum BadgeGlyph
    {
        IdleRing,
        RecordDot,
        PauseBars
    }

    private static Icon CreateBadgeIcon(Color bgColor, Color accentColor, BadgeGlyph glyph)
    {
        using var bmp = new Bitmap(32, 32);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            using var bgBrush = new SolidBrush(bgColor);
            using var borderPen = new Pen(accentColor, 2.2f);
            g.FillEllipse(bgBrush, 2, 2, 28, 28);
            g.DrawEllipse(borderPen, 2, 2, 28, 28);

            using var accentBrush = new SolidBrush(accentColor);
            switch (glyph)
            {
                case BadgeGlyph.IdleRing:
                    using (var innerPen = new Pen(Color.White, 2.2f))
                    {
                        g.DrawEllipse(innerPen, 9, 9, 14, 14);
                    }
                    g.FillEllipse(accentBrush, 13, 13, 6, 6);
                    break;

                case BadgeGlyph.RecordDot:
                    g.FillEllipse(accentBrush, 9, 9, 14, 14);
                    break;

                case BadgeGlyph.PauseBars:
                    g.FillRectangle(accentBrush, 10, 9, 4, 14);
                    g.FillRectangle(accentBrush, 18, 9, 4, 14);
                    break;
            }
        }

        nint hIcon = bmp.GetHicon();
        try
        {
            using Icon temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _idleIcon.Dispose();
        _recordingIcon.Dispose();
        _pausedIcon.Dispose();
    }
}
