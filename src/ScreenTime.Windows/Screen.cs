using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace ScreenTime;

internal static class Screen
{
    internal static int Run(string pipeName)
    {
        var result = 1;
        // Bind a fresh thread to the desktop before WPF can create any windows or hooks.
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
        // Hardware presentation on the helper desktop can stop after the first frame.
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var views = new List<LockWindow>();
        var read = reader.ReadLineAsync(stopping.Token).AsTask();
        ScreenStatus? status = null;
        int? sendingMinutes = null;
        Task? write = null;
        var readyReported = false;
        var failed = false;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };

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
                        app.Shutdown();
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
                    foreach (var monitor in Forms.Screen.AllScreens)
                    {
                        var view = new LockWindow(minutes =>
                        {
                            Program.Log($"Lock screen request button clicked: {minutes} minutes " +
                                $"(can request: {status?.CanRequest == true}, pipe write in progress: {write is not null}, " +
                                $"awaiting acknowledgement: {sendingMinutes is not null}).", EventLogEntryType.Information);
                            if (sendingMinutes is not null || write is not null || status?.CanRequest != true)
                                return;
                            sendingMinutes = minutes;
                            Send(new(Minutes: minutes));
                        });
                        views.Add(view);
                        view.Show();
                        var bounds = monitor.Bounds;
                        if (!SetWindowPos(new WindowInteropHelper(view).Handle, new IntPtr(-1),
                            bounds.X, bounds.Y, bounds.Width, bounds.Height, 0x0010))
                            throw new Win32Exception();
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
                app.Shutdown();
            }
        }

        timer.Tick += Tick;
        timer.Start();
        try { app.Run(); }
        finally
        {
            timer.Stop();
            stopping.Cancel();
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

    [DllImport("user32", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y,
        int width, int height, uint flags);

    private sealed class LockWindow : System.Windows.Window
    {
        private readonly TextBlock reason = Label(22);
        private readonly TextBlock schedule = Label(20);
        private readonly TextBlock request = Label(18);
        private readonly StackPanel buttons = new() { Orientation = Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center };
        private bool closing;

        internal LockWindow(Action<int> ask)
        {
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Topmost = true;
            Background = Brushes.Black;
            Foreground = Brushes.White;
            var center = new StackPanel { VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center };
            var heading = Label(48);
            heading.Text = "Time's up";
            heading.FontWeight = FontWeights.Bold;
            center.Children.Add(heading);
            center.Children.Add(reason);
            center.Children.Add(schedule);
            center.Children.Add(new TextBlock { Text = "Request more time", FontSize = 22,
                TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 26, 0, 0) });
            foreach (var minutes in new[] { 15, 30, 60 })
            {
                var button = new Button { Content = $"{minutes} minutes", Margin = new Thickness(5),
                    Padding = new Thickness(12, 8, 12, 8), FontSize = 18 };
                button.Click += (_, _) => ask(minutes);
                buttons.Children.Add(button);
            }
            center.Children.Add(buttons);
            center.Children.Add(request);
            Content = center;
            Application.Current.Dispatcher.ShutdownStarted += (_, _) => closing = true;
            Closing += (_, e) => e.Cancel = !closing;
        }

        private static TextBlock Label(double size) => new()
        {
            FontSize = size, Foreground = Brushes.White, TextAlignment = TextAlignment.Center
        };

        internal void Update(ScreenStatus status, bool writable, int? sendingMinutes)
        {
            reason.Text = status.Reason.Length > 0 ? $"{status.Child}: {status.Reason}" : status.Child;
            schedule.Text = status.NextUnlock is { } next ? $"Next scheduled unlock: {next:g}" :
                status.Reason.Length > 0 ? "No automatic unlock is scheduled." : "";
            request.Text = sendingMinutes is { } minutes ? $"Sending request for {minutes} minutes..." : status.RequestStatus;
            buttons.IsEnabled = writable && sendingMinutes is null && status.CanRequest;
        }
    }
}
