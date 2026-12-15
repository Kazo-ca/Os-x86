using System.Text;
using System.Text.Json;
using OsX86.Engine;
using OsX86.Engine.Unkernel;
using OsX86.Storage;
using OsX86.Tests.Storage;

namespace OsX86.Tests.Engine;

/// <summary>
/// Work item 2 of Kazo Droid (ADR 0001, ADR 0005): the unkernel options, the engine against a
/// simulated worker (start command, terminal sessions, no pause), the manifests that name their
/// engine and the boot of an unkernel image.
/// </summary>
[Trait("Category", "unit")]
public sealed class UnkernelEngineTests
{
    private const string Payload = "osx86/images/alpine-aarch64/1.0.0/image.bin";
    private static readonly CancellationToken None = CancellationToken.None;
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(10);

    private static readonly EngineStartOptions Options = new()
    {
        Engine = EngineKind.Unkernel,
        MemoryMiB = 512,
        Unkernel = new UnkernelStartOptions { Distro = EngineFileSource.Range(Payload, 0, 4046848), Cpus = 2 },
    };

    [Fact]
    public void Unkernel_options_validate_their_part_and_refuse_what_only_v86_reads()
    {
        Options.Validate();
        Assert.Throws<ArgumentException>(() => (Options with { Unkernel = null }).Validate());
        Assert.Throws<ArgumentException>(() => (Options with { Unkernel = Options.Unkernel! with { Distro = null } }).Validate());
        Assert.ThrowsAny<ArgumentException>(() => (Options with { Unkernel = Options.Unkernel! with { Cpus = 5 } }).Validate());
        Assert.ThrowsAny<ArgumentException>(() => (Options with { Unkernel = Options.Unkernel! with { Distro = EngineFileSource.Seekable(Payload, 0, 10, 20, 1048576) } }).Validate());
        (Options with { Network = true }).Validate(); // the guest's connections leave through net-* messages (ADR 0004)
        Assert.ThrowsAny<ArgumentException>(() => (Options with { KernelPath = "a/b" }).Validate());
        Assert.ThrowsAny<ArgumentException>(() => (Options with { MemoryMiB = 32 }).Validate());
        Assert.ThrowsAny<ArgumentException>(() => new EngineStartOptions { KernelPath = "a/b", InitrdPath = "a/c", Unkernel = Options.Unkernel }.Validate());
    }

    [Fact]
    public void The_budget_of_an_unkernel_vm_adds_its_kernel_and_processors_to_the_guest_memory()
    {
        Assert.Equal(512 + UnkernelStartOptions.HostOverheadMiB + (2 * UnkernelStartOptions.HostOverheadPerCpuMiB), Options.BudgetMiB);
        Assert.Equal(256, new EngineStartOptions { KernelPath = "a/b", InitrdPath = "a/c", MemoryMiB = 256 }.BudgetMiB);
    }

    [Fact]
    public async Task Start_posts_the_unkernel_command_and_runs()
    {
        var worker = new SimulatedWorkerChannel();
        await using var engine = new UnkernelEngine(worker);
        await engine.StartAsync(Options, None);

        Assert.Equal(EngineState.Running, engine.State);
        using JsonDocument start = JsonDocument.Parse(worker.Posted[0]);
        JsonElement options = start.RootElement.GetProperty("options");
        Assert.Equal("default", options.GetProperty("variant").GetString());
        Assert.Equal(2, options.GetProperty("cpus").GetInt32());
        Assert.Equal(512, options.GetProperty("memoryMiB").GetInt32());
        Assert.Equal(Payload, options.GetProperty("distro").GetProperty("path").GetString());
        Assert.Equal(4046848, options.GetProperty("distro").GetProperty("size").GetInt64());
    }

    [Fact]
    public async Task Start_with_network_asks_the_worker_for_a_card()
    {
        var worker = new SimulatedWorkerChannel();
        await using var engine = new UnkernelEngine(worker);
        await engine.StartAsync(Options with { Network = true }, None);

        using JsonDocument start = JsonDocument.Parse(worker.Posted[0]);
        Assert.True(start.RootElement.GetProperty("options").GetProperty("network").GetBoolean());
        Assert.IsAssignableFrom<IConnectionNetworkEngine>(engine);
    }

