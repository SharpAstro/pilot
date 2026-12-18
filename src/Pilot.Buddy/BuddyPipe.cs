using System.IO.Pipes;
using System.Text;

namespace Pilot.Buddy;

/// <summary>
/// The running buddy's pipe: awaits a connection (no polling), reads one call, hands it to the relay and writes the answer. Ends with its token.
/// </summary>
public sealed class BuddyPipeServer(string pipeName, BuddyRelay relay)
{
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await pipe.DisposeAsync().ConfigureAwait(false);
                return;
            }
            _ = ServeAsync(pipe, cancellationToken);
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken cancellationToken)
    {
        await using (pipe)
        {
            try
            {
                using var reader = new StreamReader(pipe, Encoding.UTF8, false, 1024, leaveOpen: true);
                await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };
                var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    return;
                }
                var answer = BuddyWire.ReadCall(line) is { } call ? relay.Handle(call) : new BuddyAnswer(false, "the buddy could not read the call");
                await writer.WriteLineAsync(BuddyWire.Write(answer).AsMemory(), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            {
                // The caller went away or the buddy is closing: nothing to answer.
            }
        }
    }
}
