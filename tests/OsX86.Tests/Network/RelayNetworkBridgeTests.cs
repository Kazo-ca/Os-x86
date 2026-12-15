using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using OsX86.Engine;
using OsX86.Network;
using OsX86.Tests.Vm;
using OsX86.Vm;

namespace OsX86.Tests.Network;

/// <summary>
/// The <c>net-*</c> protocol between an unkernel worker and its <see cref="RelayNetworkBackend"/>
/// (ADR 0004 of Os-x86): lookups, a connection with its bytes both ways and its ends, a refusal,
/// destroy, flow control, and hostile messages that are dropped.
/// </summary>
[Trait("Category", "unit")]
public sealed class RelayNetworkBridgeTests
{
    [Fact]
    public async Task A_lookup_and_a_connection_go_through_the_bridge_in_order()
    {
        await using var rig = new RelayNetworkBackendTests.Rig(_ => NetworkPermissionAnswer.AllowOnce);
        await using var worker = new FakeWorker(rig.Backend);

        worker.Send("""{"type":"net-lookup","id":1,"name":"example.test"}""");
        JsonElement lookup = await worker.NextAsync("net-lookup");
        string address = lookup.GetProperty("addresses")[0].GetString()!;
        worker.Send("""{"type":"net-lookup","id":2,"name":"bad_name"}""");
        Assert.Equal("ENOTFOUND", (await worker.NextAsync("net-lookup")).GetProperty("error").GetString());

        worker.Send($$"""{"type":"net-connect","id":3,"host":"{{address}}","port":80}""");
        worker.Send($$"""{"type":"net-data","id":3,"data":"{{Convert.ToBase64String(Encoding.ASCII.GetBytes("GET /x HTTP/1.0\r\n\r\n"))}}"}""");
        worker.Send("""{"type":"net-end","id":3}""");
        Assert.Equal(3, (await worker.NextAsync("net-open")).GetProperty("id").GetInt32());
        Assert.Equal(19, (await worker.NextAsync("net-drain")).GetProperty("bytes").GetInt32());

        var received = new StringBuilder();
        JsonElement message;
        while ((message = await worker.NextAsync()).GetProperty("type").GetString() == "net-data")
        {
            received.Append(Encoding.ASCII.GetString(Convert.FromBase64String(message.GetProperty("data").GetString()!)));
        }

        Assert.Equal("net-end", message.GetProperty("type").GetString());
        Assert.EndsWith("osx86-test-relay example.test:80 /x\n", received.ToString(), StringComparison.Ordinal);
        JsonElement close = await worker.NextAsync("net-close");
        Assert.Equal(JsonValueKind.Null, close.GetProperty("error").ValueKind);

        IReadOnlyList<NetworkJournalEntry> journal = await rig.JournalAsync(2);
        Assert.Equal(NetworkJournalReasons.Ended, journal[1].Reason);
        await VmTestRig.WaitUntilAsync(() => worker.Bridge.ConnectionCount == 0, "the connection forgotten");
    }