    [Fact]
    public async Task Network_messages_pass_through_untouched_in_both_directions()
    {
        var worker = new SimulatedWorkerChannel();
        await using var engine = new UnkernelEngine(worker);
        IConnectionNetworkEngine network = engine;
        var received = new List<string>();
        network.NetworkMessageReceived += (_, e) => received.Add(e.Json);
        var errors = new List<EngineErrorEventArgs>();
        engine.ErrorReported += (_, e) => errors.Add(e);

        await Assert.ThrowsAsync<EngineStateException>(async () => await network.PostNetworkMessageAsync("{\"type\":\"net-open\",\"id\":1}", None));
        await engine.StartAsync(Options with { Network = true }, None);

        const string connect = "{\"type\":\"net-connect\",\"id\":1,\"host\":\"example.org\",\"port\":80}";
        await worker.SendRawAsync(connect);
        await worker.SendRawAsync("{\"type\":\"net-data\",\"id\":1,\"data\":\"R0VU\"}");
        Assert.Equal([connect, "{\"type\":\"net-data\",\"id\":1,\"data\":\"R0VU\"}"], received);

        const string open = "{\"type\":\"net-open\",\"id\":1}";
        await network.PostNetworkMessageAsync(open, None);
        Assert.Equal(open, worker.Posted[^1]);
        Assert.Empty(errors);

        await engine.StopAsync(None);
        await Assert.ThrowsAsync<EngineStateException>(async () => await network.PostNetworkMessageAsync(open, None));
    }

    [Fact]
    public async Task An_unkernel_engine_refuses_v86_options_and_cannot_pause()
    {
        var worker = new SimulatedWorkerChannel();
        await using var engine = new UnkernelEngine(worker);
        await Assert.ThrowsAsync<ArgumentException>(async () => await engine.StartAsync(new EngineStartOptions { KernelPath = "a/b", InitrdPath = "a/c" }, None));
        await engine.StartAsync(Options, None);

        Assert.False(engine.SupportsPause);
        EngineException error = await Assert.ThrowsAsync<EngineException>(async () => await engine.PauseAsync(None));
        Assert.Equal(EngineErrorCodes.PauseUnsupported, error.Code);
        Assert.Equal(EngineState.Running, engine.State);
        Assert.DoesNotContain("pause", worker.PostedTypes);
    }

    [Fact]
    public async Task A_terminal_session_reads_writes_resizes_and_ends_with_its_exit_code()
    {
        var worker = new SimulatedWorkerChannel();
        await using var engine = new UnkernelEngine(worker);
        await engine.StartAsync(Options, None);

        await using IEnginePty pty = await engine.OpenPtyAsync(new EnginePtyOptions { Columns = 100, Rows = 30 }, None);
        Assert.Equal(1, engine.OpenPtyCount);
        await pty.WriteAsync("uname\n"u8.ToArray(), None);
        await pty.ResizeAsync(120, 40, None);
        await pty.KillAsync(None);

        Assert.Equal(129, await pty.Exited.WaitAsync(Soon));
        var output = new StringBuilder();
        await foreach (ReadOnlyMemory<byte> chunk in pty.ReadOutputAsync(None))
        {
            output.Append(Encoding.UTF8.GetString(chunk.Span));
        }

        Assert.Equal("~ $ uname\n", output.ToString());
        Assert.Equal(0, engine.OpenPtyCount);
        Assert.Contains("pty-resize", worker.PostedTypes);
        using JsonDocument open = JsonDocument.Parse(worker.Posted.Single(json => json.Contains("pty-open", StringComparison.Ordinal)));
        Assert.Equal(100, open.RootElement.GetProperty("cols").GetInt32());
        await Assert.ThrowsAsync<EngineStateException>(async () => await pty.WriteAsync(new byte[] { 1 }, None));
    }

