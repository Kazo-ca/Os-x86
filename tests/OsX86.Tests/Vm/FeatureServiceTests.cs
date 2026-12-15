using Kazo.Os.App.Abstractions;
using Kazo.Os.App.Abstractions.Policy;
using Kazo.Os.AppSdk;
using Kazo.Os.AppSdk.Features;
using Kazo.Os.Simulation.Abstractions.Gateways;
using OsX86.Feature;
using OsX86.Interface;
using OsX86.Vm;
using static OsX86.Tests.Vm.VmTestRig;

namespace OsX86.Tests.Vm;

/// <summary>
/// The <see cref="Ix86"/> Kazo hands to apps (ADR 0262): one instance per page, every operation
/// bound to the calling app's user (190 A) and checked against its permissions (ADR 0246, 176 A).
/// </summary>
[Trait("Category", "unit")]
public sealed class FeatureServiceTests
{
    private static readonly CancellationToken None = CancellationToken.None;

    [Fact]
    public async Task A_caller_with_vm_use_sees_and_drives_only_its_users_vms()
    {
        await using var rig = new VmTestRig();
        rig.Engines.Configure = engine => ScriptConsole(engine);
        VmInstance mine = await rig.CreateAsync("mine");
        VmInstance theirs = await rig.CreateAsync("theirs", user: OtherUser);
        var context = new TestServiceContext { Caller = Caller(User, X86Permissions.VmUse) };
        var service = new X86FeatureService(context, () => rig.Manager);

        Assert.Equal(["mine"], (await service.GetVmsAsync(None)).Select(vm => vm.Name));
        await service.StartVmAsync(mine.Id, None);
        Assert.Equal(X86ErrorCodes.VmNotFound, (await Assert.ThrowsAsync<X86Exception>(async () => await service.StartVmAsync(theirs.Id, None))).Code);
        await using (IVmConsole console = await service.OpenConsoleAsync(mine.Id, new VmConsoleOptions(), None))
        {
            Assert.Equal(mine.Id, console.VmId);
        }

        await service.StopVmAsync(mine.Id, force: true, None);

        // The same instance serves another app of another user (one instance per page).
        context.Caller = Caller(OtherUser, X86Permissions.VmUse);
        Assert.Equal(["theirs"], (await service.GetVmsAsync(None)).Select(vm => vm.Name));
    }

