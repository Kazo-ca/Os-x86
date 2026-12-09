namespace OsX86.Engine.V86;

/// <summary>
/// The v86 engine: <see cref="WorkerEngine"/> over the Web Worker of <c>wwwroot/engine/v86-worker.js</c>.
/// Adds what only v86 has: the boot of a kernel or a DOS disk on its IDE disks, the VGA text screen
/// and the PS/2 keyboard (<see cref="ITextModeEngine"/>), the virtio-net card
/// (<see cref="INetworkEngine"/>), the screen of a window (<see cref="IScreenEngine"/>, <c>V86Engine.Screen.cs</c>) and the counters of the disks.
/// </summary>
public sealed partial class V86Engine : WorkerEngine, ITextModeEngine, INetworkEngine, IScreenEngine
{
    /// <summary>The version of the vendored v86 (<c>wwwroot/v86/VENDOR.json</c>): images and layers of another major version are refused (decision 169).</summary>
    public const string V86Version = "0.5.473";

    /// <summary>Creates an engine on a worker channel; the worker starts with the first operation.</summary>
    public V86Engine(IEngineWorkerChannel channel)
        : base(channel)
    {
    }


    /// <inheritdoc />
    public event EventHandler<NetworkFramesEventArgs>? FramesReceived;

    /// <inheritdoc />
    public async ValueTask SendFramesAsync(IReadOnlyList<byte[]> frames, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(frames);
        if (frames.Count == 0)
        {
            return;
        }

        EnsureState("send network frames", EngineState.Running, EngineState.Paused);
        await Channel.PostAsync(WorkerProtocol.Net(frames), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The VGA text screen of the guest with its attributes and cursor (blank until the guest writes, frozen in a graphical mode).</summary>
    public async ValueTask<EngineTextScreen> ReadTextScreenAsync(CancellationToken cancellationToken)
    {
        WorkerMessage answer = await QueryAsync(WorkerProtocol.Types.Screen, WorkerProtocol.ReadScreen(), cancellationToken).ConfigureAwait(false);
        return ToTextScreen(answer);
    }

    /// <inheritdoc />
    public async ValueTask SendScancodesAsync(IReadOnlyList<byte> scancodes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scancodes);
        if (scancodes.Count == 0)
        {
            return;
        }

        EnsureState("send keys", EngineState.Running);
        await Channel.PostAsync(WorkerProtocol.Keys(scancodes), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The screen of a <c>screen</c> message; attributes that do not match its size are dropped.</summary>
    internal static EngineTextScreen ToTextScreen(WorkerMessage answer)
    {
        byte[]? attributes = null;
        if (answer.Attributes is { Length: > 0 } encoded)
        {
            try
            {
                attributes = Convert.FromBase64String(encoded);
            }
            catch (FormatException)
            {
                attributes = null;
            }

            if (attributes is not null && attributes.Length != answer.Cols * answer.Rows)
            {
                attributes = null;
            }
        }

        EngineTextCursor? cursor = answer.Cursor is { } c ? new EngineTextCursor(c.Row, c.Col, c.Visible) : null;
        return new EngineTextScreen(answer.Cols, answer.Rows, answer.Lines ?? [], attributes, cursor, answer.Blink, answer.Graphical);
    }

    /// <summary>The counters of the open disks (reads, writes, layer) and of the frame cache.</summary>
    public async ValueTask<EngineDiskStatistics> GetDiskStatisticsAsync(CancellationToken cancellationToken)
    {
        WorkerMessage answer = await QueryAsync(WorkerProtocol.Types.Disks, WorkerProtocol.QueryDisks(), cancellationToken).ConfigureAwait(false);
        var disks = new Dictionary<string, EngineDiskCounters>(StringComparer.Ordinal);
        foreach ((string name, DiskCountersMessage counters) in answer.Disks ?? [])
        {
            LayerCountersMessage layer = counters.Layer ?? new LayerCountersMessage();
            disks[name] = new EngineDiskCounters(counters.Bytes, counters.Reads, counters.BytesRead, counters.Writes, counters.BytesWritten, counters.CompressedBytesRead,
                layer.Mode == "persistent" ? EngineWriteLayerMode.Persistent : EngineWriteLayerMode.Discard, layer.BlocksWritten, layer.LayerBytes);
        }

        CacheCountersMessage? cache = answer.Cache;
        return new EngineDiskStatistics(disks, cache is null ? null : new EngineFrameCacheCounters(cache.CacheBytes, cache.CacheMaxBytes, cache.CacheFrames, cache.Hits, cache.Misses, cache.Evictions));
    }

    private void DeliverFrames(WorkerMessage message)
    {
        if (message.Frames is not { Count: > 0 } encoded)
        {
            return;
        }

        var frames = new List<byte[]>(encoded.Count);
        foreach (string frame in encoded)
        {
            try
            {
                frames.Add(Convert.FromBase64String(frame ?? string.Empty));
            }
            catch (FormatException)
            {
                ReportError(EngineErrorCodes.Protocol, "The worker sent a network frame that is not base64.", fatal: false, fromWorker: false);
                return;
            }
        }

        FramesReceived?.Invoke(this, new NetworkFramesEventArgs(frames));
    }

    /// <inheritdoc />
    private protected override string CreateStartCommand(EngineStartOptions options) =>
        options.Engine == EngineKind.V86
            ? WorkerProtocol.Start(options)
            : throw new ArgumentException($"The v86 engine cannot start {EngineNames.Of(options.Engine)} options.", nameof(options));

    /// <inheritdoc />
    private protected override bool OnEngineMessage(WorkerMessage message)
    {
        switch (message.Type)
        {
            case WorkerProtocol.Types.Net:
                DeliverFrames(message);
                return true;
            case WorkerProtocol.Types.Screen:
            case WorkerProtocol.Types.Disks:
                CompleteQuery(message);
                return true;
            default:
                return false;
        }
    }
}
