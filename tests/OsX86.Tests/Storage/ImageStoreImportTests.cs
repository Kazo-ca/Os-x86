using System.Text.Json;
using OsX86.Engine;
using OsX86.Storage;

namespace OsX86.Tests.Storage;

/// <summary>
/// <see cref="ImageStore.ImportAsync"/> against a simulated worker (ADR 0003): the manifest read
/// from the pack is validated before anything is written, the quota is checked before the copy,
/// an image already complete is not copied again, a personal image goes under its owner.
/// </summary>
[Trait("Category", "unit")]
public sealed class ImageStoreImportTests
{
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly string Manifest = TestManifests.Valid();
    private static readonly Guid Owner = Guid.Parse("0123456789abcdef0123456789abcdef");
    private static readonly object File = new();

    private sealed class Progress : IProgress<DownloadProgress>
    {
        public List<DownloadProgress> Reports { get; } = [];

        public void Report(DownloadProgress value) => Reports.Add(value);
    }

    private static SimulatedStorageWorkerChannel Worker() => new() { PackManifest = Manifest, Quota = 10L * 1024 * 1024 * 1024 };

    [Fact]
    public async Task A_shared_import_reads_the_pack_checks_the_quota_and_copies()
    {
        SimulatedStorageWorkerChannel worker = Worker();
        await using var store = new ImageStore(worker);
        var progress = new Progress();

        StoredImage image = await store.ImportAsync(File, owner: null, progress, None);

        Assert.Equal(["read-pack", "read-state", "estimate", "import"], worker.PostedTypes);
        Assert.Equal([File, File], worker.Files); // the File goes with read-pack and import only
        Assert.Equal(DownloadPhase.Planning, progress.Reports[0].Phase);
        Assert.Contains(progress.Reports, report => report.Phase == DownloadPhase.Downloading && report.BytesPerSecond == 2_000_000);
        Assert.Equal(DownloadPhase.Completed, progress.Reports[^1].Phase);
        Assert.Equal(1.0, progress.Reports[^1].Fraction);
        Assert.Equal("alpine-test", image.Image);
        Assert.True(image.Complete);
        Assert.Null(image.Owner);
        Assert.Equal(TestManifests.Size + 700, image.BytesOnDisk);
        Assert.Equal("osx86/images/alpine-test/1.0.0/image.bin", image.PayloadPath);

        JsonElement command = worker.LastImport!.Value;
        Assert.Equal(Manifest, command.GetProperty("manifest").GetString());
        Assert.False(command.TryGetProperty("user", out _));
        StoredObjectMetadata metadata = StoredObjectMetadata.Parse(command.GetProperty("metadata").GetString()!);
        Assert.Equal(StoredObjectKind.Image, metadata.Kind);
        Assert.False(metadata.Complete);
    }

    [Fact]
    public async Task A_personal_import_goes_under_its_owner()
    {
        SimulatedStorageWorkerChannel worker = Worker();
        await using var store = new ImageStore(worker);

        StoredImage image = await store.ImportAsync(File, Owner, null, None);

        Assert.Equal(Owner, image.Owner);
        Assert.Equal($"osx86/users/{Owner:N}/images/alpine-test/1.0.0/image.bin", image.PayloadPath);
        Assert.Equal(Owner.ToString("N"), worker.LastImport!.Value.GetProperty("user").GetString());
        JsonElement readState = JsonDocument.Parse(worker.Posted[1]).RootElement;
        Assert.Equal(Owner.ToString("N"), readState.GetProperty("user").GetString());
    }

    [Fact]
    public async Task An_image_already_complete_is_not_copied_again()
    {
        SimulatedStorageWorkerChannel worker = Worker();
        worker.States["alpine-test/1.0.0"] = new DownloadStateSnapshot(SimulatedStorageWorkerChannel.Sha256Of(Manifest), [0, 1, 2, 3], true);
        await using var store = new ImageStore(worker);

        StoredImage image = await store.ImportAsync(File, null, null, None);

        Assert.Equal(["read-pack", "read-state"], worker.PostedTypes);
        Assert.True(image.Complete);
    }

    [Fact]
    public async Task A_pack_larger_than_the_free_quota_is_refused_before_anything_is_written()
    {
        SimulatedStorageWorkerChannel worker = Worker();
        worker.Quota = TestManifests.Size; // usage 5000: not enough room for the payload and the headroom
        await using var store = new ImageStore(worker);
        var progress = new Progress();

        StorageException refused = await Assert.ThrowsAsync<StorageException>(async () => await store.ImportAsync(File, null, progress, None));

        Assert.Equal(StorageErrorCodes.QuotaExceeded, refused.Code);
        Assert.DoesNotContain("import", worker.PostedTypes);
        Assert.Equal(DownloadPhase.Failed, progress.Reports[^1].Phase);
    }

    [Fact]
    public async Task A_quota_the_browser_does_not_give_lets_the_import_run()
    {
        SimulatedStorageWorkerChannel worker = Worker();
        worker.Quota = 0;
        await using var store = new ImageStore(worker);

        await store.ImportAsync(File, null, null, None);

        Assert.Contains("import", worker.PostedTypes);
    }

