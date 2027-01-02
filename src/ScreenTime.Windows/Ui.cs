using System.Drawing;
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

    internal static Button Button(string text, float size, bool accent = false)
    {
        var button = new Button
        {
            Text = text, Tag = accent ? "accent" : null, Font = Font(size), AutoSize = true, Cursor = Cursors.Hand,
            Padding = new Padding((int)size, (int)(size / 2), (int)size, (int)(size / 2)),
            Margin = new Padding(0, 4, 6, 4), FlatStyle = FlatStyle.Flat, UseMnemonic = false
        };
        button.FlatAppearance.BorderSize = 0;
        return button;
    }

    internal static Label Label(float size, FontStyle style = FontStyle.Regular, string? tag = null, bool display = false) =>
        new() { AutoSize = true, Font = Font(size, style, display), Tag = tag, Margin = new Padding(0, 2, 0, 2) };

    internal void Apply(Control parent)
    {
        foreach (Control control in parent.Controls)
        {
            (control.BackColor, control.ForeColor) = control switch
            {
                System.Windows.Forms.Button { Tag: "accent" } => (Accent, AccentText),
                System.Windows.Forms.Button or TextBox or Panel { Tag: "input" } => (Surface, Text),
                _ => (Back, control.Tag switch { "subtle" => Subtle, "warn" => Warn, _ => Text })
            };
            Apply(control);
        }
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
        Margin = new Padding(0, (int)(14 * scale), 0, 0);
        var width = (int)(300 * scale);
        var heading = Theme.Label(11 * scale, FontStyle.Bold);
        heading.Text = "Request more time";
        Reason = new()
        {
            AccessibleName = "Reason (optional)", MaxLength = 100, Dock = DockStyle.Top,
            BorderStyle = BorderStyle.None, Font = Theme.Font(10 * scale)
        };
        var hint = Theme.Label(10 * scale, tag: "subtle");
        hint.Text = Reason.AccessibleName;
        hint.Margin = new Padding(0, (int)(5 * scale), 0, (int)(3 * scale));
        var input = new Panel
        {
            Tag = "input", BorderStyle = BorderStyle.FixedSingle, Width = width,
            Padding = new Padding((int)(9 * scale), (int)(6 * scale), (int)(9 * scale), (int)(6 * scale)),
            Margin = new Padding(0, 0, 0, (int)(5 * scale))
        };
        input.Height = Reason.PreferredHeight + input.Padding.Vertical + 2;
        input.Controls.Add(Reason);
        input.Click += (_, _) => Reason.Focus();
        status = Theme.Label(10 * scale);
        status.UseMnemonic = false;
        status.Margin = new Padding(0, (int)(8 * scale), 0, 0);
        status.MaximumSize = new Size(width, 0);
        foreach (var minutes in new[] { 15, 30, 60 })
        {
            var button = Theme.Button($"{minutes} min", 10 * scale, accent: true);
            button.MinimumSize = new Size((int)(88 * scale), (int)(34 * scale));
            button.Margin = new Padding(minutes == 15 ? 0 : (int)(8 * scale), 4, 0, 4);
            button.Click += (_, _) => Ask?.Invoke(minutes, Reason.Text);
            choices.Controls.Add(button);
        }
        Controls.AddRange([heading, hint, input, choices, status]);
    }

    private string Describe(RequestState request) => request.Pending is { } minutes ?
        $"Requested {minutes} minutes. Waiting for approval." +
        (request.PendingReason is { } reason ? $"\nReason: {reason}" : "") :
        request.ResultSince(Since) is { } result ? result.Outcome switch
        {
            RequestOutcome.Approved => $"Approved {result.Minutes} minutes.",
            RequestOutcome.Denied => "Denied.",
            RequestOutcome.Expired => "Request expired.",
            _ => "Home Assistant is unavailable."
        } : request.Available ? "" : "Home Assistant is unavailable.";

    internal void Show(RequestState request, bool canRequest)
    {
        Reason.Enabled = choices.Enabled = canRequest;
        if (request.Pending is not null)
            Reason.Text = "";
        status.Text = Describe(request);
        status.Visible = status.Text.Length > 0;
    }
}
