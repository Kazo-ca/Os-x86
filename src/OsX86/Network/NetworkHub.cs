using System.Threading.Channels;
using OsX86.Interface;
using OsX86.Prefixes;

namespace OsX86.Network;

/// <summary>
/// The private networks of every user of the machine (plan §7: <c>Network/</c>): one switch,
/// gateway, rule book, journal and policy per user, created on first use; the relay and the
/// permission window are shared (each request names its user). One hub per VM manager.
/// </summary>
public sealed class NetworkHub : IAsyncDisposable
{
    private readonly Dictionary<Guid, UserNetwork> _users = [];
    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _lifetime = new();
    private bool _disposed;

    /// <summary>Creates the hub.</summary>
    /// <param name="store">Where the rules and the journals are kept.</param>
    /// <param name="relay">The way out (the relay of Kazo when ADR 0255 is coded; <see cref="UnavailableRelay"/> until then).</param>
    /// <param name="prompt">The permission window (<see cref="UnavailablePermissionPrompt"/> until ADR 0246 is in a released Kazo).</param>
    /// <param name="limits">The limits of every flow.</param>
    /// <param name="time">The clock, replaced by the tests.</param>
    public NetworkHub(INetworkStore store, IRelayConnector relay, INetworkPermissionPrompt prompt, NetworkLimits? limits = null, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(relay);
        ArgumentNullException.ThrowIfNull(prompt);
        Store = store;
        Relay = relay;
        Prompt = prompt;
        Limits = limits ?? new NetworkLimits();
        Limits.Validate();
        Time = time ?? TimeProvider.System;
    }

    /// <summary>A hub without relay nor window: rules and journal work, every allowed flow fails at the relay.</summary>
    public static NetworkHub Unavailable() => new(new InMemoryNetworkStore(), UnavailableRelay.Instance, UnavailablePermissionPrompt.Instance);

    /// <summary>Where the rules and journals are kept.</summary>
    public INetworkStore Store { get; }

    /// <summary>The relay.</summary>
    public IRelayConnector Relay { get; }

    /// <summary>The permission window.</summary>
    public INetworkPermissionPrompt Prompt { get; }

    /// <summary>The limits.</summary>
    public NetworkLimits Limits { get; }

    /// <summary>The clock.</summary>
    public TimeProvider Time { get; }

    /// <summary>Raised for an error of a background task of a network (a journal that could not be written).</summary>
    public event EventHandler<Exception>? BackgroundError;

    /// <summary>The network of a user, created on first use.</summary>
    public UserNetwork For(Guid userId)
    {
        if (userId == Guid.Empty)
        {
            throw new ArgumentException("A network belongs to a user.", nameof(userId));
        }

        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_users.TryGetValue(userId, out UserNetwork? network))
            {
                network = new UserNetwork(userId, this, _lifetime.Token);
                _users[userId] = network;
            }

            return network;
        }
    }

    internal void ReportError(Exception exception) => BackgroundError?.Invoke(this, exception);

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        List<UserNetwork> networks;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            networks = [.. _users.Values];
            _users.Clear();
        }

        await _lifetime.CancelAsync().ConfigureAwait(false);
        foreach (UserNetwork network in networks)
        {
            await network.DisposeAsync().ConfigureAwait(false);
        }

        _lifetime.Dispose();
    }
}

