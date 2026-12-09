using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace OsX86.Network;

/// <summary>
/// Carries the network of an unkernel worker to its <see cref="RelayNetworkBackend"/> (ADR 0004 of
/// Os-x86): the worker's backend (<c>wwwroot/engine/unkernel-net.js</c>) posts <c>net-*</c> JSON
/// messages, this bridge answers them, in order, through one post function.
/// <para>From the worker: <c>net-lookup {id, name}</c>, <c>net-connect {id, host, port}</c>,
/// <c>net-data {id, data}</c> (base64), <c>net-end {id}</c> (the guest's FIN), <c>net-destroy {id}</c>,
/// <c>net-pause {id}</c>, <c>net-resume {id}</c>, <c>net-udp {host, port}</c> (journaled, never sent).</para>
/// <para>To the worker: <c>net-lookup {id, addresses}</c> or <c>{id, error}</c> (<c>ENOTFOUND</c>,
/// <c>ESERVFAIL</c>), <c>net-open {id}</c>, <c>net-data {id, data}</c>, <c>net-end {id}</c>,
/// <c>net-drain {id, bytes}</c> (bytes the relay took), <c>net-close {id, error}</c> (last; error
/// null for a clean close).</para>
/// Every message is hostile input: a bad one is dropped, never thrown.
/// </summary>
public sealed class RelayNetworkBridge : IAsyncDisposable
{
    /// <summary>Connections open at once through one bridge (the limits refuse long before; a flood of ids stops here).</summary>
    public const int MaxConnections = 256;

    /// <summary>The largest chunk of bytes one <c>net-data</c> message may carry (decoded).</summary>
    public const int MaxChunkBytes = 1024 * 1024;

    /// <summary>The largest message the worker may post (a chunk in base64 and its envelope).</summary>
    public const int MaxMessageChars = (MaxChunkBytes / 3 * 4) + 1024;

    private const int ReadBufferBytes = 16 * 1024;
    private readonly RelayNetworkBackend _backend;
    private readonly Func<string, CancellationToken, ValueTask> _post;
    private readonly Channel<string> _incoming = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Channel<string> _outgoing = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Dictionary<long, Connection> _connections = [];
    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _reader;
    private readonly Task _writer;

