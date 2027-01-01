using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;

namespace ScreenTime;

internal sealed class Helper : IDisposable
{
    private readonly Process process;
    private readonly NamedPipeServerStream pipe;
    private readonly CancellationTokenSource stopping;
    private readonly Task exchange;
    private ScreenStatus? status;
    private int request;
    private volatile bool ready;

    internal uint Session { get; }
    internal bool Ready => ready;
    internal bool Exited => process.HasExited;
    internal bool Failed => !Releasing && exchange.IsCompleted;
    internal bool Releasing { get; private set; }

    internal Helper(uint session, CancellationToken token)
    {
        Session = session;
        var name = Guid.NewGuid().ToString("N");
        pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try { process = Sessions.StartHelper(session, name); }
        catch
        {
            pipe.Dispose();
            throw;
        }
        stopping = CancellationTokenSource.CreateLinkedTokenSource(token);
        exchange = Exchange(stopping.Token);
    }

    internal void SetStatus(ScreenStatus value) => Volatile.Write(ref status, value);
    internal int? TakeRequest() => Interlocked.Exchange(ref request, 0) is var n && n != 0 ? n : null;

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
            var read = reader.ReadLineAsync(token).AsTask();
            ScreenStatus? sent = null;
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
                        Interlocked.CompareExchange(ref request, message.Minutes, 0);
                    read = reader.ReadLineAsync(token).AsTask();
                }
                var value = Volatile.Read(ref status);
                if (value is not null && sent != value)
                {
                    await writer.WriteLineAsync(JsonSerializer.Serialize(value, Messages.Json).AsMemory(), token);
                    sent = value;
                }
            } while (await timer.WaitForNextTickAsync(token));
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or JsonException or ObjectDisposedException)
        {
            if (!token.IsCancellationRequested)
                Program.Log($"Lock screen communication ended: {e.Message}");
        }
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
