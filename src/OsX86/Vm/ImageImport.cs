using OsX86.Interface;
using OsX86.Storage;

namespace OsX86.Vm;

/// <summary>
/// What <see cref="X86Service.ImportImageAsync"/> adds around <see cref="ImageStore.ImportAsync"/>
/// (ADR 0003): the scope turned into an owner, the progress of the store turned into the client's,
/// and the storage errors turned into the stable codes of <see cref="X86ErrorCodes"/>.
/// </summary>
internal static class ImageImport
{
    /// <summary>Imports <paramref name="file"/> for <paramref name="userId"/>: a personal image is the user's (decision 128), a shared one nobody's.</summary>
    /// <exception cref="X86Exception">With the code that names what failed.</exception>
    public static async ValueTask<ImageSummary> ImportAsync(ImageStore? store, Guid userId, object file, ImageScope scope, IProgress<ImportProgress>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(file);
        Guid? owner = scope switch
        {
            ImageScope.Personal => userId,
            ImageScope.Shared => null,
            _ => throw new ArgumentOutOfRangeException(nameof(scope), scope, "Not an image scope."),
        };
        if (store is null)
        {
            throw new X86Exception(X86ErrorCodes.StorageFailed, "This host has no image repository (no origin private file system): nothing can be imported here.");
        }

        try
        {
            StoredImage image = await store.ImportAsync(file, owner, progress is null ? null : new ProgressRelay(progress), cancellationToken).ConfigureAwait(false);
            return ToSummary(image);
        }
        catch (StorageException exception)
        {
            throw ToX86(exception);
        }
    }

    /// <summary>The complete, supported images <paramref name="userId"/> can boot: personal ones first, then shared ones (ADR 0003, decision 128).</summary>
    /// <exception cref="X86Exception"><see cref="X86ErrorCodes.StorageFailed"/> without a repository, or the code of the storage error.</exception>
    public static async ValueTask<IReadOnlyList<ImageSummary>> ListAsync(ImageStore? store, Guid userId, CancellationToken cancellationToken)
    {
        if (store is null)
        {
            throw new X86Exception(X86ErrorCodes.StorageFailed, "This host has no image repository (no origin private file system): no image can be listed here.");
        }

        try
        {
            IReadOnlyList<StoredImage> personal = await store.ListAsync(userId, cancellationToken).ConfigureAwait(false);
            IReadOnlyList<StoredImage> shared = await store.ListAsync(null, cancellationToken).ConfigureAwait(false);
            return Bootable(personal).Concat(Bootable(shared)).Select(ToSummary).ToList();
        }
        catch (StorageException exception)
        {
            throw ToX86(exception);
        }
    }

    /// <summary>The images that can boot, in a stable order: complete, of the current format, of a known engine.</summary>
    private static IEnumerable<StoredImage> Bootable(IEnumerable<StoredImage> images) =>
        images
            .Where(image => image.Complete && image.IsSupported && EngineOf(image.Engine).Length > 0)
            .OrderBy(image => image.Image, StringComparer.Ordinal)
            .ThenBy(image => image.Version, StringComparer.Ordinal);

    /// <summary>An image of the store as a client sees it.</summary>
    public static ImageSummary ToSummary(StoredImage image) =>
        new(image.Image, image.Version, EngineOf(image.Engine), image.Size, image.Owner is null ? ImageScope.Shared : ImageScope.Personal);

    /// <summary>The engine an image names (ADR 0001); an image of an unknown engine is never stored, so the fallback only covers a damaged listing.</summary>
    private static string EngineOf(IReadOnlyDictionary<string, string> engine) =>
        engine.ContainsKey(ImageManifest.V86EngineName) ? ImageManifest.V86EngineName
        : engine.ContainsKey(ImageManifest.UnkernelEngineName) ? ImageManifest.UnkernelEngineName
        : string.Empty;

    /// <summary>The storage error as the client's error: the pack, the integrity, the room, or the store itself.</summary>
    internal static X86Exception ToX86(StorageException exception)
    {
        string code = exception.Code switch
        {
            StorageErrorCodes.PackInvalid or StorageErrorCodes.ManifestInvalid or StorageErrorCodes.ManifestIntegrity => X86ErrorCodes.ImageInvalid,
            StorageErrorCodes.FormatUnsupported => X86ErrorCodes.UnsupportedFormat,
            StorageErrorCodes.ChunkIntegrity => X86ErrorCodes.ImageIntegrity,
            StorageErrorCodes.QuotaExceeded => X86ErrorCodes.StorageFull,
            _ => X86ErrorCodes.StorageFailed,
        };
        return new X86Exception(code, $"The image could not be imported ({exception.Code}): {exception.Message}", exception);
    }

    /// <summary>Relays the store's progress synchronously (no synchronization context): reading, copying, done.</summary>
    private sealed class ProgressRelay(IProgress<ImportProgress> target) : IProgress<DownloadProgress>
    {
        public void Report(DownloadProgress value)
        {
            ImportPhase? phase = value.Phase switch
            {
                DownloadPhase.Planning => ImportPhase.ReadingManifest,
                DownloadPhase.Downloading => ImportPhase.Copying,
                DownloadPhase.Completed => ImportPhase.Completed,
                _ => null, // idle, failed, cancelled: the exception says it
            };
            if (phase is ImportPhase reported)
            {
                target.Report(new ImportProgress(reported, value.BytesVerified, value.BytesTotal));
            }
        }
    }
}
