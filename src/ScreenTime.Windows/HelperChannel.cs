using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;

namespace ScreenTime;

// The child's end of the service pipe, used by the tray and the lock screen: messages are written in order,
// and the newest status from the service is read.
internal sealed class HelperChannel<TStatus> : IDisposable where TStatus : class
{
    private readonly NamedPipeClientStream pipe;
    private readonly StreamReader reader;
    private readonly StreamWriter writer;
    private Task<string?> read;
    private Task? write;

    internal HelperChannel(string name)
    {
        // Ask only for the access the service's pipe rule grants the child.
        pipe = new(".", name, PipeAccessRights.ReadData | PipeAccessRights.WriteData | PipeAccessRights.Synchronize,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None);
        pipe.Connect(5000);
        reader = new StreamReader(pipe, leaveOpen: true);
        writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
        read = reader.ReadLineAsync();
    }

    internal void Send(HelperMessage message)
    {
        var line = JsonSerializer.Serialize(message, Messages.Json);
        write = WriteAfter(write, line);
    }

    private async Task WriteAfter(Task? previous, string line)
    {
        if (previous is not null)
            await previous.ConfigureAwait(false);
        await writer.WriteLineAsync(line).ConfigureAwait(false);
    }

    // Returns false once the service closes the pipe. Status is null when nothing new has arrived.
    internal bool Poll(out TStatus? status)
    {
        status = null;
        if (write?.IsCompleted == true)
        {
            write.GetAwaiter().GetResult();
            write = null;
        }
        if (!read.IsCompleted)
            return true;
        if (read.GetAwaiter().GetResult() is not { } line)
            return false;
        read = reader.ReadLineAsync();
        status = JsonSerializer.Deserialize<TStatus>(line, Messages.Json) ??
            throw new InvalidDataException("Missing status.");
        return true;
    }

    public void Dispose()
    {
        reader.Dispose();
        writer.Dispose();
        pipe.Dispose();
    }
}