    /// <summary>Creates the bridge and starts reading.</summary>
    /// <param name="backend">The VM's way out.</param>
    /// <param name="post">Posts a JSON message to the worker (<see cref="Engine.IConnectionNetworkEngine.PostNetworkMessageAsync"/>); called one message at a time, in order.</param>
    public RelayNetworkBridge(RelayNetworkBackend backend, Func<string, CancellationToken, ValueTask> post)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(post);
        _backend = backend;
        _post = post;
        _reader = Task.Run(ReadAsync);
        _writer = Task.Run(WriteAsync);
    }

    /// <summary>Raised for an error that is not the guest's (a post that failed).</summary>
    public event EventHandler<Exception>? BackgroundError;

    /// <summary>The connections the bridge holds now.</summary>
    public int ConnectionCount
    {
        get
        {
            lock (_lock)
            {
                return _connections.Count;
            }
        }
    }

    /// <summary>A message of the worker; queued, handled in order. Returns false for one that is not a <c>net-*</c> message.</summary>
    public bool Receive(string json)
    {
        if (string.IsNullOrEmpty(json) || json.Length > MaxMessageChars || !json.Contains("\"net-", StringComparison.Ordinal))
        {
            return false;
        }

        return _incoming.Writer.TryWrite(json);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_stop.IsCancellationRequested)
        {
            return;
        }

        _incoming.Writer.TryComplete();
        await _stop.CancelAsync().ConfigureAwait(false);
        List<Connection> connections;
        lock (_lock)
        {
            connections = [.. _connections.Values];
            _connections.Clear();
        }

        foreach (Connection connection in connections)
        {
            await connection.AbortAsync().ConfigureAwait(false);
        }

        _outgoing.Writer.TryComplete();
        await Task.WhenAll(_reader, _writer).ConfigureAwait(false);
        _stop.Dispose();
    }

    private async Task ReadAsync()
    {
        try
        {
            await foreach (string json in _incoming.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
            {
                Handle(json);
            }
        }
        catch (OperationCanceledException)
        {
            // The bridge is going.
        }
    }

    private async Task WriteAsync()
    {
        try
        {
            await foreach (string json in _outgoing.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
            {
                try
                {
                    await _post(json, _stop.Token).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    BackgroundError?.Invoke(this, exception); // the worker is going: the rest goes too
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The bridge is going.
        }
    }

    /// <summary>Reads one message and acts on it; a malformed one is dropped.</summary>
    private void Handle(string json)
    {
        Message message;
        try
        {
            message = Message.Parse(json);
        }
        catch (JsonException)
        {
            return;
        }

        switch (message.Type)
        {
            case "net-lookup" when message.Id is long id && message.Name is { } name:
                Lookup(id, name);
                break;
            case "net-connect" when message.Id is long id && message.Host is { } host && message.Port is int port:
                Connect(id, host, port);
                break;
            case "net-data" when message.Id is long id && message.Data is { } data:
                Find(id)?.Enqueue(data);
                break;
            case "net-end" when message.Id is long id:
                Find(id)?.EnqueueEnd();
                break;
            case "net-destroy" when message.Id is long id:
                Destroy(id);
                break;
            case "net-pause" when message.Id is long id:
                Find(id)?.Pause();
                break;
            case "net-resume" when message.Id is long id:
                Find(id)?.Resume();
                break;
            case "net-udp" when message.Host is { } host && message.Port is int port:
                _backend.RefuseDatagram(host, port);
                break;
            default:
                break;
        }
    }

    private void Lookup(long id, string name)
    {
        try
        {
            IReadOnlyList<string> addresses = _backend.Lookup(name);
            Post(writer =>
            {
                Envelope(writer, "net-lookup", id);
                writer.WriteStartArray("addresses");
                foreach (string address in addresses)
                {
                    writer.WriteStringValue(address);
                }

                writer.WriteEndArray();
            });
        }
        catch (GuestNetworkException exception)
        {
            string error = exception.Code == GuestNetworkErrors.NameNotFound ? "ENOTFOUND" : "ESERVFAIL";
            Post(writer =>
            {
                Envelope(writer, "net-lookup", id);
                writer.WriteString("error", error);
            });
        }
    }

    private void Connect(long id, string host, int port)
    {
        Connection connection;
        lock (_lock)
        {
            if (_connections.ContainsKey(id))
            {
                return; // the same id twice: the first one stands
            }

            if (_connections.Count >= MaxConnections)
            {
                PostClose(id, "too many connections");
                return;
            }

            connection = new Connection(this, id);
            _connections[id] = connection;
        }

        _ = Task.Run(() => connection.RunAsync(host, port));
    }

    private void Destroy(long id)
    {
        Connection? connection;
        lock (_lock)
        {
            if (!_connections.Remove(id, out connection))
            {
                return;
            }
        }

        _ = connection.AbortAsync().AsTask(); // destroy(): no events follow
    }

    private Connection? Find(long id)
    {
        lock (_lock)
        {
            return _connections.GetValueOrDefault(id);
        }
    }

    /// <summary>Forgets a connection that ended; true when it was still known (its close is then posted).</summary>
    private bool Forget(Connection connection)
    {
        lock (_lock)
        {
            return _connections.TryGetValue(connection.Id, out Connection? current) && current == connection && _connections.Remove(connection.Id);
        }
    }

    private void PostClose(long id, string? error) => Post(writer =>
    {
        Envelope(writer, "net-close", id);
        if (error is null)
        {
            writer.WriteNull("error");
        }
        else
        {
            writer.WriteString("error", error);
        }
    });

    private void Post(Action<Utf8JsonWriter> body)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            body(writer);
            writer.WriteEndObject();
        }

        _outgoing.Writer.TryWrite(Encoding.UTF8.GetString(buffer.WrittenSpan));
    }

    private static void Envelope(Utf8JsonWriter writer, string type, long id)
    {
        writer.WriteString("type", type);
        writer.WriteNumber("id", id);
    }

    /// <summary>The fields of a worker message this bridge reads (the others are ignored).</summary>
    private readonly record struct Message(string? Type, long? Id, string? Name, string? Host, int? Port, byte[]? Data)
    {
        public static Message Parse(string json)
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 4 });
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return default;
            }

            return new Message(
                Text(root, "type"),
                root.TryGetProperty("id", out JsonElement id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out long value) && value > 0 ? value : null,
                Text(root, "name"),
                Text(root, "host"),
                root.TryGetProperty("port", out JsonElement port) && port.ValueKind == JsonValueKind.Number && port.TryGetInt32(out int number) ? number : null,
                Bytes(root));
        }

        private static string? Text(JsonElement root, string name) =>
            root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        private static byte[]? Bytes(JsonElement root)
        {
            if (Text(root, "data") is not { } text)
            {
                return null;
            }

            try
            {
                byte[] bytes = Convert.FromBase64String(text);
                return bytes.Length is > 0 and <= MaxChunkBytes ? bytes : null;
            }
            catch (FormatException)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// One connection of the worker: its flow once allowed, the guest's bytes queued in order (they
    /// may come before the flow opens), the destination's bytes read while not paused.
    /// </summary>
    private sealed class Connection(RelayNetworkBridge bridge, long id)
    {
        private readonly Channel<byte[]?> _toRelay = Channel.CreateUnbounded<byte[]?>(new UnboundedChannelOptions { SingleReader = true });
        private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(bridge._stop.Token);
        private readonly Lock _lock = new();
        private TaskCompletionSource _resumed = NewGate(open: true);
        private GuestFlow? _flow;
        private bool _aborted;

        public long Id { get; } = id;

        public void Enqueue(byte[] data) => _toRelay.Writer.TryWrite(data);

        public void EnqueueEnd()
        {
            _toRelay.Writer.TryWrite(null);
            _toRelay.Writer.TryComplete();
        }

        public void Pause()
        {
            lock (_lock)
            {
                if (_resumed.Task.IsCompleted)
                {
                    _resumed = NewGate(open: false);
                }
            }
        }

        public void Resume()
        {
            lock (_lock)
            {
                _resumed.TrySetResult();
            }
        }

        /// <summary>Opens the flow, then carries both directions until both end or one fails.</summary>
        public async Task RunAsync(string host, int port)
        {
            GuestFlow flow;
            try
            {
                flow = await bridge._backend.ConnectAsync(host, port, _stop.Token).ConfigureAwait(false);
            }
            catch (GuestNetworkException exception)
            {
                End(exception.Message);
                return;
            }
            catch (OperationCanceledException)
            {
                End(null, posted: false); // destroyed or the bridge went: no events follow
                return;
            }

            lock (_lock)
            {
                if (_aborted)
                {
                    _ = flow.DisposeAsync().AsTask();
                    return;
                }

                _flow = flow;
            }

            bridge.Post(writer => Envelope(writer, "net-open", Id));
            string? error = null;
            using (CancellationTokenSource run = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
            {
                async Task PumpAsync(Func<GuestFlow, CancellationToken, Task> pump)
                {
                    try
                    {
                        await pump(flow, run.Token).ConfigureAwait(false);
                    }
                    catch (GuestNetworkException exception)
                    {
                        error ??= exception.Message; // the flow ended under one side: the other stops too
                        await run.CancelAsync().ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // Stopped by the other side, a destroy() or the bridge.
                    }
                }

                await Task.WhenAll(PumpAsync(ToRelayAsync), PumpAsync(FromRelayAsync)).ConfigureAwait(false);
            }

            lock (_lock)
            {
                if (_aborted)
                {
                    return; // destroyed: AbortAsync closes the flow, no events follow
                }
            }

            await flow.DisposeAsync().ConfigureAwait(false);
            End(error);
        }

        /// <summary>destroy() or the bridge going: the flow is reset, no events follow.</summary>
        public async ValueTask AbortAsync()
        {
            GuestFlow? flow;
            await _stop.CancelAsync().ConfigureAwait(false); // first: a pump held by a pause wakes up cancelled, never posts
            lock (_lock)
            {
                _aborted = true;
                flow = _flow;
                _resumed.TrySetResult();
            }

            _toRelay.Writer.TryComplete();
            if (flow is not null)
            {
                await flow.DisposeAsync().ConfigureAwait(false);
            }
        }

        private static TaskCompletionSource NewGate(bool open)
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (open)
            {
                gate.SetResult();
            }

            return gate;
        }

        private async Task ToRelayAsync(GuestFlow flow, CancellationToken cancellationToken)
        {
            await foreach (byte[]? chunk in _toRelay.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                if (chunk is null)
                {
                    await flow.CompleteWritesAsync(cancellationToken).ConfigureAwait(false);
                    return;
                }

                await flow.WriteAsync(chunk, cancellationToken).ConfigureAwait(false);
                int count = chunk.Length;
                bridge.Post(writer =>
                {
                    Envelope(writer, "net-drain", Id);
                    writer.WriteNumber("bytes", count);
                });
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        private async Task FromRelayAsync(GuestFlow flow, CancellationToken cancellationToken)
        {
            byte[] buffer = new byte[ReadBufferBytes];
            while (true)
            {
                Task resumed;
                lock (_lock)
                {
                    resumed = _resumed.Task;
                }

                await resumed.WaitAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                int count = await flow.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);

                // A pause that came during the read holds what was read until the resume: the guest
                // gets nothing while paused.
                lock (_lock)
                {
                    resumed = _resumed.Task;
                }

                await resumed.WaitAsync(cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (count == 0)
                {
                    bridge.Post(writer => Envelope(writer, "net-end", Id));
                    return;
                }

                string data = Convert.ToBase64String(buffer, 0, count);
                bridge.Post(writer =>
                {
                    Envelope(writer, "net-data", Id);
                    writer.WriteString("data", data);
                });
            }
        }

        /// <summary>The connection is over: forgotten by the bridge, its close posted once.</summary>
        private void End(string? error, bool posted = true)
        {
            _stop.Cancel();
            if (bridge.Forget(this) && posted)
            {
                bridge.PostClose(Id, error);
            }
        }
    }
}