    [Fact]
    public async Task A_refused_connection_is_closed_with_its_reason_and_a_datagram_is_journaled()
    {
        await using var rig = new RelayNetworkBackendTests.Rig(_ => NetworkPermissionAnswer.DenyOnce);
        await using var worker = new FakeWorker(rig.Backend);

        worker.Send("""{"type":"net-connect","id":7,"host":"203.0.113.9","port":443}""");
        JsonElement close = await worker.NextAsync("net-close");
        Assert.Contains("prompt", close.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.Empty(rig.Relay.Requests);

        worker.Send("""{"type":"net-udp","host":"203.0.113.9","port":123}""");
        IReadOnlyList<NetworkJournalEntry> journal = await rig.JournalAsync(2);
        Assert.Equal(NetworkJournalReasons.Udp, journal[1].Reason);
    }

    [Fact]
    public async Task Destroy_resets_the_flow_and_no_event_follows()
    {
        await using var rig = new RelayNetworkBackendTests.Rig(_ => NetworkPermissionAnswer.AllowOnce);
        await using var worker = new FakeWorker(rig.Backend);

        worker.Send("""{"type":"net-pause","id":4}""");
        worker.Send("""{"type":"net-connect","id":4,"host":"203.0.113.9","port":80}""");
        await worker.NextAsync("net-open");
        worker.Send("""{"type":"net-pause","id":4}""");
        worker.Send("""{"type":"net-data","id":4,"data":"R0VUIC8gSFRUUC8xLjANCg0K"}""");
        await worker.NextAsync("net-drain");
        worker.Send("""{"type":"net-destroy","id":4}""");

        NetworkJournalEntry closed = (await rig.JournalAsync(2))[1];
        Assert.Equal(NetworkJournalReasons.Reset, closed.Reason);
        bool any = await worker.AnyWithinAsync(TimeSpan.FromMilliseconds(300));
        Assert.False(any, any ? (await worker.NextAsync()).ToString() : null); // paused, then destroyed: nothing
    }

    [Fact]
    public async Task Pause_holds_the_bytes_for_the_guest_until_resume()
    {
        await using var rig = new RelayNetworkBackendTests.Rig(_ => NetworkPermissionAnswer.AllowOnce);
        await using var worker = new FakeWorker(rig.Backend);

        worker.Send("""{"type":"net-connect","id":5,"host":"203.0.113.9","port":80}""");
        await worker.NextAsync("net-open");
        worker.Send("""{"type":"net-pause","id":5}""");
        await Task.Delay(50);
        worker.Send("""{"type":"net-data","id":5,"data":"R0VUIC8gSFRUUC8xLjANCg0K"}""");
        await worker.NextAsync("net-drain");
        Assert.False(await worker.AnyWithinAsync(TimeSpan.FromMilliseconds(300)));

        worker.Send("""{"type":"net-resume","id":5}""");
        Assert.Equal("net-data", (await worker.NextAsync()).GetProperty("type").GetString());
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""["net-connect"]""")]
    [InlineData("""{"type":"net-connect","id":-1,"host":"203.0.113.9","port":80}""")]
    [InlineData("""{"type":"net-connect","id":1,"host":"203.0.113.9","port":"80"}""")]
    [InlineData("""{"type":"net-data","id":1,"data":"%%%"}""")]
    [InlineData("""{"type":"net-lookup","id":1}""")]
    [InlineData("""{"type":"net-unknown","id":1}""")]
    public async Task A_malformed_message_is_dropped(string json)
    {
        await using var rig = new RelayNetworkBackendTests.Rig(_ => NetworkPermissionAnswer.AllowOnce);
        await using var worker = new FakeWorker(rig.Backend);

        worker.Send(json);

        Assert.False(await worker.AnyWithinAsync(TimeSpan.FromMilliseconds(200)));
        Assert.Empty(rig.Relay.Requests);
        Assert.False(worker.Bridge.Receive("""{"type":"state"}"""));
    }

    [Fact]
    public async Task An_engine_on_the_network_carries_its_messages_and_unplugging_ends_its_flows()
    {
        await using var rig = new RelayNetworkBackendTests.Rig(_ => NetworkPermissionAnswer.AllowOnce);
        await using var hub = new NetworkHub(new InMemoryNetworkStore(), rig.Relay, rig.Prompt);
        var engine = new FakeConnectionEngine();
        var errors = new List<Exception>();
        var plugged = new EngineConnectionNetwork(engine, hub.For(NetworkRig.User).AttachConnections(Guid.NewGuid(), "droid"), errors.Add);

        engine.Raise("""{"type":"net-connect","id":1,"host":"203.0.113.9","port":80}""");
        Assert.Equal("net-open", JsonDocument.Parse(await engine.Posted.Reader.ReadAsync()).RootElement.GetProperty("type").GetString());
        Assert.Equal(1, plugged.Backend.FlowCount);

        await plugged.DisposeAsync();
        Assert.Equal(0, hub.For(NetworkRig.User).FlowCount);
        Assert.Empty(hub.For(NetworkRig.User).ConnectionVms);
        Assert.Empty(errors);
    }

    /// <summary>A worker seen from the bridge: what it posts, one message at a time.</summary>
    private sealed class FakeWorker : IAsyncDisposable
    {
        private readonly Channel<string> _posted = Channel.CreateUnbounded<string>();

        public FakeWorker(RelayNetworkBackend backend)
        {
            Bridge = new RelayNetworkBridge(backend, (json, _) =>
            {
                _posted.Writer.TryWrite(json);
                return ValueTask.CompletedTask;
            });
        }

        public RelayNetworkBridge Bridge { get; }

        public void Send(string json) => Bridge.Receive(json);

        public async Task<JsonElement> NextAsync(string? type = null)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            string json = await _posted.Reader.ReadAsync(deadline.Token);
            JsonElement message = JsonDocument.Parse(json).RootElement;
            if (type is not null)
            {
                Assert.Equal(type, message.GetProperty("type").GetString());
            }

            return message;
        }

        public async Task<bool> AnyWithinAsync(TimeSpan wait)
        {
            try
            {
                using var deadline = new CancellationTokenSource(wait);
                await _posted.Reader.WaitToReadAsync(deadline.Token);
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        public ValueTask DisposeAsync() => Bridge.DisposeAsync();
    }

    private sealed class FakeConnectionEngine : IConnectionNetworkEngine
    {
        public event EventHandler<NetworkMessageEventArgs>? NetworkMessageReceived;

        public Channel<string> Posted { get; } = Channel.CreateUnbounded<string>();

        public void Raise(string json) => NetworkMessageReceived?.Invoke(this, new NetworkMessageEventArgs(json));

        public ValueTask PostNetworkMessageAsync(string json, CancellationToken cancellationToken)
        {
            Posted.Writer.TryWrite(json);
            return ValueTask.CompletedTask;
        }
    }
}
