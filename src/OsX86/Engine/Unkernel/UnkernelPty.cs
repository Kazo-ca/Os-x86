using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace OsX86.Engine.Unkernel;

/// <summary>
/// One terminal session of an <see cref="UnkernelEngine"/>: the output the worker forwards is queued
/// until read (the worker keeps reading the guest's pty, so the guest never blocks on a slow host);
/// writes, resizes and kills are posted to the worker.
/// </summary>
internal sealed class UnkernelPty : IEnginePty
{
    private readonly UnkernelEngine _engine;
    private readonly Channel<ReadOnlyMemory<byte>> _output = Channel.CreateUnbounded<ReadOnlyMemory<byte>>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
    private readonly TaskCompletionSource _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<int> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _disposed;

    /// <summary>Creates the session object before the worker opens it.</summary>
    public UnkernelPty(UnkernelEngine engine, int id)
    {
        _engine = engine;
        Id = id;
    }

    /// <summary>The id the commands and messages carry.</summary>
    public int Id { get; }

    /// <summary>Completes when the worker says the program runs; fails when it could not start it.</summary>
    public Task Opened => _opened.Task;

    /// <inheritdoc />
    public Task<int> Exited => _exited.Task;

    /// <inheritdoc />
    public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutputAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        while (await _output.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            while (_output.Reader.TryRead(out ReadOnlyMemory<byte> chunk))
            {
                yield return chunk;
            }
        }
    }

    /// <inheritdoc />
    public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        EnsureOpen("write to");
        return data.IsEmpty ? ValueTask.CompletedTask : _engine.PostPtyCommandAsync(UnkernelProtocol.PtyWrite(Id, data.Span), cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask ResizeAsync(int columns, int rows, CancellationToken cancellationToken)
    {
        EnginePtyOptions.ValidateSize(columns, rows);
        EnsureOpen("resize");
        return _engine.PostPtyCommandAsync(UnkernelProtocol.PtyResize(Id, columns, rows), cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask KillAsync(CancellationToken cancellationToken) =>
        _exited.Task.IsCompleted ? ValueTask.CompletedTask : _engine.PostPtyCommandAsync(UnkernelProtocol.PtyKill(Id), cancellationToken);

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _engine.CloseAsync(this).ConfigureAwait(false);
        End(-1);
    }

    /// <summary>The worker opened the session.</summary>
    internal void MarkOpened() => _opened.TrySetResult();

    /// <summary>Output of the program.</summary>
    internal void Deliver(byte[] bytes)
    {
        if (bytes.Length > 0)
        {
            _output.Writer.TryWrite(bytes);
        }
    }

    /// <summary>The program ended (or the engine stopped: -1): the output ends after what was queued.</summary>
    internal void End(int exitCode)
    {
        _opened.TrySetException(new EngineException(EngineErrorCodes.PtyFailed, "The terminal session ended before it opened."));
        _ = _opened.Task.Exception; // observed: an open nobody awaits any more must not fault the finalizer
        _exited.TrySetResult(exitCode);
        _output.Writer.TryComplete();
    }

    /// <summary>The worker could not open the session, or it failed.</summary>
    internal void Fail(EngineException exception)
    {
        if (_opened.TrySetException(exception))
        {
            _ = _opened.Task.Exception;
        }

        _exited.TrySetResult(-1);
        _output.Writer.TryComplete();
    }

    private void EnsureOpen(string what)
    {
        if (_exited.Task.IsCompleted)
        {
            throw new EngineStateException(EngineOperation.Write, _engine.State, $"Cannot {what} terminal {Id}: its program has ended.");
        }
    }
}
