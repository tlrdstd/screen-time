using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ScreenTime;

// The child's tray icon, status panel and low-time warnings. Runs as the signed-in child.
internal static class Tray
{
    internal static int Run(string pipeName)
    {
        try
        {
            using var channel = new HelperChannel<TrayStatus>(pipeName);
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using var app = new TrayApp(channel);
            Application.Run(app);
            return 0;
        }
        catch (Exception e) when (e is IOException or TimeoutException or JsonException or UnauthorizedAccessException)
        {
            Program.Log($"Tray exited: {e.Message}");
            return 1;
        }
    }

    private sealed class TrayApp : ApplicationContext
    {
        private readonly HelperChannel<TrayStatus> channel;
        private readonly NotifyIcon icon = new() { Text = "Screen Time" };
        private readonly Icon normal, low;
        private readonly StatusPanel panel = new();
        private readonly WarningPopup warning = new();
        private readonly System.Windows.Forms.Timer timer = new() { Interval = 250 };
        private TrayStatus? status;
        private int? previousLeft;
        private uint foregroundId;
        private string? foreground, reportedApp;

        internal TrayApp(HelperChannel<TrayStatus> channel)
        {
            this.channel = channel;
            var light = Theme.Read("SystemUsesLightTheme");
            normal = DrawIcon(light ? Color.FromArgb(32, 32, 32) : Color.White);
            low = DrawIcon(Color.FromArgb(255, 140, 0));
            icon.Icon = normal;
            icon.MouseClick += (_, _) => panel.Toggle();
            panel.Request.Ask += Ask;
            warning.Request.Ask += Ask;
            SystemEvents.UserPreferenceChanged += ThemeChanged;
            timer.Tick += Tick;
            timer.Start();
        }

        private void ThemeChanged(object? sender, UserPreferenceChangedEventArgs e)
        {
            panel.ApplyTheme();
            warning.ApplyTheme();
        }

        private void Ask(int minutes, string reason)
        {
            if (status?.CanRequest == true)
                channel.Send(new(minutes, reason));
            Refresh();
        }

        private void Tick(object? sender, EventArgs args)
        {
            try
            {
                if (!channel.Poll(out var next))
                {
                    ExitThread();
                    return;
                }
                if (ForegroundApp() is var app && app != reportedApp)
                {
                    channel.Send(new(0, App: app ?? ""));
                    reportedApp = app;
                }
                if (next is null)
                    return;
                status = next;
                if (TrayStatus.Warning(previousLeft, next) is not null)
                {
                    try { warning.ShowWarning(next); }
                    catch (Exception e) when (e is not OutOfMemoryException)
                    {
                        Program.Log($"Could not show the low-time warning: {e}");
                    }
                }
                previousLeft = next.LeftMinutes;
                Refresh();
            }
            catch (Exception e) when (e is IOException or JsonException or InvalidDataException or ObjectDisposedException)
            {
                Program.Log($"Tray could not continue: {e.Message}");
                ExitThread();
            }
        }

        // The executable name of the foreground window's process, for per-app usage; looked up only when it changes.
        private string? ForegroundApp()
        {
            GetWindowThreadProcessId(GetForegroundWindow(), out var id);
            if (id == foregroundId)
                return foreground;
            foregroundId = id;
            foreground = null;
            try
            {
                if (id != 0)
                {
                    using var process = Process.GetProcessById((int)id);
                    foreground = process.ProcessName;
                }
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException) { }
            return foreground;
        }

        private void Refresh()
        {
            if (status is null)
                return;
            var tip = status.Tooltip;
            icon.Text = tip.Length > 127 ? tip[..127] : tip;
            icon.Icon = status.LeftMinutes <= 10 ? low : normal;
            icon.Visible = true;
            panel.Show(status);
            warning.Show(status);
        }

        protected override void ExitThreadCore()
        {
            icon.Visible = false;
            base.ExitThreadCore();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                SystemEvents.UserPreferenceChanged -= ThemeChanged;
                timer.Dispose();
                icon.Dispose();
                panel.Dispose();
                warning.Dispose();
                normal.Dispose();
                low.Dispose();
            }
            base.Dispose(disposing);
        }

