using OsX86.Engine.V86;

namespace OsX86.Engine;

/// <summary>
/// An engine that runs its emulator in a Web Worker (ADR 0001: v86 and unkernel), reached through an
/// <see cref="IEngineWorkerChannel"/> that carries the JSON worker protocol. Keeps the state the
/// worker reports, turns its errors into exceptions of the pending operation, and routes the console
/// bytes. One operation (start, stop, pause, resume) is pending at a time; a stop may pre-empt the
/// others. Events are raised after the pending operation has been completed, outside the lock. The
/// engines add their <c>start</c> command and the messages only they know.
/// </summary>
public abstract class WorkerEngine : IEngine
{
    private readonly IEngineWorkerChannel _channel;
    private readonly Lock _lock = new();
    private readonly Dictionary<ConsoleId, V86Console> _consoles = [];
    private readonly Dictionary<string, Queue<TaskCompletionSource<WorkerMessage>>> _queries = new(StringComparer.Ordinal);
    private PendingOperation? _pending;
    private Task? _channelStart;
    private bool _disposed;
    private bool _workerReady;
    private EngineErrorEventArgs? _lastError;
    private EngineState _state;

    /// <summary>Creates an engine on a worker channel; the worker starts with the first operation.</summary>
    private protected WorkerEngine(IEngineWorkerChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        _channel = channel;
    }

    /// <inheritdoc />
    public EngineState State
    {
        get
        {
            lock (_lock)
            {
                return _state;
            }
        }
    }

    /// <summary>Whether the worker reported that its emulator is loaded.</summary>
    public bool WorkerReady
    {
        get
        {
            lock (_lock)
            {
                return _workerReady;
            }
        }
    }

    /// <summary>The last error the worker reported, if any (cleared by a start).</summary>
    public EngineErrorEventArgs? LastError
    {
        get
        {
            lock (_lock)
            {
                return _lastError;
            }
        }
    }

    /// <inheritdoc />
    public event EventHandler<EngineStateChangedEventArgs>? StateChanged;

    /// <inheritdoc />
    public event EventHandler<EngineErrorEventArgs>? ErrorReported;

    /// <inheritdoc />
    public event EventHandler<ScreenSizeChangedEventArgs>? ScreenSizeChanged;

