using System.Globalization;

namespace OsX86.Network;

/// <summary>Why a guest's lookup or connection failed (<see cref="GuestNetworkException.Code"/>).</summary>
public static class GuestNetworkErrors
{
    /// <summary>The name is not a host name (the guest gets NXDOMAIN, <c>ENOTFOUND</c>).</summary>
    public const string NameNotFound = "name-not-found";

    /// <summary>No relay can resolve a name now (the guest gets SERVFAIL): there is no Kazo server.</summary>
    public const string ResolverUnavailable = "resolver-unavailable";

    /// <summary>The connection was refused: a limit, a rule, the window, the relay (the journal says which).</summary>
    public const string Refused = "refused";

    /// <summary>The flow or the VM's network went away under the call.</summary>
    public const string Closed = "closed";
}

/// <summary>A refused lookup or connection of an unkernel guest (ADR 0004 of Os-x86).</summary>
public sealed class GuestNetworkException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="code">One of <see cref="GuestNetworkErrors"/>.</param>
    /// <param name="message">The description.</param>
    /// <param name="reason">The journal reason (<see cref="NetworkJournalReasons"/>), when the refusal was journaled.</param>
    public GuestNetworkException(string code, string message, string? reason = null)
        : base(message)
    {
        Code = code;
        Reason = reason;
    }

    /// <summary>Creates the exception (serialization and analyzers).</summary>
    public GuestNetworkException()
        : this(GuestNetworkErrors.Closed, "The guest's network is closed.")
    {
    }

    /// <summary>Creates the exception (analyzers).</summary>
    public GuestNetworkException(string message)
        : this(GuestNetworkErrors.Refused, message)
    {
    }

    /// <summary>Creates the exception: the flow ended under a call.</summary>
    public GuestNetworkException(string message, Exception innerException)
        : base(message, innerException)
    {
        Code = GuestNetworkErrors.Closed;
    }

    /// <summary>What happened: one of <see cref="GuestNetworkErrors"/>.</summary>
    public string Code { get; }

    /// <summary>The journal reason of a refusal (<see cref="NetworkJournalReasons"/>), or <see langword="null"/>.</summary>
    public string? Reason { get; }
}

/// <summary>
/// The way out of an unkernel VM (ADR 0004 of Os-x86, work item 4 of the Android plan). unkernel
/// keeps its own TCP/IP stack (Linux's) and leaves at the level of connections, not frames: its
/// network backend asks for a lookup or a connection, and this class answers them with the same
/// policy as the frame gateway of the v86 VMs. Each <see cref="ConnectAsync"/> goes through the
/// limits (ports, flows per identity and per user, counted with the gateway's), the decision
/// (rules, then the permission window), the relay (one <see cref="IRelayStream"/> with the VM's
/// identity) and the journal. <see cref="Lookup"/> gives a name a stable address of
/// <c>198.18.0.0/15</c>; a connection to that address is decided and relayed <b>by the name</b>
/// (the name checked is the one connected, §3), and the relay resolves it on the server. Without a
/// relay, a name does not resolve (§2). UDP never leaves (§5); there is no private switch (§6).
/// Created by <see cref="UserNetwork.AttachConnections"/>; disposing it ends its flows.
/// </summary>
public sealed class RelayNetworkBackend : IAsyncDisposable
{
    /// <summary>The first address handed out for names (RFC 2544's benchmark range, never routed).</summary>
    public static readonly Ipv4Address NameAddressBase = Ipv4Address.Of(198, 18, 0, 0);

    /// <summary>The length of the prefix of <see cref="NameAddressBase"/>: 131 072 addresses.</summary>
    public const int NameAddressPrefixLength = 15;

    /// <summary>
    /// The names remembered at once. The least recently used goes first: a guest that keeps a name
    /// longer than that connects to an address nobody answers (a reserved refusal), and looks it up again.
    /// </summary>
    public const int NameTableSize = 4096;

