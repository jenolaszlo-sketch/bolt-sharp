using BoltSharp.Framing;
using BoltSharp.Sessions;

namespace BoltSharp.Transport;

/// <summary>One framed read at a time, with bounded request lookahead during provider execution.</summary>
internal sealed class BoltConnectionReadAhead(
    Stream stream,
    BoltTcpServerOptions options,
    CancellationToken shutdownToken)
{
    private readonly BoltMessageReader _reader = new(stream, options.FramingLimits);
    private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
    private readonly Queue<byte[]> _buffered = new();
    private long _bufferedBytes;
    private Task<byte[]?>? _pending;
    private bool _stopped;

    internal Task<byte[]?> ReadPending() => _pending ??= _reader.ReadMessageAsync(_stop.Token).AsTask();

    internal async Task<byte[]?> TakePendingAsync()
    {
        var result = await ReadPending().ConfigureAwait(false);
        _pending = null;
        return result;
    }

    internal async Task<byte[]?> ReadNextAsync()
    {
        if (TryDequeue(out var message))
        {
            return message;
        }

        // Lookahead by itself must not apply the idle read timeout to a running query.
        _stop.CancelAfter(options.MessageReadTimeout);
        var result = await TakePendingAsync().ConfigureAwait(false);
        _stop.CancelAfter(Timeout.InfiniteTimeSpan);
        return result;
    }

    internal bool TryBuffer(byte[] message)
    {
        if (_buffered.Count == BoltSessionOptions.Default.MaxBatchSize ||
            _bufferedBytes + message.Length > options.FramingLimits.MaxMessageSize)
        {
            return false;
        }

        _buffered.Enqueue(message);
        _bufferedBytes += message.Length;
        return true;
    }

    internal bool TryDequeue([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out byte[]? message)
    {
        if (!_buffered.TryDequeue(out message))
        {
            return false;
        }

        _bufferedBytes -= message.Length;
        return true;
    }

    internal async Task StopAsync()
    {
        if (_stopped)
        {
            return;
        }

        _stopped = true;
        try
        {
            _stop.Cancel();
            if (_pending is not null)
            {
                await _pending.ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // A speculative read no longer participates in protocol dispatch. Observe its
            // outcome without replacing the transport's already chosen terminal outcome.
        }
        finally
        {
            _pending = null;
            _buffered.Clear();
            _stop.Dispose();
        }
    }
}