    /// <inheritdoc />
    public async ValueTask StartAsync(EngineStartOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        await RunOperationAsync(EngineOperation.Start, CreateStartCommand(options), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask StopAsync(CancellationToken cancellationToken) =>
        RunOperationAsync(EngineOperation.Stop, WorkerProtocol.Stop(), cancellationToken);

    /// <inheritdoc />
    /// <exception cref="EngineException">Code <see cref="EngineErrorCodes.PauseUnsupported"/>: the emulator cannot suspend its guest.</exception>
    public ValueTask PauseAsync(CancellationToken cancellationToken)
    {
        EnsurePauseSupported();
        return RunOperationAsync(EngineOperation.Pause, WorkerProtocol.Pause(), cancellationToken);
    }

    /// <inheritdoc />
    /// <exception cref="EngineException">Code <see cref="EngineErrorCodes.PauseUnsupported"/>: the emulator cannot suspend its guest.</exception>
    public ValueTask ResumeAsync(CancellationToken cancellationToken)
    {
        EnsurePauseSupported();
        return RunOperationAsync(EngineOperation.Resume, WorkerProtocol.Resume(), cancellationToken);
    }

    /// <summary>Whether the emulator can suspend its guest (v86 can, unkernel cannot).</summary>
    public virtual bool SupportsPause => true;

    /// <inheritdoc />
    public IEngineConsole GetConsole(ConsoleId id)
    {
        if (!id.IsValid)
        {
            throw new ArgumentException($"The engine has no console port {id.Kind} {id.Index}.", nameof(id));
        }

        lock (_lock)
        {
            if (!_consoles.TryGetValue(id, out V86Console? console))
            {
                console = new V86Console(id, WriteToGuestAsync);
                _consoles.Add(id, console);
            }

            return console;
        }
    }

    /// <inheritdoc />
    public async ValueTask AttachDisplayAsync(object canvas, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        await EnsureChannelAsync(cancellationToken).ConfigureAwait(false);
        await _channel.AttachCanvasAsync(canvas, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DetachDisplayAsync(CancellationToken cancellationToken)
    {
        await EnsureChannelAsync(cancellationToken).ConfigureAwait(false);
        await _channel.DetachCanvasAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Posts a query and waits for its answer. The worker answers queries of a type in the order it
    /// received them, so a query stays in its queue once posted, even cancelled: its answer is then
    /// consumed and dropped instead of reaching the next caller.
    /// </summary>
    private protected async ValueTask<WorkerMessage> QueryAsync(string answerType, string command, CancellationToken cancellationToken)
    {
        await EnsureChannelAsync(cancellationToken).ConfigureAwait(false);
        var answer = new TaskCompletionSource<WorkerMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_queries.TryGetValue(answerType, out Queue<TaskCompletionSource<WorkerMessage>>? queue))
            {
                queue = new Queue<TaskCompletionSource<WorkerMessage>>();
                _queries.Add(answerType, queue);
            }

            queue.Enqueue(answer);
        }

        try
        {
            await _channel.PostAsync(command, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            lock (_lock)
            {
                Queue<TaskCompletionSource<WorkerMessage>> queue = _queries[answerType];
                _queries[answerType] = new Queue<TaskCompletionSource<WorkerMessage>>(queue.Where(pending => !ReferenceEquals(pending, answer)));
            }

            throw;
        }

        return await answer.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private protected void CompleteQuery(WorkerMessage message)
    {
        TaskCompletionSource<WorkerMessage>? answer = null;
        lock (_lock)
        {
            if (_queries.TryGetValue(message.Type, out Queue<TaskCompletionSource<WorkerMessage>>? queue))
            {
                queue.TryDequeue(out answer);
            }
        }

        answer?.TrySetResult(message); // an answer nobody asked for is dropped
    }

    /// <summary>The channel to the worker.</summary>
    private protected IEngineWorkerChannel Channel => _channel;

    /// <summary>The <c>start</c> command of this engine's worker for <paramref name="options"/> (already validated).</summary>
    private protected abstract string CreateStartCommand(EngineStartOptions options);

    /// <summary>Handles a message type the common protocol does not know; <see langword="false"/> when the engine does not know it either.</summary>
    private protected abstract bool OnEngineMessage(WorkerMessage message);

    /// <summary>
    /// Like <see cref="OnEngineMessage(WorkerMessage)"/>, with the message as the worker posted it,
    /// for an engine that passes some messages on untouched (unkernel's <c>net-*</c>).
    /// </summary>
    private protected virtual bool OnEngineMessage(WorkerMessage message, string json) => OnEngineMessage(message);

    /// <summary>Called once when the engine is disposed, after the pending operation and the consoles were ended.</summary>
    private protected virtual void OnDisposed()
    {
    }

    private void EnsurePauseSupported()
    {
        if (!SupportsPause)
        {
            throw new EngineException(EngineErrorCodes.PauseUnsupported, "This engine cannot pause its guest: stop it instead.");
        }
    }

    /// <summary>
    /// Throws unless the engine is in one of <paramref name="allowed"/>: what an operation that is not a
    /// state change (keys, frames, a terminal) checks before it posts. <paramref name="what"/> completes
    /// "Cannot ..." in the message.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The engine is disposed.</exception>
    /// <exception cref="EngineStateException">The engine is in another state.</exception>
    private protected void EnsureState(string what, params EngineState[] allowed)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (Array.IndexOf(allowed, _state) < 0)
            {
                throw new EngineStateException(EngineOperation.Write, _state, $"Cannot {what}: the engine is {Name(_state)}.");
            }
        }
    }

    /// <summary>
    /// Ends the engine: the worker is terminated (no clean stop: call <see cref="StopAsync"/> first
    /// when the guest matters), the pending operation fails with <see cref="EngineErrorCodes.Disposed"/>,
    /// every console reader completes, and a last <see cref="StateChanged"/> reports <see cref="EngineState.Stopped"/>.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        Task? channelStart;
        PendingOperation? pending;
        EngineStateChangedEventArgs? change;
        V86Console[] consoles;
        TaskCompletionSource<WorkerMessage>[] queries;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            channelStart = _channelStart;
            pending = _pending;
            _pending = null;
            SetStateUnsafe(EngineState.Stopped, "disposed", out change);
            consoles = [.. _consoles.Values];
            queries = [.. _queries.Values.SelectMany(static queue => queue)];
            _queries.Clear();
        }

        pending?.Completion.TrySetException(new EngineException(EngineErrorCodes.Disposed, "The engine was disposed."));
        OnDisposed();
        foreach (TaskCompletionSource<WorkerMessage> query in queries)
        {
            query.TrySetException(new EngineException(EngineErrorCodes.Disposed, "The engine was disposed."));
        }
        foreach (V86Console console in consoles)
        {
            console.Complete();
        }

        if (channelStart is not null)
        {
            try
            {
                await channelStart.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The channel never started: nothing to dispose on its side.
                channelStart = null;
            }

            if (channelStart is not null)
            {
                await _channel.DisposeAsync().ConfigureAwait(false);
            }
        }

        if (change is not null)
        {
            StateChanged?.Invoke(this, change);
        }
    }

    /// <summary>Handles a message posted by the worker (the callback given to the channel).</summary>
    internal ValueTask OnWorkerMessageAsync(string json)
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return ValueTask.CompletedTask;
            }
        }

        WorkerMessage message;
        try
        {
            message = WorkerProtocol.Parse(json);
        }
        catch (EngineException exception)
        {
            ReportError(exception.Code, exception.Message, fatal: false, fromWorker: false);
            return ValueTask.CompletedTask;
        }

        switch (message.Type)
        {
            case WorkerProtocol.Types.Ready:
                lock (_lock)
                {
                    _workerReady = true;
                }

                break;
            case WorkerProtocol.Types.State:
                if (EngineStateMachine.TryParse(message.State, out EngineState state))
                {
                    ReportState(state, message.Reason);
                }
                else
                {
                    ReportError(EngineErrorCodes.Protocol, $"The worker reported an unknown state '{message.State}'.", fatal: false, fromWorker: false);
                }

                break;
            case WorkerProtocol.Types.Error:
                ReportError(message.Code ?? EngineErrorCodes.WorkerError, message.Message ?? "unknown error", message.Fatal, fromWorker: true);
                break;
            case WorkerProtocol.Types.Console:
                DeliverConsole(message);
                break;
            case WorkerProtocol.Types.ScreenSize:
                if (message.Cols > 0 && message.Rows > 0 && message.Bpp >= 0)
                {
                    var size = new ScreenSizeChangedEventArgs(message.Cols, message.Rows, message.Bpp);
                    lock (_lock)
                    {
                        OnScreenSizeUnsafe(size);
                    }

                    ScreenSizeChanged?.Invoke(this, size);
                }
                else
                {
                    ReportError(EngineErrorCodes.Protocol, $"The worker reported an impossible screen size {message.Cols}x{message.Rows}x{message.Bpp}.", fatal: false, fromWorker: false);
                }

                break;
            case WorkerProtocol.Types.Event:
            case WorkerProtocol.Types.Benchmark:
                break;
            default:
                if (!OnEngineMessage(message, json))
                {
                    ReportError(EngineErrorCodes.Protocol, $"The worker sent an unknown message type '{message.Type}'.", fatal: false, fromWorker: false);
                }

                break;
        }

        return ValueTask.CompletedTask;
    }

    private async ValueTask RunOperationAsync(EngineOperation operation, string command, CancellationToken cancellationToken)
    {
        if (operation == EngineOperation.Stop)
        {
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_state == EngineState.Stopped)
                {
                    return; // nothing to stop, and no reason to start the worker for it
                }
            }
        }

        await EnsureChannelAsync(cancellationToken).ConfigureAwait(false);
        (PendingOperation? pending, bool post, EngineState previous, EngineStateChangedEventArgs? change, PendingOperation? preempted) = BeginOperation(operation);
        preempted?.Completion.TrySetException(new EngineException(EngineErrorCodes.Stopped, $"The {Name(preempted.Operation)} was abandoned by a stop."));
        if (change is not null)
        {
            StateChanged?.Invoke(this, change);
        }

        if (pending is null)
        {
            return; // nothing to do: stopping an engine that is already stopped
        }

        bool posted = false;
        try
        {
            if (post)
            {
                await _channel.PostAsync(command, cancellationToken).ConfigureAwait(false);
            }

            posted = true;
            await pending.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Cancelled, or the channel could not post: the operation is abandoned here. When the
            // command never reached the worker, the engine is still what it was; otherwise the
            // worker goes on and its next reports bring the state up to date.
            EngineStateChangedEventArgs? rollback = null;
            lock (_lock)
            {
                if (ReferenceEquals(_pending, pending))
                {
                    _pending = null;
                    if (!posted)
                    {
                        SetStateUnsafe(previous, "not-sent", out rollback);
                    }
                }
            }

            if (rollback is not null)
            {
                StateChanged?.Invoke(this, rollback);
            }

            throw;
        }
    }

    /// <summary>
    /// Checks and registers an operation under the lock. Returns the pending operation to await
    /// (<see langword="null"/> for a no-op), whether a command must be posted (a stop that joins a
    /// stop already under way posts nothing), the state before the request, the transient change
    /// to raise, and the operation a stop pre-empted.
    /// </summary>
    private (PendingOperation? Pending, bool Post, EngineState Previous, EngineStateChangedEventArgs? Change, PendingOperation? Preempted) BeginOperation(EngineOperation operation)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            EngineState previous = _state;
            if (operation == EngineOperation.Stop)
            {
                if (_state == EngineState.Stopped)
                {
                    return (null, false, previous, null, null);
                }

                if (_pending is { Operation: EngineOperation.Stop } stopping)
                {
                    return (stopping, false, previous, null, null);
                }

                if (_state == EngineState.Stopping)
                {
                    // The worker is stopping on its own: wait for it without asking again.
                    _pending = new PendingOperation(EngineOperation.Stop, EngineState.Stopped);
                    return (_pending, false, previous, null, null);
                }
            }

            if (!EngineStateMachine.CanRequest(_state, operation))
            {
                throw new EngineStateException(operation, _state);
            }

            PendingOperation? preempted = null;
            if (_pending is not null)
            {
                if (operation != EngineOperation.Stop)
                {
                    throw new EngineStateException(operation, _state, $"Cannot {Name(operation)} the engine: a {Name(_pending.Operation)} is in progress.");
                }

                preempted = _pending;
            }

            if (operation == EngineOperation.Start)
            {
                _lastError = null;
            }

            _pending = new PendingOperation(operation, EngineStateMachine.TargetState(operation));
            EngineStateChangedEventArgs? change = null;
            EngineState transient = EngineStateMachine.TransientState(operation);
            if (transient != _state)
            {
                SetStateUnsafe(transient, null, out change);
            }

            return (_pending, true, previous, change, preempted);
        }
    }

    private protected async Task EnsureChannelAsync(CancellationToken cancellationToken)
    {
        Task start;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _channelStart ??= _channel.StartAsync(OnWorkerMessageAsync, CancellationToken.None).AsTask();
            start = _channelStart;
        }

        try
        {
            await start.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (start.IsFaulted)
        {
            lock (_lock)
            {
                if (ReferenceEquals(_channelStart, start))
                {
                    _channelStart = null; // the next operation tries again
                }
            }

            throw;
        }
    }

    private async ValueTask WriteToGuestAsync(ConsoleId console, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!EngineStateMachine.CanRequest(_state, EngineOperation.Write))
            {
                throw new EngineStateException(EngineOperation.Write, _state, $"Cannot write to {console}: the engine is {Name(_state)}.");
            }
        }

        await _channel.PostAsync(WorkerProtocol.Write(console, data.Span), cancellationToken).ConfigureAwait(false);
    }

    private void DeliverConsole(WorkerMessage message)
    {
        if (!ConsoleId.TryParse(message.Channel, out ConsoleId id))
        {
            ReportError(EngineErrorCodes.Protocol, $"The worker sent console data for an unknown channel '{message.Channel}'.", fatal: false, fromWorker: false);
            return;
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(message.Data ?? string.Empty);
        }
        catch (FormatException)
        {
            ReportError(EngineErrorCodes.Protocol, $"The worker sent console data for {id} that is not base64.", fatal: false, fromWorker: false);
            return;
        }

        ((V86Console)GetConsole(id)).Deliver(bytes);
    }

    private void ReportState(EngineState reported, string? reason)
    {
        EngineStateChangedEventArgs? change;
        EngineErrorEventArgs? illegal = null;
        PendingOperation? completed = null;
        PendingOperation? failed = null;
        V86Console[] consoles = [];
        lock (_lock)
        {
            if (!EngineStateMachine.IsLegalReport(_state, reported))
            {
                illegal = new EngineErrorEventArgs(EngineErrorCodes.Protocol, $"The worker reported {Name(reported)} while the engine was {Name(_state)}.", fatal: false);
                _lastError = illegal;
            }

            SetStateUnsafe(reported, reason, out change);
            if (_pending is not null)
            {
                if (_pending.Target == reported)
                {
                    completed = _pending;
                    _pending = null;
                }
                else if (reported == EngineState.Stopped)
                {
                    failed = _pending;
                    _pending = null;
                }
            }

            if (reported == EngineState.Stopped && change is not null)
            {
                consoles = [.. _consoles.Values];
            }
        }

        // The guest's last partial line (a prompt) becomes a line when the engine stops.
        foreach (V86Console console in consoles)
        {
            console.FlushPendingLine();
        }

        completed?.Completion.TrySetResult();
        failed?.Completion.TrySetException(new EngineException(
            EngineErrorCodes.Stopped,
            failed.Error is { } error
                ? $"The engine stopped ({reason ?? "no reason"}) during the {Name(failed.Operation)}: {error.Code}: {error.Message}"
                : $"The engine stopped ({reason ?? "no reason"}) before the {Name(failed.Operation)} completed."));

        if (illegal is not null)
        {
            ErrorReported?.Invoke(this, illegal);
        }

        if (change is not null)
        {
            StateChanged?.Invoke(this, change);
        }
    }

    /// <summary>
    /// Records an error. An error the worker reports fails the pending operation when it is fatal
    /// or refuses the operation (<see cref="EngineErrorCodes.InvalidState"/>); an error found on
    /// this side (a message that does not parse) is only reported.
    /// </summary>
    private protected void ReportError(string code, string message, bool fatal, bool fromWorker)
    {
        var error = new EngineErrorEventArgs(code, message, fatal);
        PendingOperation? failed = null;
        EngineStateChangedEventArgs? change = null;
        lock (_lock)
        {
            _lastError = error;
            if (_pending is not null && fromWorker)
            {
                _pending.Error ??= error;
                if (fatal || code == EngineErrorCodes.InvalidState)
                {
                    failed = _pending;
                    _pending = null;
                    if (!fatal && failed.Operation == EngineOperation.Start)
                    {
                        // The worker refused to start: nothing was created, the engine is still stopped.
                        SetStateUnsafe(EngineState.Stopped, "refused", out change);
                    }
                }
            }
        }

        failed?.Completion.TrySetException(new EngineException(code, message));
        ErrorReported?.Invoke(this, error);
        if (change is not null)
        {
            StateChanged?.Invoke(this, change);
        }
    }

    private void SetStateUnsafe(EngineState state, string? reason, out EngineStateChangedEventArgs? change)
    {
        change = null;
        if (_state == state)
        {
            return;
        }

        change = new EngineStateChangedEventArgs(_state, state, reason);
        _state = state;
        OnStateChangedUnsafe(state);
    }

    /// <summary>The lock of the engine's state, for the parts of an engine that keep state of their own (the v86 screen).</summary>
    private protected Lock SyncRoot => _lock;

    /// <summary>The current state; read under <see cref="SyncRoot"/>.</summary>
    private protected EngineState StateUnsafe => _state;

    /// <summary>Whether the engine was disposed; read under <see cref="SyncRoot"/>.</summary>
    private protected bool IsDisposedUnsafe => _disposed;

    /// <summary>Called under the lock when the worker reports a screen size, before <see cref="ScreenSizeChanged"/> is raised.</summary>
    private protected virtual void OnScreenSizeUnsafe(ScreenSizeChangedEventArgs size)
    {
    }

    /// <summary>Called under the lock each time the state changes (a new start begins in <see cref="EngineState.Starting"/>).</summary>
    private protected virtual void OnStateChangedUnsafe(EngineState state)
    {
    }

    private protected static string Name(EngineOperation operation) => operation.ToString().ToLowerInvariant();

    private protected static string Name(EngineState state) => state.ToString().ToLowerInvariant();

    private sealed class PendingOperation(EngineOperation operation, EngineState target)
    {
        public EngineOperation Operation { get; } = operation;

        public EngineState Target { get; } = target;

        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The first error the worker reported while this operation was pending.</summary>
        public EngineErrorEventArgs? Error { get; set; }
    }
}