    [Fact]
    public async Task A_session_the_guest_refuses_fails_with_pty_failed()
    {
        var worker = new SimulatedWorkerChannel { PtyOpenFails = true };
        await using var engine = new UnkernelEngine(worker);
        await engine.StartAsync(Options, None);

        EngineException error = await Assert.ThrowsAsync<EngineException>(async () => await engine.OpenPtyAsync(new EnginePtyOptions(), None));
        Assert.Equal(EngineErrorCodes.PtyFailed, error.Code);
        Assert.Equal(0, engine.OpenPtyCount);
    }

    [Fact]
    public async Task Sessions_need_a_running_engine_and_end_when_it_stops()
    {
        var worker = new SimulatedWorkerChannel();
        await using var engine = new UnkernelEngine(worker);
        await Assert.ThrowsAsync<EngineStateException>(async () => await engine.OpenPtyAsync(new EnginePtyOptions(), None));
        await engine.StartAsync(Options, None);
        IEnginePty pty = await engine.OpenPtyAsync(new EnginePtyOptions { Program = "/bin/sh", Arguments = ["-l"] }, None);

        await engine.StopAsync(None);

        Assert.Equal(-1, await pty.Exited.WaitAsync(Soon));
        Assert.Equal(0, engine.OpenPtyCount);
        await pty.DisposeAsync();
    }

