namespace OsX86.Engine;

/// <summary>
/// An engine whose guest leaves the VM at the level of connections, not frames (unkernel, ADR 0004
/// of Os-x86): the worker's network backend posts <c>net-*</c> messages (a lookup, a connection,
/// its bytes) that come out through <see cref="NetworkMessageReceived"/>, and the host's answers go
/// back through <see cref="PostNetworkMessageAsync"/>. <see cref="Network.RelayNetworkBridge"/>
/// reads and writes them; the protocol is in <c>docs/fr/reseau-unkernel.md</c> and
/// <c>wwwroot/engine/unkernel-net.js</c>. Only when the engine was started with
/// <see cref="EngineStartOptions.Network"/>.
/// </summary>
public interface IConnectionNetworkEngine
{
    /// <summary>Raised with each <c>net-*</c> message of the worker (JSON), in order.</summary>
    event EventHandler<NetworkMessageEventArgs>? NetworkMessageReceived;

    /// <summary>Posts a <c>net-*</c> message (JSON) to the worker.</summary>
    /// <exception cref="EngineStateException">The engine is not running.</exception>
    ValueTask PostNetworkMessageAsync(string json, CancellationToken cancellationToken);
}

/// <summary>Arguments of <see cref="IConnectionNetworkEngine.NetworkMessageReceived"/>.</summary>
/// <param name="json">The message, as the worker posted it.</param>
public sealed class NetworkMessageEventArgs(string json) : EventArgs
{
    /// <summary>The message, as the worker posted it.</summary>
    public string Json { get; } = json;
}
