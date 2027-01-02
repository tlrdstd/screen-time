using System.ComponentModel;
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
    internal uint? ExitCode => Sessions.GetExitCodeProcess(process, out var code) && code != StillActive ? code : null;
    internal bool Failed => !Releasing && exchange.IsCompleted;
    internal bool Releasing { get; private set; }

    // Starts the child's tray or lock screen as the child, and lets only the child and SYSTEM use the pipe.
    internal Helper(uint session, CancellationToken token, SecurityIdentifier child, bool tray)
    {
        Session = session;
        kind = tray ? "Tray" : "Lock screen";
        var name = Guid.NewGuid().ToString("N");
        var security = new PipeSecurity();
        security.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new(child, PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize,
            AccessControlType.Allow));
        pipe = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 0, 0, security);
        try { process = Sessions.StartAsChild(session, tray ? "--tray" : "--helper", name); }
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

// Keeps one tray or lock screen running in the given session. After an unexpected exit or a failed launch it
// waits 5 s, and it logs at most once every 10 minutes.
internal sealed class Supervisor(SecurityIdentifier child, bool tray) : IDisposable
{
    private readonly string kind = tray ? "tray" : "lock screen";
    private double launchAfter;
    private DateTime logAfter;

    internal Helper? Current { get; private set; }

    // Returns the running helper, or null while none can take status or requests. A different or null session
    // stops it; a new one starts only when launch is true.
    internal Helper? Keep(uint? session, double clock, CancellationToken token, bool launch = true)
    {
        if (Current is { } helper)
        {
            if (!helper.Releasing && (helper.Failed || helper.ExitCode is not null))
            {
                Warn($"The {kind} stopped unexpectedly (exit code {helper.ExitCode?.ToString() ?? "none"}).");
                launchAfter = clock + 5;
            }
            if (session != helper.Session || helper.Failed)
                helper.Release();
            if (helper.ExitCode is not null)
            {
                helper.Dispose();
                Current = null;
            }
        }
        if (launch && session is { } target && Current is null && clock >= launchAfter)
        {
            try
            {
                Current = new Helper(target, token, child, tray);
            }
            catch (Exception e) when (e is Win32Exception or IOException or ArgumentException or
                UnauthorizedAccessException)
            {
                Warn($"Could not launch the {kind}: {e.Message}");
                launchAfter = clock + 5;
            }
        }
        return Current is { Releasing: false } running ? running : null;
    }

    private void Warn(string message)
    {
        if (DateTime.UtcNow < logAfter)
            return;
        Program.Log(message);
        logAfter = DateTime.UtcNow.AddMinutes(10);
    }

    public void Dispose() => Current?.Dispose();
}