    [Fact]
    public async Task Pty_options_refuse_absurd_sizes_and_empty_programs()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new EnginePtyOptions { Columns = 0 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new EnginePtyOptions { Rows = EnginePtyOptions.MaxSize + 1 }.Validate());
        Assert.Throws<ArgumentException>(() => new EnginePtyOptions { Program = " " }.Validate());
        var worker = new SimulatedWorkerChannel();
        await using var engine = new UnkernelEngine(worker);
        await engine.StartAsync(Options, None);
        await using IEnginePty pty = await engine.OpenPtyAsync(new EnginePtyOptions(), None);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () => await pty.ResizeAsync(0, 10, None));
    }

    [Fact]
    public async Task Output_for_an_unknown_session_is_ignored_and_bad_base64_is_reported()
    {
        var worker = new SimulatedWorkerChannel();
        await using var engine = new UnkernelEngine(worker);
        var errors = new List<string>();
        engine.ErrorReported += (_, e) => errors.Add(e.Code);
        await engine.StartAsync(Options, None);
        await using IEnginePty pty = await engine.OpenPtyAsync(new EnginePtyOptions(), None);

        await worker.SendAsync(new { type = "pty-output", pty = 99, data = "AA==" });
        Assert.Empty(errors);
        await worker.SendAsync(new { type = "pty-output", pty = 1, data = "%%" });
        Assert.Equal([EngineErrorCodes.Protocol], errors);
    }

    // ---- manifests and boot (ADR 0005) ----

    private static Dictionary<string, object?> AlpineManifest(object? engine = null, object? boot = null)
    {
        Dictionary<string, object?> manifest = TestManifests.ValidObject();
        manifest["image"] = "alpine-aarch64";
        manifest["engine"] = engine ?? new Dictionary<string, object?> { ["unkernel"] = UnkernelEngine.UnkernelVersion };
        manifest["files"] = new Dictionary<string, object?>
        {
            ["rootfs"] = new Dictionary<string, object?> { ["offset"] = 0, ["size"] = 4046848 },
        };
        manifest["boot"] = boot ?? new Dictionary<string, object?>
        {
            ["kind"] = "unkernel",
            ["disks"] = new Dictionary<string, object?> { ["distro"] = "rootfs" },
            ["memoryMiB"] = 256,
        };
        return manifest;
    }

    private static ImageManifest Parse(Dictionary<string, object?> manifest) => ImageManifest.Parse(TestManifests.Json(manifest));

    [Fact]
    public void A_manifest_names_exactly_one_known_engine()
    {
        ImageManifest unkernel = Parse(AlpineManifest());
        Assert.Equal(EngineKind.Unkernel, unkernel.EngineKind);
        Assert.Equal(UnkernelEngine.UnkernelVersion, unkernel.EngineVersion);
        Assert.Throws<InvalidOperationException>(() => unkernel.V86Version);

        ImageManifest extra = Parse(AlpineManifest(new Dictionary<string, object?> { ["unkernel"] = "0.3.1", ["kernel"] = "7.3.8" }));
        Assert.Equal(EngineKind.Unkernel, extra.EngineKind);

        StorageException none = Assert.Throws<StorageException>(() => Parse(AlpineManifest(new Dictionary<string, object?> { ["qemu"] = "9" })));
        Assert.Equal(StorageErrorCodes.ManifestInvalid, none.Code);
        StorageException both = Assert.Throws<StorageException>(() => Parse(AlpineManifest(new Dictionary<string, object?> { ["v86"] = "0.5.473", ["unkernel"] = "0.3.0" })));
        Assert.Contains("more than one", both.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unkernel_image_boots_its_distro_with_the_default_kernel()
    {
        EngineStartOptions options = ImageBoot.CreateStartOptions(Parse(AlpineManifest()), new ImageBootOptions { UnkernelCpus = 2 });

        Assert.Equal(EngineKind.Unkernel, options.Engine);
        Assert.Equal(256, options.MemoryMiB);
        Assert.Equal(UnkernelKernelVariant.Default, options.Unkernel!.Variant);
        Assert.Equal(2, options.Unkernel.Cpus);
        Assert.Equal(EngineFileSource.Range(Payload, 0, 4046848), options.Unkernel.Distro);
        Assert.Empty(options.Disks);
    }

    [Theory]
    [InlineData("android", true)]
    [InlineData("riscv", false)]
    public void The_boot_section_chooses_the_kernel(string variant, bool known)
    {
        var boot = new Dictionary<string, object?>
        {
            ["kind"] = "unkernel",
            ["variant"] = variant,
            ["disks"] = new Dictionary<string, object?> { ["distro"] = "rootfs" },
        };
        ImageManifest manifest = Parse(AlpineManifest(boot: boot));
        if (known)
        {
            Assert.Equal(UnkernelKernelVariant.Android, ImageBoot.CreateStartOptions(manifest).Unkernel!.Variant);
        }
        else
        {
            Assert.Equal(EngineErrorCodes.BootUnsupported, Assert.Throws<EngineException>(() => ImageBoot.CreateStartOptions(manifest)).Code);
        }
    }

    [Fact]
    public void An_unkernel_image_is_refused_for_another_major_version_a_v86_boot_or_a_persistent_layer()
    {
        EngineException version = Assert.Throws<EngineException>(() => ImageBoot.CreateStartOptions(Parse(AlpineManifest(new Dictionary<string, object?> { ["unkernel"] = "0.4.0" }))));
        Assert.Equal(EngineErrorCodes.EngineVersionMismatch, version.Code);
        Assert.Contains("unkernel 0.4.0", version.Message, StringComparison.Ordinal);

        var linuxBoot = new Dictionary<string, object?> { ["kind"] = "linux", ["disks"] = new Dictionary<string, object?> { ["distro"] = "rootfs" } };
        Assert.Equal(EngineErrorCodes.BootUnsupported, Assert.Throws<EngineException>(() => ImageBoot.CreateStartOptions(Parse(AlpineManifest(boot: linuxBoot)))).Code);

        var noDistro = new Dictionary<string, object?> { ["kind"] = "unkernel", ["disks"] = new Dictionary<string, object?> { ["hda"] = "rootfs" } };
        Assert.Equal(EngineErrorCodes.BootUnsupported, Assert.Throws<EngineException>(() => ImageBoot.CreateStartOptions(Parse(AlpineManifest(boot: noDistro)))).Code);

        EngineException persistent = Assert.Throws<EngineException>(() => ImageBoot.CreateStartOptions(Parse(AlpineManifest()), new ImageBootOptions { LayerMode = EngineWriteLayerMode.Persistent, LayerSet = "vm-1" }));
        Assert.Equal(EngineErrorCodes.BootUnsupported, persistent.Code);
    }
}
