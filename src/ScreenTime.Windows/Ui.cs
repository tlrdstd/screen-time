using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ScreenTime;

// Colors and fonts shared by the tray and the lock screen. Label tags pick a color: "subtle" or "warn".
internal sealed record Theme(Color Back, Color Surface, Color Text, Color Subtle, Color Accent, Color AccentText, Color Warn)
{
    internal static readonly Theme Light = new(Color.FromArgb(249, 249, 249), Color.FromArgb(234, 234, 234),
        Color.FromArgb(27, 27, 27), Color.FromArgb(96, 96, 96), Color.FromArgb(0, 95, 184), Color.White,
        Color.FromArgb(196, 43, 28));
    internal static readonly Theme Dark = new(Color.FromArgb(32, 32, 32), Color.FromArgb(50, 50, 50), Color.White,
        Color.FromArgb(170, 170, 170), Color.FromArgb(76, 194, 255), Color.Black, Color.FromArgb(255, 153, 164));

    internal static bool Read(string name) => Registry.GetValue(
        @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", name, 1) is not 0;

    internal static Theme Current => Read("AppsUseLightTheme") ? Light : Dark;

    private static readonly HashSet<string> Families = FontFamily.Families.Select(f => f.Name).ToHashSet();

    internal static Font Font(float size, FontStyle style = FontStyle.Regular, bool display = false)
    {
        var name = display ? "Segoe UI Variable Display" : "Segoe UI Variable Text";
        return new(Families.Contains(name) ? name : "Segoe UI", size, style);
    }

    internal static Label Label(float size, FontStyle style = FontStyle.Regular, string? tag = null, bool display = false) =>
        new() { AutoSize = true, Font = Font(size, style, display), Tag = tag, Margin = new Padding(0, 2, 0, 2) };

    internal void Apply(Control parent)
    {
        foreach (Control control in parent.Controls)
        {
            (control.BackColor, control.ForeColor) = control switch
            {
                RoundButton { Tag: "accent" } => (Accent, AccentText),
                RoundButton or TextBox => (Surface, Text),
                _ => (Back, control.Tag switch { "subtle" => Subtle, "warn" => Warn, _ => Text })
            };
            Apply(control);
        }
    }
}

// A flat, rounded button. Disabled, it is drawn as a faint outline so a pending request is obvious.
internal sealed class RoundButton : Button
{
    private bool hover;

    internal RoundButton(string text, float size, bool accent = false)
    {
        Text = text;
        Tag = accent ? "accent" : null;
        Font = Theme.Font(size);
        AutoSize = true;
        Padding = new Padding((int)size, (int)(size / 2), (int)size, (int)(size / 2));
        Margin = new Padding(0, 4, 6, 4);
        Cursor = Cursors.Hand;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }

    private static Color Blend(Color from, Color to, float amount) => Color.FromArgb(
        (int)(from.R + (to.R - from.R) * amount), (int)(from.G + (to.G - from.G) * amount),
        (int)(from.B + (to.B - from.B) * amount));

    protected override void OnMouseEnter(EventArgs e)
    {
        hover = true;
        Invalidate();
        base.OnMouseEnter(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        hover = false;
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnEnabledChanged(EventArgs e)
    {
        Invalidate();
        base.OnEnabledChanged(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var back = Parent?.BackColor ?? BackColor;
        var g = e.Graphics;
        g.Clear(back);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var bounds = new RectangleF(0.5f, 0.5f, Width - 2, Height - 2);
        var corner = Math.Min(bounds.Height, LogicalToDeviceUnits(12));
        using var path = new GraphicsPath();
        path.AddArc(bounds.Left, bounds.Top, corner, corner, 180, 90);
        path.AddArc(bounds.Right - corner, bounds.Top, corner, corner, 270, 90);
        path.AddArc(bounds.Right - corner, bounds.Bottom - corner, corner, corner, 0, 90);
        path.AddArc(bounds.Left, bounds.Bottom - corner, corner, corner, 90, 90);
        path.CloseFigure();
        var faint = Blend(BackColor, back, 0.6f);
        if (Enabled)
        {
            using var fill = new SolidBrush(hover ? Blend(BackColor, ForeColor, 0.12f) : BackColor);
            g.FillPath(fill, path);
        }
        else
        {
            using var outline = new Pen(faint);
            g.DrawPath(outline, path);
        }
        TextRenderer.DrawText(g, Text, Font, ClientRectangle, Enabled ? ForeColor : faint,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
    }
}

// Reason box, one-click minute buttons and request status, shared by the tray and the lock screen.
internal sealed class RequestArea : TableLayoutPanel
{
    internal readonly TextBox Reason;
    private readonly FlowLayoutPanel choices = new() { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
    private readonly Label status;
    // Results from before this time are old news to the child.
    internal DateTimeOffset Since = DateTimeOffset.MinValue;
    internal event Action<int, string>? Ask;

    internal RequestArea(float scale = 1)
    {
        AutoSize = true;
        ColumnCount = 1;
        Margin = new Padding(0, (int)(10 * scale), 0, 0);
        var heading = Theme.Label(11 * scale, FontStyle.Bold);
        heading.Text = "Request more time";
        Reason = new()
        {
            PlaceholderText = "Reason (optional)", MaxLength = 100, Width = (int)(300 * scale),
            BorderStyle = BorderStyle.FixedSingle, Font = Theme.Font(10 * scale),
            Margin = new Padding(0, (int)(6 * scale), 0, (int)(4 * scale))
        };
        status = Theme.Label(10 * scale, tag: "subtle");
        status.MaximumSize = new Size((int)(300 * scale), 0);
        foreach (var minutes in new[] { 15, 30, 60 })
        {
            var button = new RoundButton($"{minutes} min", 10 * scale, accent: true);
            button.Click += (_, _) => Ask?.Invoke(minutes, Reason.Text);
            choices.Controls.Add(button);
        }
        Controls.AddRange([heading, Reason, choices, status]);
    }

    private string Describe(RequestState request) => request.Pending is { } minutes ?
        $"Requested {minutes} minutes. Waiting for approval." : request.ResultSince(Since) is { } result ? result.Outcome switch
        {
            RequestOutcome.Approved => $"Approved {result.Minutes} minutes.",
            RequestOutcome.Denied => "Denied.",
            RequestOutcome.Expired => "Request expired.",
            _ => "Home Assistant is unavailable."
        } : request.Available ? "" : "Home Assistant is unavailable.";

    internal void Show(RequestState request, bool canRequest, int? sending)
    {
        Reason.Enabled = choices.Enabled = canRequest && sending is null;
        if (request.Pending is not null)
            Reason.Text = "";
        status.Text = sending is { } minutes ? $"Sending request for {minutes} minutes..." : Describe(request);
        status.Visible = status.Text.Length > 0;
    }
}