    [Fact]
    public async Task A_pack_with_an_invalid_manifest_is_refused_before_anything_is_written()
    {
        SimulatedStorageWorkerChannel worker = Worker();
        worker.PackManifest = TestManifests.With("engine", new Dictionary<string, object?> { ["v86"] = "1", ["unkernel"] = "1" });
        await using var store = new ImageStore(worker);

        StorageException refused = await Assert.ThrowsAsync<StorageException>(async () => await store.ImportAsync(File, null, null, None));

        Assert.Equal(StorageErrorCodes.ManifestInvalid, refused.Code);
        Assert.Equal(["read-pack"], worker.PostedTypes);
    }

    [Theory]
    [InlineData(StorageErrorCodes.PackInvalid, true)]
    [InlineData(StorageErrorCodes.ChunkIntegrity, false)]
    public async Task A_worker_refusal_reaches_the_caller_with_its_code(string code, bool atReadPack)
    {
        SimulatedStorageWorkerChannel worker = Worker();
        if (atReadPack)
        {
            worker.PackManifest = null;
        }
        else
        {
            worker.ImportError = (code, "chunk-00002.bin hashes to something else: the file is altered or damaged");
        }

        await using var store = new ImageStore(worker);
        var progress = new Progress();

        StorageException refused = await Assert.ThrowsAsync<StorageException>(async () => await store.ImportAsync(File, null, progress, None));

        Assert.Equal(code, refused.Code);
        Assert.Equal(DownloadPhase.Failed, progress.Reports[^1].Phase);
    }

    [Fact]
    public async Task An_empty_owner_and_a_missing_file_are_refused()
    {
        await using var store = new ImageStore(Worker());

        await Assert.ThrowsAsync<ArgumentException>(async () => await store.ImportAsync(File, Guid.Empty, null, None));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await store.ImportAsync(null!, null, null, None));
    }

    [Fact]
    public async Task A_cancelled_import_reports_cancelled()
    {
        SimulatedStorageWorkerChannel worker = Worker();
        worker.HangDownloads = true;
        await using var store = new ImageStore(worker);
        var progress = new Progress();
        using var cancellation = new CancellationTokenSource();

        ValueTask<StoredImage> import = store.ImportAsync(File, null, progress, cancellation.Token);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await import);
        Assert.Equal(DownloadPhase.Cancelled, progress.Reports[^1].Phase);
    }

    [Fact]
    public async Task A_data_disk_is_created_once_after_the_quota_check()
    {
        SimulatedStorageWorkerChannel worker = Worker();
        await using var store = new ImageStore(worker);
        ImageManifest manifest = ImageManifest.Parse(Manifest);

        DataDisk disk = await store.CreateDataDiskAsync("vm-1", manifest, 8L * 1024 * 1024 * 1024, None);
        DataDisk again = await store.CreateDataDiskAsync("vm-1", manifest, 16L * 1024 * 1024 * 1024, None);

        Assert.Equal(["list-layers", "estimate", "create-data-disk", "list-layers"], worker.PostedTypes);
        Assert.True(disk.Created);
        Assert.Equal("osx86/layers/vm-1/data.layer", disk.Path);
        Assert.Equal(new DataDisk("vm-1", 8L * 1024 * 1024 * 1024, Created: false), again);
        JsonElement command = JsonDocument.Parse(worker.Posted[2]).RootElement;
        Assert.Equal(StoredObjectKind.Disk, StoredObjectMetadata.Parse(command.GetProperty("metadata").GetString()!).Kind);
    }

    [Fact]
    public async Task A_data_disk_too_large_for_the_quota_or_out_of_bounds_is_refused()
    {
        SimulatedStorageWorkerChannel worker = Worker();
        worker.Quota = 1024L * 1024 * 1024;
        await using var store = new ImageStore(worker);
        ImageManifest manifest = ImageManifest.Parse(Manifest);

        Assert.Equal(StorageErrorCodes.QuotaExceeded, (await Assert.ThrowsAsync<StorageException>(async () => await store.CreateDataDiskAsync("vm-1", manifest, 2L * 1024 * 1024 * 1024, None))).Code);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await store.CreateDataDiskAsync("vm-1", manifest, ImageStore.MaxDataDiskBytes + 512, None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await store.CreateDataDiskAsync("vm-1", manifest, ImageStore.MinDataDiskBytes + 1, None));
        await Assert.ThrowsAsync<ArgumentException>(async () => await store.CreateDataDiskAsync("../x", manifest, ImageStore.MinDataDiskBytes, None));
        Assert.DoesNotContain("create-data-disk", worker.PostedTypes);
    }

    [Fact]
    public void An_unkernel_manifest_is_accepted_and_does_not_start_on_v86()
    {
        ImageManifest manifest = ImageManifest.Parse(TestManifests.With("engine", new Dictionary<string, object?> { ["unkernel"] = "0.1.0" }));

        Assert.Equal(ImageManifest.UnkernelEngineName, manifest.EngineName);
        Assert.Throws<InvalidOperationException>(() => manifest.V86Version);
        Assert.Equal(EngineErrorCodes.BootUnsupported, Assert.Throws<EngineException>(() => ImageBoot.CreateStartOptions(manifest)).Code);
    }

    [Fact]
    public void A_personal_image_lives_under_its_users_directory()
    {
        Assert.Equal($"osx86/users/{Owner:N}/images", StorageLayout.UserImagesDirectory(Owner));
        Assert.Equal($"osx86/users/{Owner:N}/images/alpine-test/1.0.0", StorageLayout.ImageDirectory("alpine-test", "1.0.0", Owner));
        Assert.Equal("osx86/images/alpine-test/1.0.0", StorageLayout.ImageDirectory("alpine-test", "1.0.0", null));
    }
}