    [Fact]
    public async Task Each_vm_operation_requires_vm_use()
    {
        await using var rig = new VmTestRig();
        VmInstance mine = await rig.CreateAsync("mine");
        var service = new X86FeatureService(new TestServiceContext { Caller = Caller(User, X86Permissions.ProgramsLaunch) }, () => rig.Manager);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await service.GetVmsAsync(None));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await service.StartVmAsync(mine.Id, None));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await service.StopVmAsync(mine.Id, force: false, None));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await service.OpenConsoleAsync(mine.Id, new VmConsoleOptions(), None));
        Assert.Throws<UnauthorizedAccessException>(() => service.VmStateChanged += (_, _) => { });
        Assert.Equal(VmState.Stopped, mine.State);
    }

    [Fact]
    public async Task Running_a_program_requires_programs_launch()
    {
        await using var rig = new VmTestRig();
        var service = new X86FeatureService(new TestServiceContext { Caller = Caller(User, X86Permissions.VmUse) }, () => rig.Manager);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await service.RunProgramAsync(new ProgramRunOptions { FileName = "hello.exe", Content = new byte[] { (byte)'M', (byte)'Z' } }, None));
    }

    [Fact]
    public async Task Version_and_detection_need_no_permission()
    {
        await using var rig = new VmTestRig();
        var service = new X86FeatureService(new TestServiceContext { Caller = Caller(User) }, () => rig.Manager);

        Assert.Equal(X86Service.FeatureVersion, service.Version);
        ProgramDetection detection = await service.DetectProgramAsync(new byte[] { (byte)'M', (byte)'Z' }, "hello.exe", None);
        Assert.NotNull(detection);
    }

    [Fact]
    public async Task Without_a_caller_or_with_an_unreadable_user_the_service_refuses()
    {
        await using var rig = new VmTestRig();
        var context = new TestServiceContext();
        var service = new X86FeatureService(context, () => rig.Manager);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await service.GetVmsAsync(None));

        context.Caller = new KazoFeatureCaller("com.example.client", 7, "user-1") { Permissions = new GrantedPermissions(X86Permissions.VmUse) };
        Assert.Equal(X86ErrorCodes.InvalidUser, (await Assert.ThrowsAsync<X86Exception>(async () => await service.GetVmsAsync(None))).Code);
    }

    [Fact]
    public async Task A_subscriber_hears_only_its_users_state_changes_until_it_unsubscribes()
    {
        await using var rig = new VmTestRig();
        rig.Engines.Configure = engine => ScriptConsole(engine);
        VmInstance mine = await rig.CreateAsync("mine");
        VmInstance theirs = await rig.CreateAsync("theirs", user: OtherUser);
        var context = new TestServiceContext { Caller = Caller(User, X86Permissions.VmUse) };
        var service = new X86FeatureService(context, () => rig.Manager);
        var seen = new List<(object? Sender, VmStateChangedEventArgs Args)>();
        EventHandler<VmStateChangedEventArgs> handler = (sender, e) => seen.Add((sender, e));

        service.VmStateChanged += handler;
        context.Caller = Caller(OtherUser, X86Permissions.VmUse); // another app now calls the same instance
        await theirs.HoldAsync(None);
        await mine.HoldAsync(None);
        await WaitUntilAsync(() => seen.Any(e => e.Args.Current == VmState.Running), "my VM running");

        Assert.All(seen, e => Assert.Equal(mine.Id, e.Args.VmId));
        Assert.All(seen, e => Assert.Same(service, e.Sender));

        context.Caller = Caller(User, X86Permissions.VmUse);
        service.VmStateChanged -= handler;
        int heard = seen.Count;
        await mine.StopAsync(force: true, None);
        Assert.Equal(heard, seen.Count);
    }

    [Fact]
    public async Task An_app_with_vm_use_imports_a_personal_image_for_its_user()
    {
        await using var rig = new VmTestRig();
        var worker = new OsX86.Tests.Storage.SimulatedStorageWorkerChannel { PackManifest = OsX86.Tests.Storage.TestManifests.Valid(), Quota = 1L << 40 };
        await using var store = new OsX86.Storage.ImageStore(worker);
        var service = new X86FeatureService(new TestServiceContext { Caller = Caller(User, X86Permissions.VmUse) }, () => rig.Manager, () => store);
        var reports = new List<ImportProgress>();

        ImageSummary image = await service.ImportImageAsync(new object(), ImageScope.Personal, new SyncProgress<ImportProgress>(reports.Add), None);

        Assert.Equal(new ImageSummary("alpine-test", "1.0.0", "v86", OsX86.Tests.Storage.TestManifests.Size, ImageScope.Personal), image);
        Assert.Equal(User.ToString("N"), worker.LastImport!.Value.GetProperty("user").GetString());
        Assert.Equal(ImportPhase.ReadingManifest, reports[0].Phase);
        Assert.Contains(reports, report => report.Phase == ImportPhase.Copying);
        Assert.Equal(ImportPhase.Completed, reports[^1].Phase);
    }

    [Fact]
    public async Task Importing_needs_vm_use_and_a_shared_image_needs_an_administrator()
    {
        await using var rig = new VmTestRig();
        var worker = new OsX86.Tests.Storage.SimulatedStorageWorkerChannel { PackManifest = OsX86.Tests.Storage.TestManifests.Valid(), Quota = 1L << 40 };
        await using var store = new OsX86.Storage.ImageStore(worker);
        var without = new X86FeatureService(new TestServiceContext { Caller = Caller(User, X86Permissions.ProgramsLaunch) }, () => rig.Manager, () => store);
        var with = new X86FeatureService(new TestServiceContext { Caller = Caller(User, X86Permissions.VmUse) }, () => rig.Manager, () => store);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await without.ImportImageAsync(new object(), ImageScope.Personal, null, None));
        Assert.Equal(X86ErrorCodes.AdministratorRequired, (await Assert.ThrowsAsync<X86Exception>(async () => await with.ImportImageAsync(new object(), ImageScope.Shared, null, None))).Code);
        Assert.Empty(worker.Posted);
    }

    [Theory]
    [InlineData("pack-invalid", X86ErrorCodes.ImageInvalid)]
    [InlineData("chunk-integrity", X86ErrorCodes.ImageIntegrity)]
    [InlineData("quota-exceeded", X86ErrorCodes.StorageFull)]
    [InlineData("io", X86ErrorCodes.StorageFailed)]
    public async Task A_refused_import_answers_an_x86_error_code(string storageCode, string expected)
    {
        await using var rig = new VmTestRig();
        var worker = new OsX86.Tests.Storage.SimulatedStorageWorkerChannel { PackManifest = OsX86.Tests.Storage.TestManifests.Valid(), Quota = 1L << 40 };
        if (storageCode == "pack-invalid")
        {
            worker.PackManifest = null;
        }
        else
        {
            worker.ImportError = (storageCode, "refused");
        }

        await using var store = new OsX86.Storage.ImageStore(worker);
        var service = new X86FeatureService(new TestServiceContext { Caller = Caller(User, X86Permissions.VmUse) }, () => rig.Manager, () => store);

        X86Exception refused = await Assert.ThrowsAsync<X86Exception>(async () => await service.ImportImageAsync(new object(), ImageScope.Personal, null, None));

        Assert.Equal(expected, refused.Code);
    }

    [Fact]
    public async Task Without_an_image_repository_an_import_fails_cleanly()
    {
        await using var rig = new VmTestRig();
        var service = new X86FeatureService(new TestServiceContext { Caller = Caller(User, X86Permissions.VmUse) }, () => rig.Manager);

        Assert.Equal(X86ErrorCodes.StorageFailed, (await Assert.ThrowsAsync<X86Exception>(async () => await service.ImportImageAsync(new object(), ImageScope.Personal, null, None))).Code);
    }

    [Fact]
    public async Task Listing_images_gives_the_callers_personal_images_then_the_shared_ones_that_can_boot()
    {
        await using var rig = new VmTestRig();
        var worker = new OsX86.Tests.Storage.SimulatedStorageWorkerChannel();
        var v86 = new Dictionary<string, string> { ["v86"] = "0.5.0" };
        var unkernel = new Dictionary<string, string> { ["unkernel"] = "0.9.0" };
        worker.Images.Add(new { image = "freedos", version = "1.3.0", size = 300, bytesOnDisk = 300, complete = true, format = 1, engine = v86 });
        worker.Images.Add(new { image = "alpine", version = "3.21.0", size = 200, bytesOnDisk = 200, complete = true, format = 1, engine = v86 });
        worker.Images.Add(new { image = "half", version = "1.0.0", size = 100, bytesOnDisk = 10, complete = false, format = 1, engine = v86 });
        worker.Images.Add(new { image = "old", version = "1.0.0", size = 100, bytesOnDisk = 100, complete = true, format = 0, engine = v86 });
        worker.UserImages[User.ToString("N")] = [new { image = "android", version = "17.0.0", size = 900, bytesOnDisk = 900, complete = true, format = 1, engine = unkernel }];
        worker.UserImages[Guid.NewGuid().ToString("N")] = [new { image = "theirs", version = "1.0.0", size = 1, bytesOnDisk = 1, complete = true, format = 1, engine = v86 }];
        await using var store = new OsX86.Storage.ImageStore(worker);
        var service = new X86FeatureService(new TestServiceContext { Caller = Caller(User, X86Permissions.VmUse) }, () => rig.Manager, () => store);

        IReadOnlyList<ImageSummary> images = await service.GetImagesAsync(None);

        Assert.Equal(
            [
                new ImageSummary("android", "17.0.0", "unkernel", 900, ImageScope.Personal),
                new ImageSummary("alpine", "3.21.0", "v86", 200, ImageScope.Shared),
                new ImageSummary("freedos", "1.3.0", "v86", 300, ImageScope.Shared),
            ],
            images);
    }

    [Fact]
    public async Task Listing_images_needs_vm_use_and_a_repository()
    {
        await using var rig = new VmTestRig();
        var worker = new OsX86.Tests.Storage.SimulatedStorageWorkerChannel();
        await using var store = new OsX86.Storage.ImageStore(worker);
        var without = new X86FeatureService(new TestServiceContext { Caller = Caller(User, X86Permissions.ProgramsLaunch) }, () => rig.Manager, () => store);
        var noStore = new X86FeatureService(new TestServiceContext { Caller = Caller(User, X86Permissions.VmUse) }, () => rig.Manager);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await without.GetImagesAsync(None));
        Assert.Equal(X86ErrorCodes.StorageFailed, (await Assert.ThrowsAsync<X86Exception>(async () => await noStore.GetImagesAsync(None))).Code);
        Assert.Empty(worker.Posted);
    }

    /// <summary>An <see cref="IProgress{T}"/> that reports on the caller's thread (Progress&lt;T&gt; posts later).</summary>
    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    [Fact]
    public async Task The_feature_service_asks_for_vm_use_to_open_a_screen()
    {
        await using var rig = new VmTestRig();
        VmInstance mine = await rig.CreateAsync("mine");
        var denied = new X86FeatureService(new TestServiceContext { Caller = Caller(User, X86Permissions.ProgramsLaunch) }, () => rig.Manager);
        var allowed = new X86FeatureService(new TestServiceContext { Caller = Caller(User, X86Permissions.VmUse) }, () => rig.Manager);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await denied.OpenScreenAsync(mine.Id, new ScreenOptions(), None));
        Assert.Equal(VmState.Stopped, mine.State);
        await using IVmScreen screen = await allowed.OpenScreenAsync(mine.Id, new ScreenOptions(), None);
        Assert.Equal(mine.Id, screen.VmId);
    }

    private static KazoFeatureCaller Caller(Guid user, params string[] permissions) =>
        new("com.example.client", 7, user.ToString("N")) { Permissions = new GrantedPermissions(permissions) };

    /// <summary>The caller's permissions as Kazo would decide them: granted when listed.</summary>
    private sealed class GrantedPermissions(params string[] granted) : ICapabilityChecker
    {
        public CapabilityPolicyEvaluation Evaluate(string capability, AppAuthority requiredAuthority = AppAuthority.User, CapabilityResourceCandidate? resourceCandidate = null) =>
            granted.Contains(capability, StringComparer.Ordinal)
                ? CapabilityPolicyEvaluation.Permit(new CapabilityGrant(CapabilityGrantId.FromGuid(Guid.NewGuid()), "com.example.client", "user-1", capability, 1, CapabilityGrantSource.UserApproval))
                : CapabilityPolicyEvaluation.DenyMissing(1);

        public void Require(string capability, AppAuthority requiredAuthority = AppAuthority.User, CapabilityResourceCandidate? resourceCandidate = null)
        {
            if (!Evaluate(capability, requiredAuthority, resourceCandidate).Granted)
            {
                throw new UnauthorizedAccessException(capability);
            }
        }
    }

    /// <summary>What Kazo gives a feature's service; the caller changes with the app that calls.</summary>
    private sealed class TestServiceContext : IFeatureServiceContext
    {
        public IAppExecutionContext Feature { get; } = new TestAppContext();

        public KazoFeatureCaller? Caller { get; set; }

        public CancellationToken Stopping => CancellationToken.None;

        public IDisposable EnterFeature() => new NoScope();

        private sealed class NoScope : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }
}
