using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Drawing;
using System.Text.Json;
using System.Windows.Forms;

namespace ScreenTime;

internal static class Screen
{
    internal static int Run(string pipeName)
    {
        var result = 1;
        // Bind a fresh thread to the desktop before it creates any windows or hooks.
        var thread = new Thread(() => result = RunOnDesktopThread(pipeName));
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return result;
    }

    private static int RunOnDesktopThread(string pipeName)
    {
        try
        {
            return Show(pipeName);
        }
        catch (Exception e)
        {
            Program.Log($"Lock screen exited: {e}", EventLogEntryType.Error);
            return 1;
        }
    }

    private static int Show(string pipeName)
    {
        using var process = Process.GetCurrentProcess();
        var session = (uint)process.SessionId;
        if (!Sessions.IsUnlockedConsole(session))
            return 1;

        var name = $"ScreenTime-{pipeName}";
        using var normal = Desktop.OpenDefault();
        using var desktop = Desktop.Create(name);
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        pipe.Connect(5000);
        using var audio = new AudioMute();
        using var reader = new StreamReader(pipe, leaveOpen: true);
        using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
        using var stopping = new CancellationTokenSource();
        // WinForms paints on this thread, which is already bound to the lock desktop.
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        Application.EnableVisualStyles();
        using var app = new ApplicationContext();
        var views = new List<LockWindow>();
        var read = reader.ReadLineAsync(stopping.Token).AsTask();
        ScreenStatus? status = null;
        int? sendingMinutes = null;
        Task? write = null;
        var readyReported = false;
        var failed = false;
        using var timer = new System.Windows.Forms.Timer { Interval = 250 };

        void Send(HelperMessage message)
        {
            if (write is not null)
                return;
            write = writer.WriteLineAsync(JsonSerializer.Serialize(message, Messages.Json).AsMemory(),
                stopping.Token);
        }

        void Tick(object? sender, EventArgs args)
        {
            try
            {
                if (write?.IsCompleted == true)
                {
                    write.GetAwaiter().GetResult();
                    write = null;
                }
                if (read.IsCompleted)
                {
                    if (read.GetAwaiter().GetResult() is not { } line)
                    {
                        app.ExitThread();
                        return;
                    }
                    var nextStatus = JsonSerializer.Deserialize<ScreenStatus>(line, Messages.Json) ??
                        throw new InvalidDataException("Missing lock screen status.");
                    if (nextStatus.RequestAcknowledgements != status?.RequestAcknowledgements)
                        sendingMinutes = null;
                    status = nextStatus;
                    read = reader.ReadLineAsync(stopping.Token).AsTask();
                }
                if (status is null)
                    return;
                if (views.Count == 0)
                {
                    foreach (var monitor in System.Windows.Forms.Screen.AllScreens)
                    {
                        var view = new LockWindow((minutes, reason) =>
                        {
                            Program.Log($"Lock screen request button clicked: {minutes} minutes " +
                                $"(can request: {status?.CanRequest == true}, pipe write in progress: {write is not null}, " +
                                $"awaiting acknowledgement: {sendingMinutes is not null}).", EventLogEntryType.Information);
                            if (sendingMinutes is not null || write is not null || status?.CanRequest != true)
                                return;
                            sendingMinutes = minutes;
                            Send(new(Minutes: minutes, Reason: reason));
                        });
                        views.Add(view);
                        view.Bounds = monitor.Bounds;
                        view.Show();
                    }
                    if (views.Count == 0)
                        throw new InvalidOperationException("No displays are available for the lock screen.");
                }
                foreach (var view in views)
                    view.Update(status, write is null, sendingMinutes);

                if (!Sessions.IsUnlockedConsole(session))
                {
                    audio.Restore();
                    return;
                }
                var input = Desktop.InputName();
                if (string.Equals(input, "Default", StringComparison.OrdinalIgnoreCase))
                {
                    // A simultaneous secure-desktop transition can invalidate this switch.
                    try { desktop.Activate(); }
                    catch (Win32Exception) when (!string.Equals(Desktop.InputName(), "Default",
                        StringComparison.OrdinalIgnoreCase)) { }
                    input = Desktop.InputName();
                }
                if (string.Equals(input, name, StringComparison.OrdinalIgnoreCase))
                {
                    audio.Mute();
                    if (!readyReported && write is null)
                    {
                        Send(new(Ready: true));
                        readyReported = true;
                    }
                }
                else
                    audio.Restore();
            }
            catch (Exception e) when (e is IOException or JsonException or Win32Exception or
                InvalidOperationException or COMException)
            {
                Program.Log($"Lock screen could not continue: {e}");
                failed = true;
                app.ExitThread();
            }
        }

        timer.Tick += Tick;
        timer.Start();
        try { Application.Run(app); }
        finally
        {
            timer.Stop();
            stopping.Cancel();
            foreach (var view in views)
                view.CloseForShutdown();
            try
            {
                if (string.Equals(Desktop.InputName(), name, StringComparison.OrdinalIgnoreCase))
                    normal.Activate();
            }
            catch (Win32Exception) when (!string.Equals(Desktop.InputName(), name,
                StringComparison.OrdinalIgnoreCase)) { }
        }
        return failed ? 1 : 0;
    }

