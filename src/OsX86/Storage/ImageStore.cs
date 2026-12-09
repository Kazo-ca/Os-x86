namespace OsX86.Storage;

/// <summary>
/// The image repository in the origin private file system (plan section 1, decisions 203 A and
/// 177 A): downloads images through the storage worker (fetch, SHA-256 per chunk, write with a
/// sync access handle, resume state), lists, verifies and deletes them, and reports the storage
/// estimate. The C# side owns the decisions: it validates the manifest before anything is
/// written (decision 169) and computes the <see cref="ResumePlan"/>; the worker executes.
/// One operation per request; several requests may be in flight (a list during a download).
/// </summary>
public sealed class ImageStore : IAsyncDisposable
{
    private static readonly TimeSpan CancelAcknowledgeTimeout = TimeSpan.FromSeconds(5);

    private readonly IStorageWorkerChannel _channel;
    private readonly TimeProvider _time;
    private readonly Lock _lock = new();
    private readonly Dictionary<int, PendingRequest> _pending = [];
    private readonly TaskCompletionSource<StorageMessage> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _channelStart;
    private StorageException? _faulted;
    private int _nextId;
    private bool _disposed;

    /// <summary>Creates a store on a worker channel; the worker starts with the first operation.</summary>
    public ImageStore(IStorageWorkerChannel channel, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(channel);
        _channel = channel;
        _time = time ?? TimeProvider.System;
        _ = _ready.Task.ContinueWith(static task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously); // observed: a failed start is reported through the operations
    }

    /// <summary>Raised for an error the worker reports outside any request (a crash, a message that is not the protocol).</summary>
    public event EventHandler<StorageException>? UnroutedErrorReported;

    /// <summary>Whether the worker reported the OPFS available (null until the worker is ready).</summary>
    public bool? OpfsAvailable { get; private set; }

    /// <summary>Whether the worker reported the Web Locks API available (null until the worker is ready).</summary>
    public bool? WebLocksAvailable { get; private set; }

    /// <summary>Where a logical file of an image is in the OPFS: the payload path and the range in it.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorCodes.NotFound"/> when the manifest has no such file.</exception>
    public static ImageFileLocation Locate(ImageManifest manifest, string file)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentException.ThrowIfNullOrEmpty(file);
        if (!manifest.Files.TryGetValue(file, out ImageFileEntry? entry))
        {
            throw new StorageException(StorageErrorCodes.NotFound, $"The image {manifest.Image} {manifest.Version} has no file '{file}'.");
        }

