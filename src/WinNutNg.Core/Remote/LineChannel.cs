using System.IO.Pipes;
using System.Text;
using System.Threading.Channels;
using WinNutNg.Nut;

namespace WinNutNg.Core.Remote;

/// <summary>
/// One end of the pipe as lines of text. Reads are bounded by <see cref="ServiceProtocol.MaxLineLength"/>. Writes go
/// through a bounded queue drained by one task, so a client that stops reading can't block whoever sends to it.
/// </summary>
internal sealed class LineChannel : IAsyncDisposable
{
    private const int OutboxCapacity = 2_000;

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private readonly PipeStream _pipe;
    private readonly LineReader _reader;
    private readonly StreamWriter _writer;
    private readonly Channel<string> _outbox = Channel.CreateBounded<string>(new BoundedChannelOptions(OutboxCapacity)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.Wait,
    });

    private readonly Task _writing;

    public LineChannel(PipeStream pipe)
    {
        _pipe = pipe;
        _reader = new LineReader(new StreamReader(pipe, Utf8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true));
        _writer = new StreamWriter(pipe, Utf8, bufferSize: 4096, leaveOpen: true) { NewLine = "\n" };
        _writing = Task.Run(WriteLoopAsync);
    }

    /// <summary>Queues a line. False when the queue is full (the other side stopped reading) or the channel is closed.</summary>
    public bool TrySend(string line) => _outbox.Writer.TryWrite(line);

    /// <summary>The next line, or null at the end of the stream.</summary>
    /// <exception cref="InvalidDataException">The line is longer than <see cref="ServiceProtocol.MaxLineLength"/>.</exception>
    public async Task<string?> ReadLineAsync(CancellationToken cancellationToken)
    {
        var result = await _reader.ReadLineAsync(ServiceProtocol.MaxLineLength, cancellationToken).ConfigureAwait(false);
        return result switch
        {
            LineReader.Result.Line line => line.Text,
            LineReader.Result.TooLong => throw new InvalidDataException("A message from the other end of the pipe is too long."),
            _ => null,
        };
    }

    private async Task WriteLoopAsync()
    {
        try
        {
            await foreach (var line in _outbox.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                await _writer.WriteLineAsync(line).ConfigureAwait(false);
                if (!_outbox.Reader.TryPeek(out _))
                {
                    await _writer.FlushAsync().ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The other end went away; the reader notices and closes the channel.
            _outbox.Writer.TryComplete();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _outbox.Writer.TryComplete();

        // Let queued lines go out briefly (a reply to the last request), then cut the pipe.
        await _writing.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await _pipe.DisposeAsync().ConfigureAwait(false);
        await _writing.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
}