    private sealed class LockWindow : Form
    {
        private readonly Label reason = CreateLabel(22), schedule = CreateLabel(20), request = CreateLabel(18);
        // An empty menu replaces the text box's default context menu; this UI runs as SYSTEM.
        private readonly TextBox note = new()
        {
            PlaceholderText = "Reason (optional)", MaxLength = 100, Width = 520, Anchor = AnchorStyles.None,
            Margin = new Padding(0, 14, 0, 6), BackColor = Color.FromArgb(40, 40, 40), ForeColor = Color.White,
            BorderStyle = BorderStyle.FixedSingle, ContextMenuStrip = new ContextMenuStrip()
        };
        private readonly FlowLayoutPanel buttons = new() { AutoSize = true, WrapContents = false, Anchor = AnchorStyles.None };
        private readonly TableLayoutPanel layout = new() { AutoSize = true, ColumnCount = 1 };
        private bool closing;

        internal LockWindow(Action<int, string?> ask)
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            BackColor = Color.Black;
            ForeColor = Color.White;
            var heading = CreateLabel(48, FontStyle.Bold);
            heading.Text = "Time's up";
            var prompt = CreateLabel(22);
            prompt.Text = "Request more time";
            prompt.Margin = new Padding(0, 26, 0, 0);
            foreach (var minutes in new[] { 15, 30, 60 })
            {
                var button = new Button { Text = $"{minutes} minutes", AutoSize = true, Margin = new Padding(5),
                    Padding = new Padding(12, 8, 12, 8), Font = new Font(Font.FontFamily, 18),
                    BackColor = Color.White, ForeColor = Color.Black, UseVisualStyleBackColor = false };
                button.Click += (_, _) => ask(minutes, note.Text);
                buttons.Controls.Add(button);
            }
            note.Font = new Font(Font.FontFamily, 16);
            // The box has focus when shown, which hides its placeholder, so label it too.
            var noteLabel = CreateLabel(14);
            noteLabel.Text = "Reason (optional)";
            noteLabel.Margin = new Padding(0, 14, 0, 0);
            note.Margin = new Padding(0, 4, 0, 6);
            layout.Controls.AddRange([heading, reason, schedule, prompt, noteLabel, note, buttons, request]);
            Controls.Add(layout);
            layout.SizeChanged += (_, _) => Center();
            Resize += (_, _) => Center();
        }

        private static Label CreateLabel(float size, FontStyle style = FontStyle.Regular) => new()
        {
            AutoSize = true, Anchor = AnchorStyles.None, ForeColor = Color.White,
            Font = new Font(SystemFonts.MessageBoxFont!.FontFamily, size, style)
        };

        private void Center() => layout.Location =
            new((ClientSize.Width - layout.Width) / 2, (ClientSize.Height - layout.Height) / 2);

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            e.Cancel = !closing;
            base.OnFormClosing(e);
        }

        internal void CloseForShutdown()
        {
            closing = true;
            Close();
        }

        internal void Update(ScreenStatus status, bool writable, int? sendingMinutes)
        {
            reason.Text = status.Reason.Length > 0 ? $"{status.Child}: {status.Reason}" : status.Child;
            schedule.Text = status.NextUnlock is { } next ? $"Next scheduled unlock: {next:g}" :
                status.Reason.Length > 0 ? "No automatic unlock is scheduled." : "";
            request.Text = sendingMinutes is { } minutes ? $"Sending request for {minutes} minutes..." : status.RequestStatus;
            buttons.Enabled = note.Enabled = writable && sendingMinutes is null && status.CanRequest;
        }
    }
}
