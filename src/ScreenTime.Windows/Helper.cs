using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace ScreenTime;

internal sealed class Helper : IDisposable
{
    private readonly SafeProcessHandle process;
    private const uint StillActive = 259;
    private readonly NamedPipeServerStream pipe;
    private readonly CancellationTokenSource stopping;
    private readonly Task exchange;
    private readonly string kind;
    private object? status;
    private HelperMessage? request;
    private volatile bool ready;

    internal uint Session { get; }
    internal bool Ready => ready;
    internal DateTime Started { get; } = DateTime.UtcNow;
    internal bool Exited => ExitCode is not null;
    internal uint? ExitCode => Sessions.GetExitCodeProcess(process, out var code) && code != StillActive ? code : null;
    internal bool Failed => !Releasing && exchange.IsCompleted;
    internal bool Releasing { get; private set; }

    // With a tray user, starts the child's tray and lets only that user and SYSTEM use the pipe;
    // otherwise starts the SYSTEM lock screen.
    internal Helper(uint session, CancellationToken token, SecurityIdentifier? trayUser = null)
    {
        Session = session;
        kind = trayUser is null ? "Lock screen" : "Tray";
        var name = Guid.NewGuid().ToString("N");
        if (trayUser is null)
            pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        else
        {
            var security = new PipeSecurity();
            security.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                PipeAccessRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new(trayUser, PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize,
                AccessControlType.Allow));
            pipe = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous, 0, 0, security);
        }
        try { process = trayUser is null ? Sessions.StartHelper(session, name) : Sessions.StartTray(session, name); }
        catch
        {
            pipe.Dispose();
            throw;
        }
        stopping = CancellationTokenSource.CreateLinkedTokenSource(token);
        exchange = Exchange(stopping.Token);
    }

    internal void SetStatus(object value) => Volatile.Write(ref status, value);
    internal HelperMessage? TakeRequest() => Interlocked.Exchange(ref request, null);

    private async Task Exchange(CancellationToken token)
    {
        try
        {
            using (var connect = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                connect.CancelAfter(TimeSpan.FromSeconds(10));
                await pipe.WaitForConnectionAsync(connect.Token);
            }
            using var reader = new StreamReader(pipe, leaveOpen: true);
            using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(125));
            var read = ReadLine(reader, token);
            object? sent = null;
            do
            {
                if (read.IsCompleted)
                {
                    if (await read is not { } line)
                        return;
                    var message = JsonSerializer.Deserialize<HelperMessage>(line, Messages.Json);
                    if (message?.Ready == true)
                        ready = true;
                    if (message is not null && Messages.IsRequestMinutes(message.Minutes))
                        Interlocked.CompareExchange(ref request, message, null);
                    read = ReadLine(reader, token);
                }
                var value = Volatile.Read(ref status);
                if (value is not null && !value.Equals(sent))
                {
                    await writer.WriteLineAsync(JsonSerializer.Serialize(value, value.GetType(), Messages.Json).AsMemory(), token);
                    sent = value;
                }
            } while (await timer.WaitForNextTickAsync(token));
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or JsonException or ObjectDisposedException)
        {
            if (!token.IsCancellationRequested)
                Program.Log($"{kind} communication ended: {e.Message}");
        }
    }

    // The child can reach the tray pipe, so never buffer an unbounded line in this SYSTEM service.
    private static async Task<string?> ReadLine(StreamReader reader, CancellationToken token)
    {
        var line = new System.Text.StringBuilder();
        var next = new char[1];
        while (await reader.ReadAsync(next, token) == 1)
        {
            if (next[0] == '\n')
                return line.ToString().TrimEnd('\r');
            if (line.Length == 4096)
                throw new IOException("A helper message was too long.");
            line.Append(next[0]);
        }
        return line.Length == 0 ? null : line.ToString();
    }

    internal void Release()
    {
        if (Releasing)
            return;
        Releasing = true;
        stopping.Cancel();
        pipe.Dispose();
    }

    public void Dispose()
    {
        Release();
        process.Dispose();
        stopping.Dispose();
    }
}
