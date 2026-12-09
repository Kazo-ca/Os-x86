using System.Text;
using OsX86.Network;
using OsX86.Prefixes;
using OsX86.Tests.Vm;

namespace OsX86.Tests.Network;

/// <summary>
/// Work item 4 of the Android plan (ADR 0004 of Os-x86): the network of an unkernel guest leaves at
/// the level of connections. A name is looked up as a stable address and connected by that name;
/// every connection goes through the limits (shared with the gateway's flows), the rules, the
/// window, the relay with the VM's identity and the journal; without a relay a name does not
/// resolve; UDP never leaves.
/// </summary>
[Trait("Category", "unit")]
public sealed class RelayNetworkBackendTests
{
    internal static readonly Guid AndroidVm = Guid.Parse("22222222222222222222222222222222");

    [Fact]
    public async Task A_name_is_looked_up_then_connected_by_that_name_allow_passes_through_the_relay_and_the_journal_records_it()
    {
        await using var rig = new Rig(_ => NetworkPermissionAnswer.AllowOnce);
        string address = Assert.Single(rig.Backend.Lookup("Example.TEST."));
        Assert.True(Ipv4Address.TryParse(address, out Ipv4Address parsed));
        Assert.True(parsed.IsIn(RelayNetworkBackend.NameAddressBase, RelayNetworkBackend.NameAddressPrefixLength));
        Assert.Equal(address, Assert.Single(rig.Backend.Lookup("example.test"))); // stable

        await using GuestFlow flow = await rig.Backend.ConnectAsync(address, 80, CancellationToken.None);
        NetworkPermissionRequest asked = Assert.Single(rig.Prompt.Requests);
        Assert.Equal(("example.test", 80, "android", new FlowIdentity(AndroidVm, null)), (asked.Host, asked.Port, asked.VmName, asked.Identity));
        RelayFlowRequest relayed = Assert.Single(rig.Relay.Requests);
        Assert.Equal(("example.test", "vm:22222222222222222222222222222222"), (relayed.Host, relayed.Identity.RelayLabel));

        byte[] request = Encoding.ASCII.GetBytes("GET /page HTTP/1.0\r\n\r\n");
        await flow.WriteAsync(request, CancellationToken.None);
        await flow.CompleteWritesAsync(CancellationToken.None);
        string answer = await ReadAllAsync(flow);
        Assert.EndsWith("osx86-test-relay example.test:80 /page\n", answer, StringComparison.Ordinal);
        await flow.DisposeAsync();

        IReadOnlyList<NetworkJournalEntry> journal = await rig.JournalAsync(2);
        Assert.Equal((NetworkJournalEvent.Opened, NetworkJournalReasons.Prompt, "example.test", (PrefixId?)null), (journal[0].Event, journal[0].Reason, journal[0].Host, journal[0].Prefix));
        Assert.Equal((NetworkJournalEvent.Closed, NetworkJournalReasons.Ended), (journal[1].Event, journal[1].Reason));
        Assert.Equal((long)request.Length, journal[1].BytesOut);
        Assert.Equal(answer.Length, journal[1].BytesIn);
        Assert.Equal(0, rig.Network.FlowCount);
    }

    [Fact]
    public async Task Refuse_blocks_the_connection_it_never_reaches_the_relay_and_is_journaled()
    {
        await using var rig = new Rig(_ => NetworkPermissionAnswer.DenyOnce);
        string address = rig.Backend.Lookup("example.test")[0];

        GuestNetworkException refused = await Assert.ThrowsAsync<GuestNetworkException>(() => rig.Backend.ConnectAsync(address, 443, CancellationToken.None));

        Assert.Equal((GuestNetworkErrors.Refused, NetworkJournalReasons.Prompt), (refused.Code, refused.Reason));
        Assert.Empty(rig.Relay.Requests);
        NetworkJournalEntry entry = Assert.Single(await rig.JournalAsync(1));
        Assert.Equal((NetworkJournalEvent.Refused, NetworkJournalReasons.Prompt, "example.test", 443), (entry.Event, entry.Reason, entry.Host, entry.Port));
        Assert.Equal(0, rig.Network.FlowCount);
    }