    private static readonly TimeSpan RefusalJournalInterval = TimeSpan.FromSeconds(60);
    private readonly UserNetwork _network;
    private readonly List<GuestFlow> _flows = [];
    private readonly Lock _namesLock = new();
    private readonly Dictionary<string, (Ipv4Address Address, long LastUse)> _names = new(StringComparer.Ordinal);
    private readonly Dictionary<Ipv4Address, string> _addresses = [];
    private readonly Dictionary<(string, int, string), DateTimeOffset> _refusalsJournaled = [];
    private uint _nextName = 1;
    private long _uses;
    private bool _disposed;

    internal RelayNetworkBackend(UserNetwork network, Guid vmId, string vmName)
    {
        _network = network;
        VmId = vmId;
        VmName = vmName;
    }

    /// <summary>The VM.</summary>
    public Guid VmId { get; }

    /// <summary>The VM's name (for the permission window).</summary>
    public string VmName { get; }

    /// <summary>The identity of every flow: the VM itself (an Android VM has no prefix).</summary>
    public FlowIdentity Identity => new(VmId, null);

    /// <summary>The user's network.</summary>
    public UserNetwork Network => _network;

    /// <summary>The flows of this VM now (deciding or open).</summary>
    public int FlowCount
    {
        get
        {
            lock (_network.Sync)
            {
                return _flows.Count;
            }
        }
    }

    /// <summary>The flows that count for the limits (called under the network's lock).</summary>
    internal int CountedFlows => _flows.Count;

    /// <summary>The lock of the flows.</summary>
    internal Lock Sync => _network.Sync;

    /// <summary>
    /// The addresses of a name, as the guest's DNS gets them: an IPv4 address as itself; a host name
    /// as one stable address of <see cref="NameAddressBase"/> (the relay resolves the name when the
    /// guest connects).
    /// </summary>
    /// <exception cref="GuestNetworkException"><see cref="GuestNetworkErrors.NameNotFound"/> for a name that is not a host name; <see cref="GuestNetworkErrors.ResolverUnavailable"/> without a relay.</exception>
    public IReadOnlyList<string> Lookup(string name)
    {
        string host = Normalize(name);
        if (Ipv4Address.TryParse(host, out Ipv4Address literal))
        {
            return [literal.ToString()];
        }

        if (!IsHostName(host))
        {
            throw new GuestNetworkException(GuestNetworkErrors.NameNotFound, $"'{Shorten(name)}' is not a host name.");
        }

        if (!_network.ResolvesNames)
        {
            throw new GuestNetworkException(GuestNetworkErrors.ResolverUnavailable, "No relay resolves names: the VM has no network without a Kazo server.");
        }

        lock (_namesLock)
        {
            if (_disposed)
            {
                throw new GuestNetworkException(GuestNetworkErrors.Closed, "The VM is no longer on the network.");
            }

            long use = ++_uses;
            if (_names.TryGetValue(host, out (Ipv4Address Address, long LastUse) known))
            {
                _names[host] = (known.Address, use);
                return [known.Address.ToString()];
            }

            if (_names.Count >= NameTableSize)
            {
                string oldest = _names.MinBy(pair => pair.Value.LastUse).Key;
                _addresses.Remove(_names[oldest].Address);
                _names.Remove(oldest);
            }

            Ipv4Address address;
            do
            {
                address = new Ipv4Address(NameAddressBase.Value + _nextName);
                _nextName = (_nextName % ((1u << (32 - NameAddressPrefixLength)) - 2)) + 1; // never the first nor the last address
            }
            while (_addresses.ContainsKey(address));

            _names[host] = (address, use);
            _addresses[address] = host;
            return [address.ToString()];
        }
    }

