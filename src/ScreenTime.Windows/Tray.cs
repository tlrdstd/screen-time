using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.IO.Pipes;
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
            // Ask only for the access the service's pipe rule grants the child.
            using var pipe = new NamedPipeClientStream(".", pipeName,
                PipeAccessRights.ReadData | PipeAccessRights.WriteData | PipeAccessRights.Synchronize,
                PipeOptions.Asynchronous, System.Security.Principal.TokenImpersonationLevel.Identification,
                HandleInheritability.None);
            pipe.Connect(5000);
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using var app = new TrayApp(pipe);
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
        private readonly StreamReader reader;
        private readonly StreamWriter writer;
        private readonly NotifyIcon icon = new() { Text = "Screen Time" };
        private readonly Icon normal, low;
        private readonly StatusPanel panel = new();
        private readonly WarningPopup warning = new();
        private readonly System.Windows.Forms.Timer timer = new() { Interval = 250 };
        private Task<string?> read;
        private Task? write;
        private TrayStatus? status;
        private int? sending, previousLeft;

        internal TrayApp(Stream pipe)
        {
            reader = new StreamReader(pipe, leaveOpen: true);
            writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
            read = reader.ReadLineAsync();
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
            if (sending is not null || write is not null || status?.CanRequest != true)
                return;
            sending = minutes;
            write = writer.WriteLineAsync(JsonSerializer.Serialize(new HelperMessage(Minutes: minutes, Reason: reason),
                Messages.Json));
            Refresh();
        }

        private void Tick(object? sender, EventArgs args)
        {
            try
            {
                if (write?.IsCompleted == true)
                {
                    write.GetAwaiter().GetResult();
                    write = null;
                }
                if (!read.IsCompleted)
                    return;
                if (read.GetAwaiter().GetResult() is not { } line)
                {
                    ExitThread();
                    return;
                }
                read = reader.ReadLineAsync();
                var next = JsonSerializer.Deserialize<TrayStatus>(line, Messages.Json) ??
                    throw new InvalidDataException("Missing tray status.");
                if (next.RequestAcknowledgements != status?.RequestAcknowledgements)
                    sending = null;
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

        private void Refresh()
        {
            if (status is null)
                return;
            var tip = status.Tooltip;
            icon.Text = tip.Length > 127 ? tip[..127] : tip;
            icon.Icon = status.LeftMinutes <= 10 ? low : normal;
            icon.Visible = true;
            panel.Show(status, sending);
            warning.Show(status, sending);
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
                reader.Dispose();
                writer.Dispose();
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
    }

    private sealed record Theme(Color Back, Color Surface, Color Text, Color Subtle, Color Accent, Color AccentText, Color Warn)
    {
        internal static bool Read(string name) => Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", name, 1) is not 0;

        internal static Theme Current => Read("AppsUseLightTheme")
            ? new(Color.FromArgb(249, 249, 249), Color.FromArgb(234, 234, 234), Color.FromArgb(27, 27, 27),
                Color.FromArgb(96, 96, 96), Color.FromArgb(0, 95, 184), Color.White, Color.FromArgb(196, 43, 28))
            : new(Color.FromArgb(32, 32, 32), Color.FromArgb(50, 50, 50), Color.White,
                Color.FromArgb(170, 170, 170), Color.FromArgb(76, 194, 255), Color.Black, Color.FromArgb(255, 153, 164));

        private static readonly HashSet<string> Families = FontFamily.Families.Select(f => f.Name).ToHashSet();

        internal static Font Font(float size, FontStyle style = FontStyle.Regular, bool display = false)
        {
            var name = display ? "Segoe UI Variable Display" : "Segoe UI Variable Text";
            return new(Families.Contains(name) ? name : "Segoe UI", size, style);
        }
    }

    private static Label Text(float size, FontStyle style = FontStyle.Regular, bool subtle = false, bool display = false) =>
        new() { AutoSize = true, Font = Theme.Font(size, style, display), Tag = subtle ? "subtle" : null,
            Margin = new Padding(0, 2, 0, 2) };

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
            Apply(this, theme);
            Invalidate(true);
        }

        protected virtual Color ColorFor(Control control, Theme theme) =>
            control.Tag as string == "subtle" ? theme.Subtle : theme.Text;

        private void Apply(Control parent, Theme theme)
        {
            foreach (Control control in parent.Controls)
            {
                switch (control)
                {
                    // Request buttons send on one click; while disabled they become outlined and faint.
                    case Button { Tag: "accent" } button:
                        button.BackColor = button.Enabled ? theme.Accent : theme.Back;
                        button.ForeColor = button.Enabled ? theme.AccentText : theme.Subtle;
                        button.FlatAppearance.BorderSize = button.Enabled ? 0 : 1;
                        button.FlatAppearance.BorderColor = theme.Surface;
                        break;
                    case ButtonBase button:
                        button.BackColor = theme.Surface;
                        button.ForeColor = theme.Text;
                        break;
                    case TextBox box:
                        box.BackColor = theme.Surface;
                        box.ForeColor = theme.Text;
                        break;
                    case ReasonFrame frame:
                        frame.BackColor = theme.Surface;
                        frame.Border = theme.Subtle;
                        frame.Invalidate();
                        break;
                    default:
                        control.BackColor = theme.Back;
                        control.ForeColor = ColorFor(control, theme);
                        break;
                }
                Apply(control, theme);
            }
        }

        internal static T Flat<T>(T button) where T : ButtonBase
        {
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderSize = 0;
            button.AutoSize = true;
            button.Padding = new Padding(8, 4, 8, 4);
            button.Margin = new Padding(0, 4, 6, 4);
            button.Cursor = Cursors.Hand;
            return button;
        }

        [DllImport("dwmapi")]
        private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
    }

    // A padded, rounded frame around the borderless reason box.
    private sealed class ReasonFrame : Panel
    {
        internal Color Border;

        internal ReasonFrame(TextBox box)
        {
            Padding = new Padding(10, 7, 10, 7);
            Margin = new Padding(0, 6, 0, 4);
            Width = 300;
            Height = box.PreferredHeight + Padding.Vertical;
            box.BorderStyle = BorderStyle.None;
            box.Dock = DockStyle.Fill;
            Controls.Add(box);
            DoubleBuffered = true;
            ResizeRedraw = true;
            Click += (_, _) => box.Focus();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var pen = new Pen(Border);
            using var path = new GraphicsPath();
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            const int d = 8;
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            e.Graphics.DrawPath(pen, path);
        }
    }

    // Reason box, one-click minute buttons and request status, shared by the panel and the warning.
    private sealed class RequestArea : TableLayoutPanel
    {
        internal readonly TextBox Reason = new() { PlaceholderText = "Reason (optional)", MaxLength = 100 };
        private readonly FlowLayoutPanel choices = new() { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        private readonly Label status = Text(10, subtle: true);
        private string? hiddenResult;
        private bool? wasEnabled;
        internal event Action<int, string>? Ask;

        internal RequestArea()
        {
            AutoSize = true;
            ColumnCount = 1;
            Margin = new Padding(0, 10, 0, 0);
            status.MaximumSize = new Size(300, 0);
            Controls.Add(Text(11, FontStyle.Bold));
            Controls[0].Text = "Request more time";
            Controls.Add(new ReasonFrame(Reason));
            foreach (var minutes in new[] { 15, 30, 60 })
            {
                var button = Popup.Flat(new Button { Text = $"{minutes} min", Tag = "accent" });
                button.Click += (_, _) => Ask?.Invoke(minutes, Reason.Text);
                choices.Controls.Add(button);
            }
            Controls.Add(choices);
            Controls.Add(status);
        }

        // Hide an earlier request's result until something new happens.
        internal void ForgetResult(TrayStatus value) => hiddenResult = value.Pending ? null : value.RequestStatus;

        internal void Show(TrayStatus value, int? sending)
        {
            var enabled = value.CanRequest && sending is null;
            Reason.Enabled = choices.Enabled = enabled;
            if (wasEnabled != enabled)
            {
                wasEnabled = enabled;
                (FindForm() as Popup)?.ApplyTheme();
            }
            if (value.Pending)
                Reason.Text = "";
            if (hiddenResult is not null && (value.Pending || sending is not null || value.RequestStatus != hiddenResult))
                hiddenResult = null;
            status.Text = sending is { } minutes ? $"Sending request for {minutes} minutes..." :
                hiddenResult is null ? value.RequestStatus : "";
            status.Visible = status.Text.Length > 0;
        }
    }

    private sealed class StatusPanel : Popup
    {
        private readonly Label child = Text(10, subtle: true), left = Text(30, FontStyle.Bold, display: true),
            caption = Text(10, subtle: true), used = Text(10), until = Text(10);
        private DateTime hiddenAt;
        private bool low;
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

        protected override Color ColorFor(Control control, Theme theme) =>
            control == left && low ? theme.Warn : base.ColorFor(control, theme);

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

        internal void Show(TrayStatus status, int? sending)
        {
            child.Text = status.Child;
            left.Text = status.Locked ? "Time's up" : status.LeftMinutes is { } minutes ? TrayStatus.Duration(minutes) : "No limit";
            caption.Text = status.Locked ? "" : status.LeftMinutes is null ? "today" : "left";
            used.Text = $"Used today: {TrayStatus.Duration(status.UsedMinutes)}";
            until.Text = status.AllowedUntil is { } end ? $"Allowed until {TrayStatus.Clock(end)}" : "";
            until.Visible = until.Text.Length > 0;
            Request.Show(status, sending);
            var isLow = status.LeftMinutes <= 10;
            if (isLow != low)
            {
                low = isLow;
                ApplyTheme();
            }
            if (Visible)
                PlaceNearTray();
        }
    }

    private sealed class WarningPopup : Popup
    {
        private readonly Label title = Text(18, FontStyle.Bold, display: true);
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
            var dismiss = Flat(new Button { Text = "Dismiss" });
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

        protected override Color ColorFor(Control control, Theme theme) =>
            control == title ? theme.Warn : base.ColorFor(control, theme);

        internal void ShowWarning(TrayStatus status)
        {
            var minutes = status.LeftMinutes!.Value;
            Request.ForgetResult(status);
            title.Text = minutes == 1 ? "1 minute left" : $"{minutes} minutes left";
            shownAt = DateTime.UtcNow;
            PlaceNearTray();
            Show();
            PlaceNearTray();
            // HWND_TOPMOST, without moving, resizing or activating; SWP_SHOWWINDOW makes sure it is visible.
            SetWindowPos(Handle, -1, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0040);
            hide.Start();
            Program.Log($"Showed the {minutes}-minute warning (visible: {IsWindowVisible(Handle)}, at {Bounds}).",
                System.Diagnostics.EventLogEntryType.Information);
        }

        internal void Show(TrayStatus status, int? sending)
        {
            Request.Show(status, sending);
            if (status.Locked)
                Hide();
            if (Visible)
                PlaceNearTray();
        }

        [DllImport("user32", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
        [DllImport("user32")]
        private static extern bool IsWindowVisible(IntPtr window);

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