    [Fact]
    public async Task A_rule_on_a_name_decides_the_connection_made_by_its_address()
    {
        await using var rig = new Rig(_ => throw new InvalidOperationException("no window: a rule decides"));
        await rig.Network.Rules.AddAsync(new FlowIdentity(AndroidVm, null), new NetworkDestination("example.test", null), NetworkRuleAction.Deny, session: false, CancellationToken.None);

        string address = rig.Backend.Lookup("example.test")[0];
        GuestNetworkException refused = await Assert.ThrowsAsync<GuestNetworkException>(() => rig.Backend.ConnectAsync(address, 80, CancellationToken.None));

        Assert.Equal(NetworkJournalReasons.Rule, refused.Reason);
        Assert.Empty(rig.Prompt.Requests);
        Assert.Empty(rig.Relay.Requests);
    }

    [Fact]
    public async Task Without_a_relay_a_name_does_not_resolve_and_an_address_fails_at_the_relay()
    {
        await using var hub = new NetworkHub(new InMemoryNetworkStore(), UnavailableRelay.Instance, new InjectedPermissionPrompt(_ => NetworkPermissionAnswer.AllowOnce));
        UserNetwork network = hub.For(NetworkRig.User);
        await using RelayNetworkBackend backend = network.AttachConnections(AndroidVm, "android");

        GuestNetworkException lookup = Assert.Throws<GuestNetworkException>(() => backend.Lookup("example.test"));
        Assert.Equal(GuestNetworkErrors.ResolverUnavailable, lookup.Code);
        Assert.Equal(["203.0.113.9"], backend.Lookup("203.0.113.9"));

        GuestNetworkException refused = await Assert.ThrowsAsync<GuestNetworkException>(() => backend.ConnectAsync("203.0.113.9", 80, CancellationToken.None));
        Assert.Equal(NetworkJournalReasons.Relay, refused.Reason);
        NetworkJournalEntry entry = Assert.Single(await JournalAsync(network, 1));
        Assert.Equal((NetworkJournalReasons.Relay, RelayException.Unavailable), (entry.Reason, entry.Detail));
    }

    [Theory]
    [InlineData("127.0.0.1", 80, "reserved")]
    [InlineData("0.0.0.0", 80, "reserved")]
    [InlineData("169.254.1.1", 80, "reserved")]
    [InlineData("239.1.2.3", 80, "reserved")]
    [InlineData("198.18.200.7", 80, "reserved")] // a name address nobody was given
    [InlineData("203.0.113.9", 22, "port")]
    public async Task Reserved_addresses_and_ports_outside_the_limits_are_refused_before_any_decision(string host, int port, string reason)
    {
        await using var rig = new Rig(_ => NetworkPermissionAnswer.AllowOnce);

        GuestNetworkException refused = await Assert.ThrowsAsync<GuestNetworkException>(() => rig.Backend.ConnectAsync(host, port, CancellationToken.None));

        Assert.Equal(reason, refused.Reason);
        Assert.Empty(rig.Prompt.Requests);
        Assert.Empty(rig.Relay.Requests);
        Assert.Equal(reason, Assert.Single(await rig.JournalAsync(1)).Reason);
    }

    [Theory]
    [InlineData("")]
    [InlineData("-bad.example")]
    [InlineData("bad_name.example")]
    [InlineData("1234")]
    public async Task A_name_that_is_not_a_host_name_is_not_found(string name)
    {
        await using var rig = new Rig(_ => NetworkPermissionAnswer.AllowOnce);

        Assert.Equal(GuestNetworkErrors.NameNotFound, Assert.Throws<GuestNetworkException>(() => rig.Backend.Lookup(name)).Code);
        await Assert.ThrowsAsync<GuestNetworkException>(() => rig.Backend.ConnectAsync(name, 80, CancellationToken.None));
        Assert.Empty(rig.Relay.Requests);
    }

    [Fact]
    public async Task The_name_table_forgets_the_least_recently_used_name_when_full()
    {
        await using var rig = new Rig(_ => NetworkPermissionAnswer.AllowOnce);
        string first = rig.Backend.Lookup("first.example")[0];
        for (int index = 0; index < RelayNetworkBackend.NameTableSize; index++)
        {
            rig.Backend.Lookup($"n{index}.example");
        }

        GuestNetworkException refused = await Assert.ThrowsAsync<GuestNetworkException>(() => rig.Backend.ConnectAsync(first, 80, CancellationToken.None));
        Assert.Equal(NetworkJournalReasons.Reserved, refused.Reason);
        Assert.NotEqual(first, rig.Backend.Lookup("first.example")[0]); // a new address, never the old one reused for another name
    }

