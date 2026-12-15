using System.Collections.Concurrent;
using OsX86.Engine.V86;

namespace OsX86.Engine.Unkernel;

/// <summary>
/// The unkernel engine (ADR 0001, ADR 0005): <see cref="WorkerEngine"/> over the Web Worker of
/// <c>wwwroot/engine/unkernel-worker.js</c>, which runs the vendored Linux kernel compiled to
/// WebAssembly with its aarch64 JIT, on a read-only distribution image of the OPFS. The kernel
/// console is the serial port <see cref="ConsoleId.Serial0"/>; logins are terminal sessions
/// (<see cref="IPtyEngine"/>). unkernel cannot pause a guest (<see cref="SupportsPause"/>). Started
/// with <see cref="EngineStartOptions.Network"/>, the guest's connections leave through
/// <c>net-*</c> messages (<see cref="IConnectionNetworkEngine"/>, ADR 0004).
/// </summary>
public sealed class UnkernelEngine : WorkerEngine, IPtyEngine, IConnectionNetworkEngine
{
    /// <summary>The prefix of the network messages, passed on untouched in both directions.</summary>
    private const string NetworkMessagePrefix = "net-";

    /// <summary>The version of the vendored unkernel (<c>wwwroot/unkernel/VENDOR.json</c>): images of another major version are refused (decision 169).</summary>
    public const string UnkernelVersion = "0.3.0";

    private readonly ConcurrentDictionary<int, UnkernelPty> _ptys = new();
    private int _nextPty;

    /// <summary>Creates an engine on a worker channel; the worker starts with the first operation.</summary>
    public UnkernelEngine(IEngineWorkerChannel channel)
        : base(channel)
    {
        StateChanged += OnStateChanged;
    }

    /// <inheritdoc />
    public override bool SupportsPause => false;

    /// <inheritdoc />
    public event EventHandler<NetworkMessageEventArgs>? NetworkMessageReceived;

    /// <inheritdoc />
    public async ValueTask PostNetworkMessageAsync(string json, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(json);
        EnsureState("use the network", EngineState.Running);
        await Channel.PostAsync(json, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>How many terminal sessions are open (for tests and diagnostics).</summary>
    public int OpenPtyCount => _ptys.Count;

    /// <inheritdoc />
    public async ValueTask<IEnginePty> OpenPtyAsync(EnginePtyOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        EnsureState("open a terminal", EngineState.Running);
        int id = Interlocked.Increment(ref _nextPty);
        var pty = new UnkernelPty(this, id);
        _ptys[id] = pty;
        try
        {
            await Channel.PostAsync(UnkernelProtocol.PtyOpen(id, options), cancellationToken).ConfigureAwait(false);
            await pty.Opened.WaitAsync(cancellationToken).ConfigureAwait(false);
            return pty;
        }
        catch (Exception)
        {
            // Not opened, or no longer wanted: the worker hangs up whatever it opened.
            _ptys.TryRemove(id, out _);
            pty.End(-1);
            await TryPostAsync(UnkernelProtocol.PtyClose(id)).ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc />
    private protected override string CreateStartCommand(EngineStartOptions options) =>
        options.Engine == EngineKind.Unkernel
            ? UnkernelProtocol.Start(options)
            : throw new ArgumentException($"The unkernel engine cannot start options of the {EngineNames.Of(options.Engine)} engine.", nameof(options));

    /// <inheritdoc />
    private protected override bool OnEngineMessage(WorkerMessage message, string json)
    {
        if (message.Type.StartsWith(NetworkMessagePrefix, StringComparison.Ordinal))
        {
            NetworkMessageReceived?.Invoke(this, new NetworkMessageEventArgs(json));
            return true;
        }

        return OnEngineMessage(message);
    }

    /// <inheritdoc />
    private protected override bool OnEngineMessage(WorkerMessage message)
    {
        switch (message.Type)
        {
            case WorkerProtocol.Types.PtyOpened:
                if (_ptys.TryGetValue(message.Pty, out UnkernelPty? opened))
                {
                    opened.MarkOpened();
                }

                return true;
            case WorkerProtocol.Types.PtyOutput:
                DeliverPtyOutput(message);
                return true;
            case WorkerProtocol.Types.PtyExit:
                if (_ptys.TryRemove(message.Pty, out UnkernelPty? ended))
                {
                    if (message.Code is { } code)
                    {
                        ended.Fail(new EngineException(code, message.Message ?? "The terminal session failed."));
                    }
                    else
                    {
                        ended.End(message.ExitCode ?? -1);
                    }
                }

                return true;
            default:
                return false;
        }
    }

    /// <inheritdoc />
    private protected override void OnDisposed() => EndAllPtys();

    /// <summary>Posts a command of a session (write, resize, kill), checking that the engine runs.</summary>
    internal async ValueTask PostPtyCommandAsync(string command, CancellationToken cancellationToken)
    {
        EnsureState("use a terminal", EngineState.Running);
        await Channel.PostAsync(command, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Forgets a session its owner disposed, and hangs it up in the guest if it still runs.</summary>
    internal async ValueTask CloseAsync(UnkernelPty pty)
    {
        if (_ptys.TryRemove(pty.Id, out _))
        {
            await TryPostAsync(UnkernelProtocol.PtyClose(pty.Id)).ConfigureAwait(false);
        }
    }

    private void DeliverPtyOutput(WorkerMessage message)
    {
        if (!_ptys.TryGetValue(message.Pty, out UnkernelPty? pty))
        {
            return; // output that was in flight when the session was closed
        }

        try
        {
            pty.Deliver(Convert.FromBase64String(message.Data ?? string.Empty));
        }
        catch (FormatException)
        {
            ReportError(EngineErrorCodes.Protocol, $"The worker sent output for terminal {message.Pty} that is not base64.", fatal: false, fromWorker: false);
        }
    }

    private void OnStateChanged(object? sender, EngineStateChangedEventArgs e)
    {
        if (e.Current == EngineState.Stopped)
        {
            EndAllPtys(); // the guest is gone, and its programs with it
        }
    }

    private void EndAllPtys()
    {
        foreach (int id in _ptys.Keys)
        {
            if (_ptys.TryRemove(id, out UnkernelPty? pty))
            {
                pty.End(-1);
            }
        }
    }

    private async ValueTask TryPostAsync(string command)
    {
        try
        {
            if (State is EngineState.Running)
            {
                await Channel.PostAsync(command, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is EngineException or ObjectDisposedException or InvalidOperationException)
        {
            // The worker is gone or stopping: the session ends with it.
        }
    }
}