/// <summary>
/// The private network of one user: the switch its running VMs are plugged into, the gateway, the
/// slots of the address plan, the rules, the journal and the policy.
/// </summary>
public sealed class UserNetwork : IGatewayHost, IAsyncDisposable
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(100);
    private readonly NetworkHub _hub;
    private readonly PrivateSwitch _switch;
    private readonly NetworkGateway _gateway;
    private readonly Dictionary<int, VmNetworkAttachment> _vms = [];
    private readonly Dictionary<Guid, RelayNetworkBackend> _connectionVms = [];
    private const int JournalQueueBound = 4096; // a guest that floods refusals loses entries, never the host's memory
    private readonly Channel<NetworkJournalEntry> _journalQueue = Channel.CreateBounded<NetworkJournalEntry>(new BoundedChannelOptions(JournalQueueBound) { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });
    private readonly Task _journalWriter;
    private readonly ITimer _ticker;

    internal UserNetwork(Guid userId, NetworkHub hub, CancellationToken lifetime)
    {
        UserId = userId;
        _hub = hub;
        Rules = new NetworkRuleBook(userId, hub.Store, hub.Time);
        Journal = new NetworkJournal(userId, hub.Store, hub.Time);
        Policy = new NetworkPolicy(Rules, hub.Prompt, lifetime);
        _gateway = new NetworkGateway(this, Policy, hub.Relay, hub.Limits, hub.Time, lifetime);
        _switch = new PrivateSwitch(_gateway);
        _journalWriter = Task.Run(WriteJournalAsync);
        _ticker = hub.Time.CreateTimer(_ => Tick(), null, TickInterval, TickInterval);
        Lifetime = lifetime;
    }

    /// <summary>The user.</summary>
    public Guid UserId { get; }

    /// <summary>The user's rules.</summary>
    public NetworkRuleBook Rules { get; }

    /// <summary>The user's journal.</summary>
    public NetworkJournal Journal { get; }

    /// <summary>The user's policy.</summary>
    public NetworkPolicy Policy { get; }

    /// <summary>The lock of every frame and flow of this network.</summary>
    public Lock Sync { get; } = new();

    /// <summary>Whether a connection may name its destination (a relay is there to resolve it, ADR 0004 of Os-x86 §2).</summary>
    public bool ResolvesNames => _hub.Relay.ResolvesNames;

    /// <summary>The limits of every flow.</summary>
    internal NetworkLimits Limits => _hub.Limits;

    /// <summary>The clock.</summary>
    internal TimeProvider Time => _hub.Time;

    /// <summary>The relay.</summary>
    internal IRelayConnector Relay => _hub.Relay;

    /// <summary>Ends when the hub goes away.</summary>
    internal CancellationToken Lifetime { get; }

    /// <summary>The flows of every VM of the user (gateway and connection VMs), for the per-user limit; under <see cref="Sync"/>.</summary>
    internal int TotalFlowCount => _gateway.FlowCount + ConnectionFlowCount;

    private int ConnectionFlowCount => _connectionVms.Values.Sum(static vm => vm.CountedFlows);

    /// <summary>The frames dropped so far, by reason (<see cref="DropReasons"/>).</summary>
    public IReadOnlyDictionary<string, long> Drops
    {
        get
        {
            lock (Sync)
            {
                return new Dictionary<string, long>(_switch.Drops, StringComparer.Ordinal);
            }
        }
    }

    /// <summary>The flows now: at the gateway (v86 VMs) and of the connection VMs (unkernel).</summary>
    public int FlowCount
    {
        get
        {
            lock (Sync)
            {
                return TotalFlowCount;
            }
        }
    }

    /// <summary>The unkernel VMs on the network now (ADR 0004 of Os-x86).</summary>
    public IReadOnlyList<RelayNetworkBackend> ConnectionVms
    {
        get
        {
            lock (Sync)
            {
                return [.. _connectionVms.Values];
            }
        }
    }

    /// <summary>The VMs plugged in now.</summary>
    public IReadOnlyList<VmNetworkAttachment> Attached
    {
        get
        {
            lock (Sync)
            {
                return [.. _vms.Values.OrderBy(vm => vm.VmSlot)];
            }
        }
    }

    /// <summary>Plugs a VM in: it gets the lowest free slot of the plan, its address, its port on the switch.</summary>
    /// <exception cref="X86Exception"><see cref="X86ErrorCodes.NetworkUnavailable"/> when every slot is taken.</exception>
    public VmNetworkAttachment Attach(Guid vmId, string vmName, INetworkPort port)
    {
        ArgumentException.ThrowIfNullOrEmpty(vmName);
        ArgumentNullException.ThrowIfNull(port);
        lock (Sync)
        {
            if (_vms.Values.Any(vm => vm.VmId == vmId) || _connectionVms.ContainsKey(vmId))
            {
                throw new InvalidOperationException($"The VM {vmId} is already on the network.");
            }

            int slot = Enumerable.Range(AddressPlan.FirstVmSlot, AddressPlan.LastVmSlot - AddressPlan.FirstVmSlot + 1).FirstOrDefault(candidate => !_vms.ContainsKey(candidate));
            if (slot == 0)
            {
                throw new X86Exception(X86ErrorCodes.NetworkUnavailable, $"The private network has no free address: {AddressPlan.LastVmSlot - AddressPlan.FirstVmSlot + 1} VMs run already.");
            }

            var attachment = new VmNetworkAttachment(this, vmId, vmName, slot);
            _vms[slot] = attachment;
            _switch.Attach(slot, port);
            return attachment;
        }
    }

    /// <summary>
    /// Gives a VM whose guest leaves at the level of connections (unkernel, ADR 0004 of Os-x86) its
    /// way out: no slot, no address, no port on the switch (§6: it does not see the v86 VMs); its
    /// connections go through the user's limits, rules, window, relay and journal.
    /// </summary>
    /// <exception cref="InvalidOperationException">The VM is already on the network.</exception>
    public RelayNetworkBackend AttachConnections(Guid vmId, string vmName)
    {
        ArgumentException.ThrowIfNullOrEmpty(vmName);
        lock (Sync)
        {
            if (_connectionVms.ContainsKey(vmId) || _vms.Values.Any(vm => vm.VmId == vmId))
            {
                throw new InvalidOperationException($"The VM {vmId} is already on the network.");
            }

            var backend = new RelayNetworkBackend(this, vmId, vmName);
            _connectionVms[vmId] = backend;
            return backend;
        }
    }

    /// <summary>The address and slots of a VM that runs, or <see langword="null"/>.</summary>
    public VmNetworkAttachment? Find(Guid vmId)
    {
        lock (Sync)
        {
            return _vms.Values.FirstOrDefault(vm => vm.VmId == vmId);
        }
    }

    /// <summary>Removes the rules of a deleted prefix, or of a deleted VM (<paramref name="prefix"/> null), and ends their flows.</summary>
    public async ValueTask ForgetAsync(Guid vmId, PrefixId? prefix, CancellationToken cancellationToken)
    {
        lock (Sync)
        {
            if (prefix is { } named)
            {
                _gateway.CloseIdentity(new FlowIdentity(vmId, named));
            }
        }

        await Rules.RemoveForAsync(vmId, prefix, cancellationToken).ConfigureAwait(false);
    }

    void IGatewayHost.Deliver(int vmSlot, byte[] frame) => _switch.Deliver(vmSlot, frame);

    void IGatewayHost.Drop(string reason) => _switch.Drop(reason);

    SourceIdentity? IGatewayHost.Resolve(int vmSlot, Ipv4Address source)
    {
        if (!AddressPlan.TryResolve(source, out int slot, out int? prefixSlot) || slot != vmSlot || !_vms.TryGetValue(slot, out VmNetworkAttachment? vm))
        {
            return null;
        }

        if (prefixSlot is not int prefixIndex)
        {
            return new SourceIdentity(new FlowIdentity(vm.VmId, null), vm.VmName);
        }

        return vm.PrefixAt(prefixIndex) is { } prefix ? new SourceIdentity(new FlowIdentity(vm.VmId, prefix), vm.VmName) : null;
    }

    void IGatewayHost.Journal(NetworkJournalEntry entry) => _journalQueue.Writer.TryWrite(entry);

    void IGatewayHost.ReportError(Exception exception) => _hub.ReportError(exception);

    int IGatewayHost.ConnectionFlowCount => ConnectionFlowCount;

    /// <summary>Writes a journal entry (in order, in the background).</summary>
    internal void WriteJournal(NetworkJournalEntry entry) => _journalQueue.Writer.TryWrite(entry);

    /// <summary>Reports an error of a background task.</summary>
    internal void ReportBackgroundError(Exception exception) => _hub.ReportError(exception);

    internal void Detach(RelayNetworkBackend backend)
    {
        lock (Sync)
        {
            if (_connectionVms.TryGetValue(backend.VmId, out RelayNetworkBackend? current) && current == backend)
            {
                _connectionVms.Remove(backend.VmId);
            }
        }
    }

    internal void Receive(int vmSlot, ReadOnlySpan<byte> frame)
    {
        lock (Sync)
        {
            _switch.Receive(vmSlot, frame);
        }
    }

    internal void Detach(VmNetworkAttachment attachment)
    {
        lock (Sync)
        {
            if (_vms.TryGetValue(attachment.VmSlot, out VmNetworkAttachment? current) && current == attachment)
            {
                _gateway.CloseVm(attachment.VmSlot);
                _switch.Detach(attachment.VmSlot);
                _vms.Remove(attachment.VmSlot);
            }
        }
    }

    internal void ClosePrefixFlows(Guid vmId, PrefixId prefix)
    {
        lock (Sync)
        {
            _gateway.CloseIdentity(new FlowIdentity(vmId, prefix));
        }
    }

    private void Tick()
    {
        try
        {
            lock (Sync)
            {
                _gateway.Tick();
                DateTimeOffset now = _hub.Time.GetUtcNow();
                foreach (RelayNetworkBackend vm in _connectionVms.Values)
                {
                    vm.Tick(now);
                }
            }
        }
        catch (Exception exception)
        {
            _hub.ReportError(exception);
        }
    }

    private async Task WriteJournalAsync()
    {
        await foreach (NetworkJournalEntry entry in _journalQueue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                await Journal.AppendAsync(entry, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _hub.ReportError(exception);
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _ticker.DisposeAsync().ConfigureAwait(false);
        foreach (VmNetworkAttachment vm in Attached)
        {
            Detach(vm);
        }

        foreach (RelayNetworkBackend vm in ConnectionVms)
        {
            await vm.DisposeAsync().ConfigureAwait(false);
        }

        _journalQueue.Writer.TryComplete();
        await _journalWriter.ConfigureAwait(false);
    }
}

/// <summary>
/// A running VM plugged into its user's network: its slot and address, the slots of its prefixes
/// (given when a prefix gets its network namespace in the guest, kept for the run). Frames of the
/// VM's card go in through <see cref="Receive"/>; disposing unplugs it and ends its flows.
/// </summary>
public sealed class VmNetworkAttachment : IAsyncDisposable
{
    private readonly UserNetwork _network;
    private readonly Dictionary<int, PrefixId> _prefixes = [];

    internal VmNetworkAttachment(UserNetwork network, Guid vmId, string vmName, int vmSlot)
    {
        _network = network;
        VmId = vmId;
        VmName = vmName;
        VmSlot = vmSlot;
    }

    /// <summary>The VM.</summary>
    public Guid VmId { get; }

    /// <summary>The VM's name (for the permission window).</summary>
    public string VmName { get; }

    /// <summary>The slot of the VM in the plan.</summary>
    public int VmSlot { get; }

    /// <summary>The VM's address.</summary>
    public Ipv4Address Address => AddressPlan.VmAddress(VmSlot);

    /// <summary>The user's network.</summary>
    public UserNetwork Network => _network;

    /// <summary>A frame the VM's card sent.</summary>
    public void Receive(ReadOnlySpan<byte> frame) => _network.Receive(VmSlot, frame);

    /// <summary>The slot of a prefix, given on first use (the lowest free one).</summary>
    /// <exception cref="X86Exception"><see cref="X86ErrorCodes.NetworkUnavailable"/> when every prefix slot of the VM is taken.</exception>
    public int SlotOf(PrefixId prefix)
    {
        lock (_network.Sync)
        {
            foreach ((int slot, PrefixId known) in _prefixes)
            {
                if (known == prefix)
                {
                    return slot;
                }
            }

            int free = Enumerable.Range(0, AddressPlan.PrefixSlots).FirstOrDefault(candidate => !_prefixes.ContainsKey(candidate), -1);
            if (free < 0)
            {
                throw new X86Exception(X86ErrorCodes.NetworkUnavailable, $"The VM has {AddressPlan.PrefixSlots} prefixes on the network already.");
            }

            _prefixes[free] = prefix;
            return free;
        }
    }

    /// <summary>The address of a prefix (its slot given on first use).</summary>
    public Ipv4Address AddressOf(PrefixId prefix) => AddressPlan.PrefixAddress(VmSlot, SlotOf(prefix));

    /// <summary>Frees the slot of a deleted prefix and ends its flows.</summary>
    public void Release(PrefixId prefix)
    {
        _network.ClosePrefixFlows(VmId, prefix);
        lock (_network.Sync)
        {
            foreach (int slot in _prefixes.Where(pair => pair.Value == prefix).Select(pair => pair.Key).ToList())
            {
                _prefixes.Remove(slot);
            }
        }
    }

    internal PrefixId? PrefixAt(int slot) => _prefixes.TryGetValue(slot, out PrefixId prefix) ? prefix : null;

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        _network.Detach(this);
        return ValueTask.CompletedTask;
    }
}