    [Fact]
    public async Task The_flows_of_unkernel_and_v86_VMs_share_the_users_limit()
    {
        await using var rig = new Rig(_ => NetworkPermissionAnswer.AllowOnce, new NetworkLimits { MaxFlowsPerUser = 1 });
        var port = new RecordingPort();
        VmNetworkAttachment v86 = rig.Network.Attach(NetworkRig.Vm, "base", port);

        await using GuestFlow flow = await rig.Backend.ConnectAsync("203.0.113.9", 80, CancellationToken.None);
        Assert.Equal(1, rig.Network.FlowCount);

        SegmentSeen reset = await new GuestTcp(v86, port, NetworkRig.GuestMac, v86.Address, 40000, NetworkRig.Remote, 80).OpenAsync();
        Assert.True(reset.Has(TcpFlags.Rst));
        GuestNetworkException second = await Assert.ThrowsAsync<GuestNetworkException>(() => rig.Backend.ConnectAsync("203.0.113.9", 443, CancellationToken.None));
        Assert.Equal(NetworkJournalReasons.FlowsPerUser, second.Reason);

        IReadOnlyList<NetworkJournalEntry> journal = await rig.JournalAsync(3);
        Assert.Equal(2, journal.Count(entry => entry.Reason == NetworkJournalReasons.FlowsPerUser));
        Assert.Throws<InvalidOperationException>(() => rig.Network.AttachConnections(NetworkRig.Vm, "base")); // one way out per VM
        Assert.Throws<InvalidOperationException>(() => rig.Network.Attach(AndroidVm, "android", new RecordingPort()));
    }

    [Fact]
    public async Task An_idle_flow_is_cut_and_a_stopping_VM_ends_its_flows()
    {
        var time = new ManualTimeProvider();
        await using var rig = new Rig(_ => NetworkPermissionAnswer.AllowOnce, time: time);
        GuestFlow idle = await rig.Backend.ConnectAsync("203.0.113.9", 80, CancellationToken.None);
        time.Advance(TimeSpan.FromSeconds(301));

        await VmTestRig.WaitUntilAsync(() => rig.Backend.FlowCount == 0, "the idle flow cut");
        await Assert.ThrowsAsync<GuestNetworkException>(async () => await idle.WriteAsync(new byte[] { 1 }, CancellationToken.None));

        GuestFlow open = await rig.Backend.ConnectAsync("203.0.113.9", 443, CancellationToken.None);
        await rig.Backend.DisposeAsync();
        Assert.Equal(0, rig.Network.FlowCount);
        Assert.Empty(rig.Network.ConnectionVms);
        await Assert.ThrowsAsync<GuestNetworkException>(() => rig.Backend.ConnectAsync("203.0.113.9", 80, CancellationToken.None));
        await open.DisposeAsync(); // after its end: nothing more

        IReadOnlyList<NetworkJournalEntry> journal = await rig.JournalAsync(4);
        Assert.Equal(
            [NetworkJournalReasons.Prompt, NetworkJournalReasons.Idle, NetworkJournalReasons.Prompt, NetworkJournalReasons.VmStopped],
            journal.Select(entry => entry.Reason));
    }

    [Fact]
    public async Task A_window_never_answered_is_refused_after_the_decision_time()
    {
        var time = new ManualTimeProvider();
        await using var hub = new NetworkHub(new InMemoryNetworkStore(), new LocalTestRelay(), new SilentPrompt(), time: time);
        UserNetwork network = hub.For(NetworkRig.User);
        await using RelayNetworkBackend backend = network.AttachConnections(AndroidVm, "android");

        Task<GuestFlow> waiting = backend.ConnectAsync("203.0.113.9", 80, CancellationToken.None);
        await VmTestRig.WaitUntilAsync(() => backend.FlowCount == 1, "the flow waiting for its decision");
        time.Advance(TimeSpan.FromSeconds(121));

        GuestNetworkException refused = await Assert.ThrowsAsync<GuestNetworkException>(() => waiting);
        Assert.Equal(NetworkJournalReasons.Undecided, refused.Reason);
        Assert.Equal(0, backend.FlowCount);
    }