    /// <summary>
    /// Opens a connection of the guest to <paramref name="host"/>:<paramref name="port"/>: limits,
    /// decision, relay, journal, in this order; a refused connection never reaches the relay.
    /// </summary>
    /// <param name="host">The address the guest connects to (an address <see cref="Lookup"/> gave stands for its name), or a host name.</param>
    /// <param name="port">The TCP port.</param>
    /// <param name="cancellationToken">The guest gave up: the flow is forgotten, nothing is journaled.</param>
    /// <exception cref="GuestNetworkException">The connection was refused (<see cref="GuestNetworkException.Reason"/> says why) or the network went away.</exception>
    public async Task<GuestFlow> ConnectAsync(string host, int port, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string target = Target(host, port);
        NetworkLimits limits = _network.Limits;
        var flow = new GuestFlow(this, target, port, _network.Time.GetUtcNow());
        lock (_network.Sync)
        {
            if (_disposed)
            {
                throw new GuestNetworkException(GuestNetworkErrors.Closed, "The VM is no longer on the network.");
            }

            string? refusal = !limits.AllowedPorts.Contains(port) ? NetworkJournalReasons.Port
                : _flows.Count >= limits.MaxFlowsPerIdentity ? NetworkJournalReasons.FlowsPerIdentity
                : _network.TotalFlowCount >= limits.MaxFlowsPerUser ? NetworkJournalReasons.FlowsPerUser
                : null;
            if (refusal is not null)
            {
                throw Refused(target, port, refusal, null, null);
            }

            _flows.Add(flow);
        }

        IRelayStream relay;
        FlowDecision decision;
        using (var timeout = new CancellationTokenSource(limits.DecisionTimeout, _network.Time))
        using (CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, flow.Stop.Token, timeout.Token, _network.Lifetime))
        {
            try
            {
                decision = await _network.Policy.DecideAsync(Identity, VmName, target, port, linked.Token).ConfigureAwait(false);
                if (!decision.Allowed)
                {
                    throw Refuse(flow, decision.Reason, decision.RuleId, null);
                }

                try
                {
                    relay = await _network.Relay.ConnectAsync(new RelayFlowRequest(Identity, target, port), linked.Token).ConfigureAwait(false);
                }
                catch (RelayException exception)
                {
                    throw Refuse(flow, NetworkJournalReasons.Relay, decision.RuleId, exception.Code);
                }
            }
            catch (OperationCanceledException) when (flow.Stop.IsCancellationRequested || _network.Lifetime.IsCancellationRequested)
            {
                Forget(flow);
                throw new GuestNetworkException(GuestNetworkErrors.Closed, "The VM left the network while its connection waited.");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                Forget(flow); // the guest gave up: nothing to tell it
                throw;
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                throw Refuse(flow, NetworkJournalReasons.Undecided, null, null); // never answered: it never holds a slot for good
            }
            catch (OperationCanceledException)
            {
                throw Refuse(flow, NetworkJournalReasons.Relay, null, RelayException.Unreachable); // the relay gave up on its own (its timeout)
            }
            catch (Exception exception) when (exception is not GuestNetworkException)
            {
                // A window or a rule store that failed: refused this time, never left waiting.
                _network.ReportBackgroundError(exception);
                throw Refuse(flow, NetworkJournalReasons.Undecided, null, null);
            }
        }

        lock (_network.Sync)
        {
            if (!flow.TryOpen(relay, decision))
            {
                _ = relay.DisposeAsync().AsTask();
                throw new GuestNetworkException(GuestNetworkErrors.Closed, "The VM left the network while its connection opened.");
            }

            _network.WriteJournal(Entry(target, port, NetworkJournalEvent.Opened, decision.Reason) with { Rule = decision.RuleId });
        }