        // A simple hourglass, drawn at runtime so no image assets are needed.
        private static Icon DrawIcon(Color color)
        {
            var size = SystemInformation.SmallIconSize.Width;
            using var bitmap = new Bitmap(size, size);
            using (var g = Graphics.FromImage(bitmap))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.ScaleTransform(size / 16f, size / 16f);
                using var pen = new Pen(color, 1.4f);
                using var sand = new SolidBrush(color);
                g.DrawLine(pen, 3, 1.5f, 13, 1.5f);
                g.DrawLine(pen, 3, 14.5f, 13, 14.5f);
                g.DrawPolygon(pen, new PointF[] { new(4, 2), new(12, 2), new(8.6f, 8), new(12, 14), new(4, 14), new(7.4f, 8) });
                g.FillPolygon(sand, new PointF[] { new(8, 9.5f), new(11, 14), new(5, 14) });
            }
            var handle = bitmap.GetHicon();
            try
            {
                using var temporary = Icon.FromHandle(handle);
                return (Icon)temporary.Clone();
            }
            finally
            {
                DestroyIcon(handle);
            }
        }

        [DllImport("user32")]
        private static extern bool DestroyIcon(IntPtr handle);

        [DllImport("user32")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    }

    // Borderless, rounded, topmost popup placed above the notification area.
    private abstract class Popup : Form
    {
        protected readonly TableLayoutPanel Body = new() { AutoSize = true, ColumnCount = 1, Location = new(20, 16) };

        protected Popup()
        {
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(0, 0, 20, 16);
            Font = Theme.Font(10);
            Controls.Add(Body);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var parameters = base.CreateParams;
                parameters.ClassStyle |= 0x20000; // Drop shadow.
                return parameters;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            var round = 2;
            DwmSetWindowAttribute(Handle, 33, ref round, sizeof(int));
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // Closing just hides; the tray owns these windows for its lifetime.
            if (e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
            }
            base.OnFormClosing(e);
        }

        protected void PlaceNearTray()
        {
            var area = System.Windows.Forms.Screen.PrimaryScreen?.WorkingArea ?? System.Windows.Forms.Screen.AllScreens[0].WorkingArea;
            Location = new(area.Right - Width - 12, area.Bottom - Height - 12);
        }

        internal void ApplyTheme()
        {
            var theme = Theme.Current;
            BackColor = theme.Back;
            theme.Apply(this);
            Invalidate(true);
        }

        [DllImport("dwmapi")]
        private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    }

    private sealed class StatusPanel : Popup
    {
        private readonly Label child = Theme.Label(10, tag: "subtle"), left = Theme.Label(30, FontStyle.Bold, display: true),
            caption = Theme.Label(10, tag: "subtle"), used = Theme.Label(10), until = Theme.Label(10);
        private DateTime hiddenAt;
        internal RequestArea Request { get; } = new();

        internal StatusPanel()
        {
            left.Margin = new Padding(0, 4, 0, 0);
            used.Margin = new Padding(0, 8, 0, 2);
            Body.Controls.AddRange([child, left, caption, used, until, Request]);
            Deactivate += (_, _) =>
            {
                hiddenAt = DateTime.UtcNow;
                Hide();
            };
            ApplyTheme();
        }

        internal void Toggle()
        {
            // Clicking the tray icon first deactivates an open panel; don't reopen it immediately.
            if (Visible || DateTime.UtcNow - hiddenAt < TimeSpan.FromMilliseconds(300))
            {
                Hide();
                return;
            }
            Show();
            PlaceNearTray();
            Activate();
            ActiveControl = null; // Keep the reason placeholder visible until the box is clicked.
        }

        internal void Show(TrayStatus status)
        {
            child.Text = status.Child;
            left.Text = status.Locked ? "Time's up" : status.LeftMinutes is { } minutes ? TrayStatus.Duration(minutes) : "No limit";
            caption.Text = status.Locked ? "" : status.LeftMinutes is null ? "today" : "left";
            used.Text = $"Used today: {TrayStatus.Duration(status.UsedMinutes)}";
            until.Text = status.AllowedUntil is { } end ? $"Allowed until {TrayStatus.Clock(end)}" : "";
            until.Visible = until.Text.Length > 0;
            Request.Show(status.Request, status.CanRequest);
            var low = status.LeftMinutes <= 10 ? "warn" : null;
            if (!Equals(left.Tag, low))
            {
                left.Tag = low;
                ApplyTheme();
            }
            if (Visible)
                PlaceNearTray();
        }
    }

    private sealed class WarningPopup : Popup
    {
        private readonly Label title = Theme.Label(18, FontStyle.Bold, "warn", display: true);
        private readonly System.Windows.Forms.Timer hide = new() { Interval = 1000 };
        private DateTime shownAt;
        internal RequestArea Request { get; } = new();

        internal WarningPopup()
        {
            TopMost = false;
            Request.Reason.MouseDown += (_, _) =>
            {
                Activate();
                Request.Reason.Focus();
            };
            var dismiss = new RoundButton("Dismiss", 10);
            dismiss.Margin = new Padding(0, 8, 0, 0);
            dismiss.Click += (_, _) => Hide();
            Body.Controls.AddRange([title, Request, dismiss]);
            hide.Tick += (_, _) =>
            {
                if (DateTime.UtcNow - shownAt > TimeSpan.FromSeconds(15) && !ContainsFocus &&
                    !Bounds.Contains(Cursor.Position))
                    Hide();
            };
            ApplyTheme();
        }

        // Don't take focus from whatever the child is doing. WinForms activates TopMost forms when showing them,
        // so the popup is made topmost with SetWindowPos instead, and clicks activate it only on the reason box.
        protected override bool ShowWithoutActivation => true;

        protected override void WndProc(ref Message m)
        {
            const int WM_MOUSEACTIVATE = 0x21, MA_ACTIVATE = 1, MA_NOACTIVATE = 3;
            if (m.Msg == WM_MOUSEACTIVATE)
            {
                var box = Request.Reason.RectangleToScreen(Request.Reason.ClientRectangle);
                m.Result = box.Contains(Cursor.Position) ? MA_ACTIVATE : MA_NOACTIVATE;
                return;
            }
            base.WndProc(ref m);
        }

        internal void ShowWarning(TrayStatus status)
        {
            var minutes = status.LeftMinutes!.Value;
            Request.Since = DateTimeOffset.UtcNow;
            title.Text = minutes == 1 ? "1 minute left" : $"{minutes} minutes left";
            shownAt = DateTime.UtcNow;
            PlaceNearTray();
            Show();
            PlaceNearTray();
            // HWND_TOPMOST, without moving, resizing or activating; SWP_SHOWWINDOW makes sure it is visible.
            SetWindowPos(Handle, -1, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0040);
            hide.Start();
        }

        internal void Show(TrayStatus status)
        {
            Request.Show(status.Request, status.CanRequest);
            if (status.Locked)
                Hide();
            if (Visible)
                PlaceNearTray();
        }

        [DllImport("user32", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);

        protected override void OnVisibleChanged(EventArgs e)
        {
            if (!Visible)
                hide.Stop();
            base.OnVisibleChanged(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                hide.Dispose();
            base.Dispose(disposing);
        }
    }
}
