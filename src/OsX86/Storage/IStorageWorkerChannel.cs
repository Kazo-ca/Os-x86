namespace OsX86.Storage;

/// <summary>
/// The link between <see cref="ImageStore"/> and the Web Worker that downloads, verifies and
/// stores images: a channel that carries the JSON messages of the storage protocol (see
/// <c>wwwroot/storage/storage-worker.js</c>) in both directions. <see cref="JsStorageWorkerChannel"/>
/// is the real one (JS interop through the host module); tests provide their own.
/// </summary>
public interface IStorageWorkerChannel : IAsyncDisposable
{
    /// <summary>Starts the worker; <paramref name="onMessage"/> receives every message it posts, as JSON.</summary>
    ValueTask StartAsync(Func<string, ValueTask> onMessage, CancellationToken cancellationToken);

    /// <summary>Sends a JSON command to the worker.</summary>
    ValueTask PostAsync(string json, CancellationToken cancellationToken);

    /// <summary>
    /// Sends a JSON command with a file of the browser attached (ADR 0003: <c>read-pack</c> and
    /// <c>import</c>). The file goes to the worker as the browser's own <c>File</c>, never through .NET:
    /// the worker reads it in slices, so a pack of several gigabytes never sits in memory.
    /// </summary>
    /// <param name="json">The command.</param>
    /// <param name="file">The file, in the form the channel knows (an <c>IJSObjectReference</c> for <see cref="JsStorageWorkerChannel"/>).</param>
    /// <param name="cancellationToken">Cancels the post.</param>
    /// <exception cref="ArgumentException">The channel does not know this kind of file.</exception>
    ValueTask PostWithFileAsync(string json, object file, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This storage worker channel cannot carry a file.");
}