        return flow;
    }

    /// <summary>
    /// A datagram flow the guest tried to open (UDP other than DNS, which <see cref="Lookup"/>
    /// answers): it never leaves (ADR 0004 §5), and is written to the journal once a minute per
    /// destination.
    /// </summary>
    public void RefuseDatagram(string host, int port)
    {
        string target = Normalize(host);
        if (port is < 1 or > 65535 || (!Ipv4Address.TryParse(target, out _) && !IsHostName(target)))
        {
            return;
        }

        string name = NameOf(target);
        lock (_network.Sync)
        {
            if (!_disposed)
            {
                JournalRefusal(Entry(name, port, NetworkJournalEvent.Refused, NetworkJournalReasons.Udp) with { Detail = port == 53 ? "udp/53 (dns)" : "udp" });
            }
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        lock (_network.Sync)
        {
            if (_disposed)
            {
                return ValueTask.CompletedTask;
            }

            _disposed = true;
            foreach (GuestFlow flow in _flows.ToList())
            {
                CloseLocked(flow, NetworkJournalReasons.VmStopped);
            }
        }

        lock (_namesLock)
        {
            _names.Clear();
            _addresses.Clear();
        }

        _network.Detach(this);
        return ValueTask.CompletedTask;
    }

    /// <summary>Cuts the flows idle longer than the limit (called under the network's lock, a few times a second).</summary>
    internal void Tick(DateTimeOffset now)
    {
        foreach ((string, int, string) key in _refusalsJournaled.Where(pair => now - pair.Value >= RefusalJournalInterval).Select(pair => pair.Key).ToList())
        {
            _refusalsJournaled.Remove(key);
        }

        foreach (GuestFlow flow in _flows.Where(flow => flow.IsOpen && now - flow.LastActivity >= _network.Limits.IdleTimeout).ToList())
        {
            CloseLocked(flow, NetworkJournalReasons.Idle);
        }
    }

    /// <summary>Ends a flow and writes its journal entry (under the network's lock).</summary>
    internal void CloseLocked(GuestFlow flow, string reason)
    {
        if (!_flows.Remove(flow))
        {
            return;
        }

        bool opened = flow.IsOpen;
        flow.MarkClosed();
        if (opened)
        {
            _network.WriteJournal(Entry(flow.Host, flow.Port, NetworkJournalEvent.Closed, reason) with
            {
                Rule = flow.RuleId,
                BytesOut = flow.BytesOut,
                BytesIn = flow.BytesIn,
                DurationMs = (long)(_network.Time.GetUtcNow() - flow.Started).TotalMilliseconds,
            });
        }
    }

    /// <summary>Notes traffic on a flow (under the network's lock).</summary>
    internal void Touch(GuestFlow flow) => flow.LastActivity = _network.Time.GetUtcNow();

    /// <summary>Lower case, without the final dot of a fully qualified name, trimmed.</summary>
    private static string Normalize(string? host)
    {
        string value = (host ?? string.Empty).Trim();
        if (value.EndsWith('.'))
        {
            value = value[..^1];
        }

        return value.ToLowerInvariant();
    }

    /// <summary>A name of labels of letters, digits and dashes (63 at most each), with at least one letter, 253 in all.</summary>
    private static bool IsHostName(string host)
    {
        if (!NetworkDestination.IsValidHost(host) || !host.Any(char.IsAsciiLetter))
        {
            return false;
        }

        foreach (string label in host.Split('.'))
        {
            if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Addresses no flow goes to: unspecified (0/8), loopback (127/8), link-local (169.254/16), multicast and above (224/3).</summary>
    private static bool IsReserved(Ipv4Address address) =>
        address.IsIn(Ipv4Address.Of(0, 0, 0, 0), 8)
        || address.IsIn(Ipv4Address.Of(127, 0, 0, 0), 8)
        || address.IsIn(Ipv4Address.Of(169, 254, 0, 0), 16)
        || address.IsIn(Ipv4Address.Of(224, 0, 0, 0), 3);

    private static string Shorten(string? text) => text is null ? string.Empty : text.Length <= 64 ? text : text[..64] + "…";

    /// <summary>
    /// What a connection names: the name behind an address <see cref="Lookup"/> gave, an IPv4
    /// address, or a host name. A reserved address (and a name address nobody was given) is refused.
    /// </summary>
    private string Target(string host, int port)
    {
        string target = Normalize(host);
        if (port is < 1 or > 65535)
        {
            throw new GuestNetworkException(GuestNetworkErrors.Refused, $"{port.ToString(CultureInfo.InvariantCulture)} is not a TCP port.");
        }

        if (Ipv4Address.TryParse(target, out Ipv4Address address))
        {
            if (address.IsIn(NameAddressBase, NameAddressPrefixLength))
            {
                return NameAt(address) ?? throw RefusedLocked(target, port, "name-address");
            }

            return IsReserved(address) ? throw RefusedLocked(target, port, null) : address.ToString();
        }

        if (!IsHostName(target))
        {
            throw new GuestNetworkException(GuestNetworkErrors.Refused, $"'{Shorten(host)}' is not a host.");
        }

        if (!_network.ResolvesNames)
        {
            throw new GuestNetworkException(GuestNetworkErrors.ResolverUnavailable, "No relay resolves names: the VM has no network without a Kazo server.");
        }

        return target;
    }

    private GuestNetworkException RefusedLocked(string target, int port, string? detail)
    {
        lock (_network.Sync)
        {
            return Refused(target, port, NetworkJournalReasons.Reserved, null, detail);
        }
    }

    private string? NameAt(Ipv4Address address)
    {
        lock (_namesLock)
        {
            if (!_addresses.TryGetValue(address, out string? name))
            {
                return null;
            }

            _names[name] = (address, ++_uses);
            return name;
        }
    }

    /// <summary>The name behind an address <see cref="Lookup"/> gave, or the text itself.</summary>
    private string NameOf(string target) =>
        Ipv4Address.TryParse(target, out Ipv4Address address) && address.IsIn(NameAddressBase, NameAddressPrefixLength) ? NameAt(address) ?? target : target;

    /// <summary>Refuses a flow that waited for its decision: removed, journaled, an exception for the guest.</summary>
    private GuestNetworkException Refuse(GuestFlow flow, string reason, int? rule, string? detail)
    {
        lock (_network.Sync)
        {
            _flows.Remove(flow);
            flow.MarkClosed();
            return Refused(flow.Host, flow.Port, reason, rule, detail);
        }
    }

    /// <summary>Journals a refusal (once a minute per destination and reason) and makes its exception; under the network's lock.</summary>
    private GuestNetworkException Refused(string host, int port, string reason, int? rule, string? detail)
    {
        JournalRefusal(Entry(host, port, NetworkJournalEvent.Refused, reason) with { Rule = rule, Detail = detail });
        string why = detail is null ? reason : reason + ": " + detail;
        return new GuestNetworkException(GuestNetworkErrors.Refused, $"The connection to {host}:{port.ToString(CultureInfo.InvariantCulture)} was refused ({why}).", reason);
    }

    private void Forget(GuestFlow flow)
    {
        lock (_network.Sync)
        {
            _flows.Remove(flow);
            flow.MarkClosed();
        }
    }

    private void JournalRefusal(NetworkJournalEntry entry)
    {
        var key = (entry.Host, entry.Port, entry.Reason);
        DateTimeOffset now = _network.Time.GetUtcNow();
        if (_refusalsJournaled.TryGetValue(key, out DateTimeOffset last) && now - last < RefusalJournalInterval)
        {
            return;
        }

        _refusalsJournaled[key] = now;
        _network.WriteJournal(entry);
    }

    private NetworkJournalEntry Entry(string host, int port, NetworkJournalEvent journalEvent, string reason) => new()
    {
        Time = default,
        Vm = VmId,
        Prefix = null,
        Host = host,
        Port = port,
        Event = journalEvent,
        Reason = reason,
    };
}

/// <summary>
/// One connection of an unkernel guest, opened through the relay: bytes both ways, then each side
/// closes. Its counters and idle time feed the journal and the limits like a flow of the gateway.
/// Disposing it ends it: <c>ended</c> when both sides finished, <c>reset</c> otherwise.
/// </summary>
public sealed class GuestFlow : IAsyncDisposable
{
    private readonly RelayNetworkBackend _backend;
    private IRelayStream? _relay;
    private bool _open;
    private bool _closed;
    private bool _readEnded;
    private bool _writesEnded;

    internal GuestFlow(RelayNetworkBackend backend, string host, int port, DateTimeOffset started)
    {
        _backend = backend;
        Host = host;
        Port = port;
        Started = started;
        LastActivity = started;
    }

    /// <summary>The destination: the name the guest looked up, or an IPv4 address.</summary>
    public string Host { get; }

    /// <summary>The destination port.</summary>
    public int Port { get; }

    /// <summary>Bytes the guest sent.</summary>
    public long BytesOut { get; private set; }

    /// <summary>Bytes the guest received.</summary>
    public long BytesIn { get; private set; }

    internal DateTimeOffset Started { get; }

    internal DateTimeOffset LastActivity { get; set; }

    internal int? RuleId { get; private set; }

    internal bool IsOpen => _open && !_closed;

    internal CancellationTokenSource Stop { get; } = new();

    /// <summary>Reads what the destination sent; 0 at its end.</summary>
    /// <exception cref="GuestNetworkException"><see cref="GuestNetworkErrors.Closed"/>: the flow ended (idle, VM stopped, relay failed).</exception>
    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        IRelayStream relay = Relay();
        int count;
        using (CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Stop.Token))
        {
            try
            {
                count = await relay.ReadAsync(buffer, linked.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (Failed(exception, cancellationToken))
            {
                throw Lost(exception);
            }
        }

        lock (_backend.Sync)
        {
            _backend.Touch(this);
            if (count == 0)
            {
                _readEnded = true;
            }
            else
            {
                BytesIn += count;
            }
        }

        return count;
    }

    /// <summary>Sends bytes to the destination.</summary>
    /// <exception cref="GuestNetworkException"><see cref="GuestNetworkErrors.Closed"/>: the flow ended.</exception>
    public async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        IRelayStream relay = Relay();
        using (CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Stop.Token))
        {
            try
            {
                await relay.WriteAsync(data, linked.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (Failed(exception, cancellationToken))
            {
                throw Lost(exception);
            }
        }

        lock (_backend.Sync)
        {
            _backend.Touch(this);
            BytesOut += data.Length;
        }
    }

    /// <summary>The guest finished sending (its FIN): the destination sees the end of its input.</summary>
    /// <exception cref="GuestNetworkException"><see cref="GuestNetworkErrors.Closed"/>: the flow ended.</exception>
    public async ValueTask CompleteWritesAsync(CancellationToken cancellationToken)
    {
        IRelayStream relay = Relay();
        using (CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Stop.Token))
        {
            try
            {
                await relay.CompleteWritesAsync(linked.Token).ConfigureAwait(false);
            }
            catch (Exception exception) when (Failed(exception, cancellationToken))
            {
                throw Lost(exception);
            }
        }

        lock (_backend.Sync)
        {
            _writesEnded = true;
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        lock (_backend.Sync)
        {
            _backend.CloseLocked(this, _readEnded && _writesEnded ? NetworkJournalReasons.Ended : NetworkJournalReasons.Reset);
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>Takes the relay stream once allowed (false when the flow ended while it was decided).</summary>
    internal bool TryOpen(IRelayStream relay, FlowDecision decision)
    {
        if (_closed)
        {
            return false;
        }

        _relay = relay;
        _open = true;
        RuleId = decision.RuleId;
        return true;
    }

    /// <summary>Marks the flow closed: the calls under way end, the relay stream goes.</summary>
    internal void MarkClosed()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        Stop.Cancel();
        if (_relay is { } relay)
        {
            _ = relay.DisposeAsync().AsTask();
        }
    }

    /// <summary>Whether an exception ends the flow (anything but the caller's own cancellation).</summary>
    private static bool Failed(Exception exception, CancellationToken cancellationToken) =>
        !(exception is OperationCanceledException && cancellationToken.IsCancellationRequested);

    private IRelayStream Relay()
    {
        lock (_backend.Sync)
        {
            if (_closed || _relay is not { } relay)
            {
                throw new GuestNetworkException(GuestNetworkErrors.Closed, "The flow is closed.");
            }

            return relay;
        }
    }

    private GuestNetworkException Lost(Exception exception)
    {
        lock (_backend.Sync)
        {
            if (!_closed)
            {
                _backend.CloseLocked(this, NetworkJournalReasons.Relay); // the relay failed under the flow
            }
        }

        return new GuestNetworkException("The flow ended: " + exception.Message, exception);
    }
}
