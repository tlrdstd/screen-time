using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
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

        // A separate desktop has no taskbar, Start menu, Alt+Tab, Win+D or other windows. A plain topmost
        // full-screen window can't block those without keyboard hooks.
        var name = $"ScreenTime-{pipeName}";
        using var normal = Desktop.OpenDefault();
        using var desktop = Desktop.Create(name);
        // Ask only for the access the service's pipe rule grants the child.
        using var pipe = new NamedPipeClientStream(".", pipeName,
            PipeAccessRights.ReadData | PipeAccessRights.WriteData | PipeAccessRights.Synchronize,
            PipeOptions.Asynchronous, System.Security.Principal.TokenImpersonationLevel.Identification,
            HandleInheritability.None);
        pipe.Connect(5000);
        using var reader = new StreamReader(pipe, leaveOpen: true);
        using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
        using var stopping = new CancellationTokenSource();
        // WinForms paints on this thread, which is already bound to the lock desktop.
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        Application.EnableVisualStyles();
        using var app = new ApplicationContext();
        var views = new List<LockWindow>();
        var since = DateTimeOffset.UtcNow;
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
                        var view = new LockWindow(since, (minutes, reason) =>
                        {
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
                    return;
                var input = Desktop.InputName();
                if (string.Equals(input, "Default", StringComparison.OrdinalIgnoreCase))
                {
                    // A simultaneous secure-desktop transition can invalidate this switch.
                    try { desktop.Activate(); }
                    catch (Win32Exception) when (!string.Equals(Desktop.InputName(), "Default",
                        StringComparison.OrdinalIgnoreCase)) { }
                    input = Desktop.InputName();
                }
                if (string.Equals(input, name, StringComparison.OrdinalIgnoreCase) && !readyReported && write is null)
                {
                    Send(new(Ready: true));
                    readyReported = true;
                }
            }
            catch (Exception e) when (e is IOException or JsonException or Win32Exception or
                InvalidOperationException)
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

    // Full-screen and minimal: the heading, a countdown to the next scheduled unlock, and the request area.
    private sealed class LockWindow : Form
    {
        private static readonly Theme Look = Theme.Dark with { Back = Color.FromArgb(20, 20, 24), Surface = Color.FromArgb(46, 46, 52) };
        private readonly Label unlock = Theme.Label(24, tag: "subtle", display: true);
        private readonly RequestArea request = new(1.6f);
        private readonly TableLayoutPanel layout = new() { AutoSize = true, ColumnCount = 1 };
        private bool closing;

        internal LockWindow(DateTimeOffset since, Action<int, string?> ask)
        {
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            var heading = Theme.Label(56, FontStyle.Bold, display: true);
            heading.Text = "Time's up";
            unlock.Margin = new Padding(0, 0, 0, 36);
            request.Since = since;
            request.Ask += (minutes, reason) => ask(minutes, reason);
            // Center every line of the column; the reason box is the widest control and sets its width.
            heading.Anchor = unlock.Anchor = AnchorStyles.Top;
            foreach (Control control in request.Controls)
            {
                control.Anchor = AnchorStyles.Top;
                if (control is Label label)
                    label.TextAlign = ContentAlignment.TopCenter;
            }
            layout.Controls.AddRange([heading, unlock, request]);
            Controls.Add(layout);
            BackColor = Look.Back;
            Look.Apply(this);
            layout.SizeChanged += (_, _) => Center();
            Resize += (_, _) => Center();
            // Keep the reason placeholder visible until the box is clicked.
            Shown += (_, _) => ActiveControl = null;
        }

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
            unlock.Text = status.Unlock(DateTime.Now);
            request.Show(status.Request, writable && status.CanRequest, sendingMinutes);
        }
    }
}