    [Fact]
    public async Task A_datagram_is_refused_and_journaled_once_a_minute()
    {
        await using var rig = new Rig(_ => NetworkPermissionAnswer.AllowOnce);
        string address = rig.Backend.Lookup("time.example")[0];

        rig.Backend.RefuseDatagram(address, 123);
        rig.Backend.RefuseDatagram(address, 123);
        rig.Backend.RefuseDatagram("not a host", 123);
        rig.Backend.RefuseDatagram("203.0.113.9", 53);

        await rig.JournalAsync(2);
        await Task.Delay(100);
        IReadOnlyList<NetworkJournalEntry> journal = await rig.Network.Journal.ReadAsync(CancellationToken.None);
        Assert.Equal(2, journal.Count);
        Assert.Equal(("time.example", 123, NetworkJournalReasons.Udp, "udp"), (journal[0].Host, journal[0].Port, journal[0].Reason, journal[0].Detail));
        Assert.Equal("udp/53 (dns)", journal[1].Detail);
    }

    [Fact]
    public async Task A_flow_the_guest_drops_before_both_sides_finished_is_journaled_as_a_reset()
    {
        await using var rig = new Rig(_ => NetworkPermissionAnswer.AllowOnce);
        GuestFlow flow = await rig.Backend.ConnectAsync("203.0.113.9", 80, CancellationToken.None);
        await flow.WriteAsync(Encoding.ASCII.GetBytes("GET / HTTP/1.0\r\n\r\n"), CancellationToken.None);

        await flow.DisposeAsync();

        NetworkJournalEntry closed = (await rig.JournalAsync(2))[1];
        Assert.Equal((NetworkJournalEvent.Closed, NetworkJournalReasons.Reset), (closed.Event, closed.Reason));
        await Assert.ThrowsAsync<GuestNetworkException>(async () => await flow.ReadAsync(new byte[8], CancellationToken.None));
    }

    internal static async Task<IReadOnlyList<NetworkJournalEntry>> JournalAsync(UserNetwork network, int count)
    {
        for (int attempt = 0; attempt < 400; attempt++)
        {
            IReadOnlyList<NetworkJournalEntry> entries = await network.Journal.ReadAsync(CancellationToken.None);
            if (entries.Count >= count)
            {
                return entries;
            }

            await Task.Delay(25);
        }

        throw new TimeoutException($"The journal did not reach {count} entries.");
    }

    private static async Task<string> ReadAllAsync(GuestFlow flow)
    {
        var received = new List<byte>();
        byte[] buffer = new byte[4096];
        int count;
        while ((count = await flow.ReadAsync(buffer, CancellationToken.None)) > 0)
        {
            received.AddRange(buffer.AsSpan(0, count));
        }

        return Encoding.ASCII.GetString([.. received]);
    }

    private sealed class SilentPrompt : INetworkPermissionPrompt
    {
        public async ValueTask<NetworkPermissionAnswer?> AskAsync(NetworkPermissionRequest request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return null;
        }
    }

    /// <summary>A user's network with one unkernel VM on it and a test relay that serves example.test and 203.0.113.9.</summary>
    internal sealed class Rig : IAsyncDisposable
    {
        public Rig(Func<NetworkPermissionRequest, NetworkPermissionAnswer?> answer, NetworkLimits? limits = null, TimeProvider? time = null)
        {
            Relay = new LocalTestRelay().WithHttp("example.test", 80).WithHttp("example.test", 443).WithHttp("203.0.113.9", 80).WithHttp("203.0.113.9", 443);
            Prompt = new InjectedPermissionPrompt(answer);
            Hub = new NetworkHub(new InMemoryNetworkStore(), Relay, Prompt, limits, time);
            Network = Hub.For(NetworkRig.User);
            Backend = Network.AttachConnections(AndroidVm, "android");
        }

        public LocalTestRelay Relay { get; }

        public InjectedPermissionPrompt Prompt { get; }

        public NetworkHub Hub { get; }

        public UserNetwork Network { get; }

        public RelayNetworkBackend Backend { get; }

        public Task<IReadOnlyList<NetworkJournalEntry>> JournalAsync(int count) => RelayNetworkBackendTests.JournalAsync(Network, count);

        public ValueTask DisposeAsync() => Hub.DisposeAsync();
    }
}