        return new ImageFileLocation(StorageLayout.PayloadPath(manifest.Image, manifest.Version), entry.Offset, entry.Size);
    }

    /// <summary>The image versions present in the repository, complete or not.</summary>
    public ValueTask<IReadOnlyList<StoredImage>> ListAsync(CancellationToken cancellationToken) => ListAsync(null, cancellationToken);

    /// <summary>The image versions of the shared repository (<paramref name="owner"/> null) or of a user's personal one (ADR 0003), complete or not.</summary>
    public async ValueTask<IReadOnlyList<StoredImage>> ListAsync(Guid? owner, CancellationToken cancellationToken)
    {
        CheckOwner(owner);
        int id = await PrepareAsync(cancellationToken).ConfigureAwait(false);
        StorageMessage answer = await RequestAsync(StorageProtocol.List(id, owner), id, StorageProtocol.Types.Images, null, cancellationToken).ConfigureAwait(false);
        return (answer.Images ?? []).Select(entry => ToStoredImage(entry) with { Owner = owner }).ToList();
    }

    /// <summary>What the browser reports about the storage of the origin, plus what the repository occupies.</summary>
    public async ValueTask<StorageEstimate> EstimateAsync(CancellationToken cancellationToken)
    {
        int id = await PrepareAsync(cancellationToken).ConfigureAwait(false);
        StorageMessage answer = await RequestAsync(StorageProtocol.Estimate(id), id, StorageProtocol.Types.Estimate, null, cancellationToken).ConfigureAwait(false);
        return new StorageEstimate(answer.Usage, answer.Quota, answer.RepositoryBytes) { FeatureBytes = answer.FeatureBytes ?? answer.RepositoryBytes };
    }

    /// <summary>
    /// Writes the marker file of ADR 0250 of Kazo, <see cref="StorageLayout.MarkerPath"/>: Kazo checks
    /// at each boot that it still exists, and tells the Feature when the browser erased its storage.
    /// </summary>
    public async ValueTask WriteMarkerAsync(CancellationToken cancellationToken)
    {
        int id = await PrepareAsync(cancellationToken).ConfigureAwait(false);
        await RequestAsync(StorageProtocol.WriteMarker(id, MarkerText), id, StorageProtocol.Types.Done, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The text of the marker: versioned (plan §13), naming the feature that owns the tree.</summary>
    private const string MarkerText = "{\"format\":1,\"feature\":\"ca.kazo.x86\"}";

    /// <summary>The text of a file of a user (<see cref="StorageLayout.UserFilePath"/>, decision 287 A), or <see langword="null"/> when it does not exist.</summary>
    /// <exception cref="ArgumentException">The user is <see cref="Guid.Empty"/> or the name is not a file of a user.</exception>
    public async ValueTask<string?> ReadUserFileAsync(Guid user, string name, CancellationToken cancellationToken)
    {
        StorageLayout.CheckUserFile(user, name);
        int id = await PrepareAsync(cancellationToken).ConfigureAwait(false);
        StorageMessage answer = await RequestAsync(StorageProtocol.ReadUserFile(id, user, name), id, StorageProtocol.Types.Text, null, cancellationToken).ConfigureAwait(false);
        return answer.Text;
    }

    /// <summary>Replaces a file of a user, creating its directory (decision 287 A).</summary>
    /// <exception cref="ArgumentException">The user is <see cref="Guid.Empty"/> or the name is not a file of a user.</exception>
    /// <exception cref="StorageException"><see cref="StorageErrorCodes.WriteFailed"/>: the text is more than <see cref="StorageLayout.MaxUserFileBytes"/>.</exception>
    public async ValueTask WriteUserFileAsync(Guid user, string name, string text, CancellationToken cancellationToken)
    {
        StorageLayout.CheckUserFile(user, name);
        ArgumentNullException.ThrowIfNull(text);
        if (System.Text.Encoding.UTF8.GetByteCount(text) > StorageLayout.MaxUserFileBytes)
        {
            throw new StorageException(StorageErrorCodes.WriteFailed, $"{name} would be more than the {StorageLayout.MaxUserFileBytes} bytes a file of a user may hold.");
        }

        int id = await PrepareAsync(cancellationToken).ConfigureAwait(false);
        await RequestAsync(StorageProtocol.WriteUserFile(id, user, name, text), id, StorageProtocol.Types.Done, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes one image version, whatever its state; nothing when it does not exist.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorCodes.Locked"/> while a download writes it.</exception>
    public ValueTask DeleteAsync(string image, string version, CancellationToken cancellationToken) => DeleteAsync(image, version, null, cancellationToken);

    /// <summary>Deletes one image version of the shared repository (<paramref name="owner"/> null) or of a user's personal one; nothing when it does not exist.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorCodes.Locked"/> while a download or an import writes it.</exception>
    public async ValueTask DeleteAsync(string image, string version, Guid? owner, CancellationToken cancellationToken)
    {
        StorageLayout.ImageDirectory(image, version, owner);
        int id = await PrepareAsync(cancellationToken).ConfigureAwait(false);
        await RequestAsync(StorageProtocol.Delete(id, image, version, owner), id, StorageProtocol.Types.Done, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The write layers of a layer set (<c>osx86/layers/&lt;set&gt;/</c>, work item 6a): one per disk,
    /// with what it occupies and its versioned metadata. A layer a running engine holds has no size
    /// here (<see cref="StoredLayer.InUse"/>): the engine reports it (<c>V86Engine.GetDiskStatisticsAsync</c>).
    /// </summary>
    public async ValueTask<IReadOnlyList<StoredLayer>> ListLayersAsync(string set, CancellationToken cancellationToken)
    {
        StorageLayout.LayerDirectory(set);
        int id = await PrepareAsync(cancellationToken).ConfigureAwait(false);
        StorageMessage answer = await RequestAsync(StorageProtocol.ListLayers(id, set), id, StorageProtocol.Types.Layers, null, cancellationToken).ConfigureAwait(false);
        return (answer.Layers ?? []).Select(ToStoredLayer).ToList();
    }

    /// <summary>Deletes the write layers of a layer set: the disks start again from the image. Nothing when there are none.</summary>
    /// <exception cref="StorageException"><see cref="StorageErrorCodes.Locked"/> while an engine runs on them.</exception>
    public async ValueTask DeleteLayersAsync(string set, CancellationToken cancellationToken)
    {
        StorageLayout.LayerDirectory(set);
        int id = await PrepareAsync(cancellationToken).ConfigureAwait(false);
        await RequestAsync(StorageProtocol.DeleteLayers(id, set), id, StorageProtocol.Types.Done, null, cancellationToken).ConfigureAwait(false);
    }

    private static StoredLayer ToStoredLayer(StoredLayerEntry entry)
    {
        StoredObjectMetadata? metadata = null;
        if (entry.Metadata is not null)
        {
            try
            {
                metadata = StoredObjectMetadata.Parse(entry.Metadata);
            }
            catch (StorageException)
            {
                // an unreadable sidecar: the engine refuses the layer; it is listed so that it can be deleted
            }
        }

        return new StoredLayer(entry.Disk, entry.Bytes, entry.InUse, metadata);
    }

    /// <summary>Reads the local copy of the manifest of a stored image version, validated (an unknown format is refused, decision 169).</summary>
    public ValueTask<ImageManifest> ReadManifestAsync(string image, string version, CancellationToken cancellationToken) => ReadManifestAsync(image, version, null, cancellationToken);

    /// <summary>Reads the local manifest of an image version of the shared repository (<paramref name="owner"/> null) or of a user's personal one, validated.</summary>
    public async ValueTask<ImageManifest> ReadManifestAsync(string image, string version, Guid? owner, CancellationToken cancellationToken)
    {
        StorageLayout.ImageDirectory(image, version, owner);
        int id = await PrepareAsync(cancellationToken).ConfigureAwait(false);
        StorageMessage answer = await RequestAsync(StorageProtocol.ReadManifest(id, image, version, owner), id, StorageProtocol.Types.Manifest, null, cancellationToken).ConfigureAwait(false);
        ImageManifest manifest = ImageManifest.Parse(answer.Text ?? string.Empty);
        if (manifest.Image != image || manifest.Version != version)
        {
            throw new StorageException(StorageErrorCodes.ManifestInvalid, $"The stored manifest of {image} {version} describes {manifest.Image} {manifest.Version}.");
        }

        return manifest;
    }

    /// <summary>
    /// Downloads an image: fetches the manifest and checks its hash, validates it, reads the
    /// resume state, then has the worker fetch, verify and write the missing chunks. Nothing is
    /// written before the manifest is accepted. Cancelling keeps the verified chunks for a later resume.
    /// </summary>
    /// <exception cref="StorageException">With the code that names what failed.</exception>
    /// <exception cref="OperationCanceledException">The caller cancelled.</exception>
    public async ValueTask<StoredImage> DownloadAsync(ImageSource source, IProgress<DownloadProgress>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        source.Validate();
        var current = new DownloadProgress(DownloadPhase.Idle, 0, 0, 0, 0, 0);
        void Report(DownloadProgress next)
        {
            current = next;
            progress?.Report(next);
        }

        try
        {
            int id = await PrepareAsync(cancellationToken).ConfigureAwait(false);
            Report(new DownloadProgress(DownloadPhase.FetchingManifest, 0, 0, 0, 0, 0));
            StorageMessage fetched = await RequestAsync(StorageProtocol.FetchManifest(id, source.ManifestUrl, source.ManifestSha256.ToLowerInvariant()), id, StorageProtocol.Types.Manifest, null, cancellationToken).ConfigureAwait(false);
            ImageManifest manifest = ImageManifest.Parse(System.Text.Encoding.UTF8.GetBytes(fetched.Text ?? string.Empty), source.ManifestSha256);

            Report(new DownloadProgress(DownloadPhase.Planning, 0, manifest.Size, 0, manifest.ChunkCount, 0));
            int stateId = NextId();
            StorageMessage stored = await RequestAsync(StorageProtocol.ReadState(stateId, manifest.Image, manifest.Version), stateId, StorageProtocol.Types.State, null, cancellationToken).ConfigureAwait(false);
            ResumePlan plan = ResumePlan.Create(manifest, stored.State);

            int downloadId = NextId();
            var command = new DownloadCommand
            {
                Id = downloadId,
                Image = manifest.Image,
                Version = manifest.Version,
                BaseUrl = source.BaseUrl,
                Manifest = manifest.Json,
                Metadata = StoredObjectMetadata.ForImage(manifest, _time.GetUtcNow()).ToJson(),
                Chunks = plan.ChunksToFetch,
                Reset = plan.Reset,
                Parallelism = source.Parallelism,
            };
            Report(new DownloadProgress(DownloadPhase.Downloading, plan.BytesVerified, manifest.Size, plan.ChunksVerified.Count, manifest.ChunkCount, 0));
            StorageMessage done = await RequestAsync(StorageProtocol.Download(command), downloadId, StorageProtocol.Types.Done, message => Report(ToProgress(DownloadPhase.Downloading, message)), cancellationToken, cancellable: true).ConfigureAwait(false);
            Report(new DownloadProgress(DownloadPhase.Completed, manifest.Size, manifest.Size, manifest.ChunkCount, manifest.ChunkCount, 0));
            return new StoredImage(manifest.Image, manifest.Version, manifest.Size, done.BytesOnDisk, true, StoredObjectMetadata.CurrentFormat, manifest.Engine);
        }
        catch (OperationCanceledException)
        {
            Report(current with { Phase = DownloadPhase.Cancelled, BytesPerSecond = 0 });
            throw;
        }
        catch (Exception exception) when (exception is StorageException or ObjectDisposedException)
        {
            Report(current with { Phase = DownloadPhase.Failed, BytesPerSecond = 0 });
            throw;
        }
    }

    /// <summary>The smallest data disk (1 MiB).</summary>
    public const long MinDataDiskBytes = 1024 * 1024;

    /// <summary>The largest data disk (64 GiB): what the worker accepts.</summary>
    public const long MaxDataDiskBytes = 64L * 1024 * 1024 * 1024;

    /// <summary>
    /// Gives the data disk of a VM (Kazo Droid work item 3): <c>osx86/layers/&lt;set&gt;/data.layer</c>,
    /// a whole writable disk next to the VM's write layers, deleted with them. A disk already there is
    /// returned as it is, with its data, whatever <paramref name="sizeBytes"/> says. Otherwise the
    /// quota is checked, then the worker creates it empty at its full size.
    /// </summary>
    /// <param name="set">The layer set of the VM (<c>VmRecord.EffectiveLayerSet</c>).</param>
    /// <param name="manifest">The image the VM starts from, recorded in the disk's metadata.</param>
    /// <param name="sizeBytes">The size of a new disk: <see cref="MinDataDiskBytes"/> to <see cref="MaxDataDiskBytes"/>, a multiple of 512.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <exception cref="ArgumentException">The layer set or the size is invalid.</exception>
    /// <exception cref="StorageException"><see cref="StorageErrorCodes.QuotaExceeded"/>, <see cref="StorageErrorCodes.Locked"/> while an engine runs on the set.</exception>
    public async ValueTask<DataDisk> CreateDataDiskAsync(string set, ImageManifest manifest, long sizeBytes, CancellationToken cancellationToken)
    {
        StorageLayout.LayerDirectory(set);
        ArgumentNullException.ThrowIfNull(manifest);
        if (sizeBytes < MinDataDiskBytes || sizeBytes > MaxDataDiskBytes || sizeBytes % 512 != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sizeBytes), sizeBytes, $"A data disk is {MinDataDiskBytes} to {MaxDataDiskBytes} bytes, a multiple of 512.");
        }

        StoredLayer? existing = (await ListLayersAsync(set, cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(layer => layer.Disk == StorageLayout.DataDiskName);
        if (existing is { Bytes: long bytes })
        {
            return new DataDisk(set, bytes, Created: false);
        }

        await EnsureRoomAsync(sizeBytes, $"The data disk of {set}", cancellationToken).ConfigureAwait(false);
        int id = await PrepareAsync(cancellationToken).ConfigureAwait(false);
        var command = new CreateDataDiskCommand
        {
            Id = id,
            Set = set,
            Size = sizeBytes,
            Metadata = StoredObjectMetadata.ForDataDisk(manifest, _time.GetUtcNow()).ToJson(),
        };
        StorageMessage answer = await RequestAsync(StorageProtocol.CreateDataDisk(command), id, StorageProtocol.Types.Disk, null, cancellationToken).ConfigureAwait(false);
        return new DataDisk(set, answer.Bytes, answer.Created);
    }

    /// <summary>The room kept free beyond the payload when an import checks the quota (the manifest, the metadata, the state files).</summary>
    public const long ImportHeadroomBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Imports an image pack the user brought (ADR 0003, a <c>.x86pack</c>): the worker reads the zip
    /// directory of the file and gives the manifest; it is validated here before anything is written
    /// (decision 169). An image already complete with the same manifest is kept as it is. Otherwise
    /// the quota is checked, then the worker copies each chunk, checks its SHA-256 against the
    /// manifest and writes it. A failure or a cancellation erases the version directory (no resume:
    /// the file is local).
    /// </summary>
    /// <param name="file">The browser file, in the form the channel carries (<see cref="IStorageWorkerChannel.PostWithFileAsync"/>).</param>
    /// <param name="owner">The user whose personal image it becomes (decision 128), or <see langword="null"/> for a shared image (124.4).</param>
    /// <param name="progress">Receives the progress: <see cref="DownloadPhase.Planning"/> while the manifest is read, <see cref="DownloadPhase.Downloading"/> while chunks are copied.</param>
    /// <param name="cancellationToken">Cancels the import; the partial copy is erased.</param>
    /// <exception cref="StorageException"><see cref="StorageErrorCodes.PackInvalid"/>, <see cref="StorageErrorCodes.ManifestInvalid"/>,
    /// <see cref="StorageErrorCodes.FormatUnsupported"/>, <see cref="StorageErrorCodes.ChunkIntegrity"/>, <see cref="StorageErrorCodes.QuotaExceeded"/>, ...</exception>
    /// <exception cref="OperationCanceledException">The caller cancelled.</exception>
    public async ValueTask<StoredImage> ImportAsync(object file, Guid? owner, IProgress<DownloadProgress>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(file);
        CheckOwner(owner);
        var current = new DownloadProgress(DownloadPhase.Idle, 0, 0, 0, 0, 0);
        void Report(DownloadProgress next)
        {
            current = next;
            progress?.Report(next);
        }

        try
        {
            int id = await PrepareAsync(cancellationToken).ConfigureAwait(false);
            Report(new DownloadProgress(DownloadPhase.Planning, 0, 0, 0, 0, 0));
            StorageMessage read = await RequestAsync(StorageProtocol.ReadPack(id), id, StorageProtocol.Types.Manifest, null, cancellationToken, file: file).ConfigureAwait(false);
            ImageManifest manifest = ImageManifest.Parse(read.Text ?? string.Empty);
            Report(new DownloadProgress(DownloadPhase.Planning, 0, manifest.Size, 0, manifest.ChunkCount, 0));

            int stateId = NextId();
            StorageMessage stored = await RequestAsync(StorageProtocol.ReadState(stateId, manifest.Image, manifest.Version, owner), stateId, StorageProtocol.Types.State, null, cancellationToken).ConfigureAwait(false);
            if (stored.State is { Complete: true } state && string.Equals(state.ManifestSha256, manifest.Sha256, StringComparison.Ordinal))
            {
                Report(new DownloadProgress(DownloadPhase.Completed, manifest.Size, manifest.Size, manifest.ChunkCount, manifest.ChunkCount, 0));
                return Imported(manifest, owner, manifest.Size);
            }

            await EnsureRoomAsync(manifest, cancellationToken).ConfigureAwait(false);
            int importId = NextId();
            var command = new ImportCommand
            {
                Id = importId,
                Image = manifest.Image,
                Version = manifest.Version,
                User = StorageProtocol.UserText(owner),
                Manifest = manifest.Json,
                Metadata = StoredObjectMetadata.ForImage(manifest, _time.GetUtcNow()).ToJson(),
            };
            Report(new DownloadProgress(DownloadPhase.Downloading, 0, manifest.Size, 0, manifest.ChunkCount, 0));
            StorageMessage done = await RequestAsync(StorageProtocol.Import(command), importId, StorageProtocol.Types.Done, message => Report(ToProgress(DownloadPhase.Downloading, message)), cancellationToken, cancellable: true, file: file).ConfigureAwait(false);
            Report(new DownloadProgress(DownloadPhase.Completed, manifest.Size, manifest.Size, manifest.ChunkCount, manifest.ChunkCount, 0));
            return Imported(manifest, owner, done.BytesOnDisk);
        }
        catch (OperationCanceledException)
        {
            Report(current with { Phase = DownloadPhase.Cancelled, BytesPerSecond = 0 });
            throw;
        }
        catch (Exception exception) when (exception is StorageException or ObjectDisposedException)
        {
            Report(current with { Phase = DownloadPhase.Failed, BytesPerSecond = 0 });
            throw;
        }
    }

    private static StoredImage Imported(ImageManifest manifest, Guid? owner, long bytesOnDisk) =>
        new(manifest.Image, manifest.Version, manifest.Size, bytesOnDisk, true, StoredObjectMetadata.CurrentFormat, manifest.Engine) { Owner = owner };

    /// <summary>ADR 0003 §2: the quota is checked before the copy starts, so a pack too large for the browser is refused at once instead of failing near the end.</summary>
    private ValueTask EnsureRoomAsync(ImageManifest manifest, CancellationToken cancellationToken) =>
        EnsureRoomAsync(manifest.Size, $"The image {manifest.Image} {manifest.Version}", cancellationToken);

    private async ValueTask EnsureRoomAsync(long size, string what, CancellationToken cancellationToken)
    {
        StorageEstimate estimate = await EstimateAsync(cancellationToken).ConfigureAwait(false);
        if (estimate.Quota <= 0)
        {
            return; // the browser does not say: the writes themselves report quota-exceeded
        }

        long free = Math.Max(0, estimate.Quota - estimate.Usage);
        long needed = size + ImportHeadroomBytes;
        if (free < needed)
        {
            throw new StorageException(StorageErrorCodes.QuotaExceeded, $"{what} needs {needed} bytes; the browser leaves {free} bytes to this site. Nothing was written.");
        }
    }

    private static void CheckOwner(Guid? owner)
    {
        if (owner == Guid.Empty)
        {
            throw new ArgumentException("A user has a stable identifier (decision 190 A); the empty GUID is none.", nameof(owner));
        }
    }

    /// <summary>Re-reads and hashes every chunk of a stored image against its local manifest.</summary>
    public ValueTask<VerificationResult> VerifyAsync(string image, string version, IProgress<DownloadProgress>? progress, CancellationToken cancellationToken) =>
        VerifyAsync(image, version, null, progress, cancellationToken);

    /// <summary>Re-reads and hashes every chunk of an image of the shared repository (<paramref name="owner"/> null) or of a user's personal one.</summary>
    public async ValueTask<VerificationResult> VerifyAsync(string image, string version, Guid? owner, IProgress<DownloadProgress>? progress, CancellationToken cancellationToken)
    {
        ImageManifest manifest = await ReadManifestAsync(image, version, owner, cancellationToken).ConfigureAwait(false);
        int id = NextId();
        var command = new VerifyCommand { Id = id, Image = image, Version = version, Manifest = manifest.Json, User = StorageProtocol.UserText(owner) };
        StorageMessage answer = await RequestAsync(StorageProtocol.Verify(command), id, StorageProtocol.Types.Verified, message => progress?.Report(ToProgress(DownloadPhase.Downloading, message)), cancellationToken, cancellable: true).ConfigureAwait(false);
        return new VerificationResult(answer.ChunksTotal, answer.Bad ?? []);
    }

    /// <summary>Ends the store: the worker is terminated and every pending request fails with <see cref="StorageErrorCodes.Disposed"/>.</summary>
    public async ValueTask DisposeAsync()
    {
        List<PendingRequest> pending;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            pending = _pending.Values.ToList();
            _pending.Clear();
        }

        var disposed = new StorageException(StorageErrorCodes.Disposed, "The image store was disposed.");
        foreach (PendingRequest request in pending)
        {
            request.Completion.TrySetException(disposed);
        }

        _ready.TrySetException(disposed);
        await _channel.DisposeAsync().ConfigureAwait(false);
    }

    private static StoredImage ToStoredImage(StoredImageEntry entry) =>
        new(entry.Image, entry.Version, entry.Size, entry.BytesOnDisk, entry.Complete, entry.Format, entry.Engine ?? new Dictionary<string, string>());

    private static DownloadProgress ToProgress(DownloadPhase phase, StorageMessage message) =>
        new(phase, message.BytesVerified, message.BytesTotal, message.ChunksVerified, message.ChunksTotal, message.BytesPerSecond);

    private int NextId()
    {
        lock (_lock)
        {
            return ++_nextId;
        }
    }

    /// <summary>Starts the worker once, waits for its <c>ready</c>, checks the OPFS, and gives the id of the next request.</summary>
    private async ValueTask<int> PrepareAsync(CancellationToken cancellationToken)
    {
        Task start;
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ThrowIfFaulted();
            start = _channelStart ??= _channel.StartAsync(OnWorkerMessageAsync, CancellationToken.None).AsTask();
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
                    _channelStart = null; // a failed start is forgotten: the next operation tries again
                }
            }

            throw;
        }
        StorageMessage ready = await _ready.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (!ready.Opfs)
        {
            throw new StorageException(StorageErrorCodes.OpfsUnavailable, "The origin private file system with sync access handles is not available in the storage worker.");
        }

        return NextId();
    }

    private void ThrowIfFaulted()
    {
        if (_faulted is not null)
        {
            throw new StorageException(_faulted.Code, $"The storage worker is down: {_faulted.Message}", _faulted);
        }
    }

    private async ValueTask<StorageMessage> RequestAsync(string json, int id, string expectedType, Action<StorageMessage>? onProgress, CancellationToken cancellationToken, bool cancellable = false, object? file = null)
    {
        var request = new PendingRequest(expectedType, onProgress);
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ThrowIfFaulted();
            _pending.Add(id, request);
        }

        // Posted without the token: once dispatched, JS runs the command whatever the token does, so the
        // cancellation is observed on the wait below and answered with a cancel command when it matters.
        try
        {
            if (file is null)
            {
                await _channel.PostAsync(json, CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                await _channel.PostWithFileAsync(json, file, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (ArgumentException)
        {
            Remove(id);
            throw; // a file the channel cannot carry: the caller's mistake, not the worker's
        }
        catch (StorageException)
        {
            Remove(id);
            throw;
        }
        catch (Exception exception)
        {
            Remove(id);
            if (_disposed)
            {
                throw new StorageException(StorageErrorCodes.Disposed, "The image store was disposed.", exception);
            }

            throw new StorageException(StorageErrorCodes.WorkerError, $"The storage worker could not be reached: {exception.Message}", exception);
        }

        try
        {
            return await request.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await CancelRequestAsync(id, request, cancellable).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>On cancellation: tells the worker to stop a cancellable request and waits a little for its acknowledgement, so the lock on the image is released before the caller goes on.</summary>
    private async ValueTask CancelRequestAsync(int id, PendingRequest request, bool cancellable)
    {
        if (cancellable && !request.Completion.Task.IsCompleted)
        {
            try
            {
                await _channel.PostAsync(StorageProtocol.Cancel(NextId(), id), CancellationToken.None).ConfigureAwait(false);
                await request.Completion.Task.WaitAsync(CancelAcknowledgeTimeout, _time).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The worker is gone or slow to acknowledge: the caller's cancellation wins either way.
            }
        }

        Remove(id);
    }

    private void Remove(int id)
    {
        lock (_lock)
        {
            _pending.Remove(id);
        }
    }

    private ValueTask OnWorkerMessageAsync(string json)
    {
        StorageMessage message;
        try
        {
            message = StorageProtocol.Parse(json);
        }
        catch (StorageException exception)
        {
            UnroutedErrorReported?.Invoke(this, exception);
            return ValueTask.CompletedTask;
        }

        if (message.Type == StorageProtocol.Types.Ready)
        {
            OpfsAvailable = message.Opfs;
            WebLocksAvailable = message.Locks;
            _ready.TrySetResult(message);
            return ValueTask.CompletedTask;
        }

        if (message.Id is not int id)
        {
            OnUnroutedMessage(message);
            return ValueTask.CompletedTask;
        }

        PendingRequest? request;
        lock (_lock)
        {
            _pending.TryGetValue(id, out request);
        }

        if (request is null)
        {
            return ValueTask.CompletedTask; // a late answer to a cancelled or unknown request
        }

        Route(id, request, message);
        return ValueTask.CompletedTask;
    }

    private void Route(int id, PendingRequest request, StorageMessage message)
    {
        if (message.Type == StorageProtocol.Types.Progress)
        {
            try
            {
                request.OnProgress?.Invoke(message);
            }
            catch (Exception exception)
            {
                UnroutedErrorReported?.Invoke(this, new StorageException(StorageErrorCodes.WorkerError, $"A progress callback threw: {exception.Message}", exception)); // the download goes on
            }

            return;
        }

        Remove(id);
        if (message.Type == StorageProtocol.Types.Error)
        {
            string code = string.IsNullOrEmpty(message.Code) ? StorageErrorCodes.WorkerError : message.Code;
            string text = message.Message ?? "the storage worker reported an error";
            if (code == StorageErrorCodes.Cancelled)
            {
                request.Completion.TrySetCanceled();
            }
            else
            {
                request.Completion.TrySetException(new StorageException(code, text));
            }

            return;
        }

        if (message.Type != request.ExpectedType)
        {
            request.Completion.TrySetException(new StorageException(StorageErrorCodes.Protocol, $"The storage worker answered '{message.Type}' where '{request.ExpectedType}' was expected."));
            return;
        }

        request.Completion.TrySetResult(message);
    }

    /// <summary>An error without a request id: the worker itself failed. Before <c>ready</c>, that is the start failing; after, every pending request fails.</summary>
    private void OnUnroutedMessage(StorageMessage message)
    {
        if (message.Type != StorageProtocol.Types.Error)
        {
            return;
        }

        var exception = new StorageException(string.IsNullOrEmpty(message.Code) ? StorageErrorCodes.WorkerError : message.Code, message.Message ?? "the storage worker failed");
        if (_ready.TrySetException(exception))
        {
            return;
        }

        List<PendingRequest> pending;
        lock (_lock)
        {
            _faulted ??= exception; // the worker is dead: later requests fail at once instead of hanging
            pending = _pending.Values.ToList();
            _pending.Clear();
        }

        foreach (PendingRequest request in pending)
        {
            request.Completion.TrySetException(exception);
        }

        UnroutedErrorReported?.Invoke(this, exception);
    }

    private sealed class PendingRequest(string expectedType, Action<StorageMessage>? onProgress)
    {
        public string ExpectedType { get; } = expectedType;

        public Action<StorageMessage>? OnProgress { get; } = onProgress;

        public TaskCompletionSource<StorageMessage> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
