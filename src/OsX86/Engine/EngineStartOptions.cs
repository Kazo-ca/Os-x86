using OsX86.Engine.Unkernel;

namespace OsX86.Engine;

/// <summary>
/// What an engine boots, all of it read from the origin private file system (OPFS, the only
/// storage fast enough for a VM, trial E2): a Linux kernel and its initramfs (<see cref="EngineBootKind.Linux"/>)
/// or a disk the BIOS boots (<see cref="EngineBootKind.Dos"/>), the IDE disks of the guest with the
/// layer that keeps their writes, and the machine around them. <c>ImageBoot.CreateStartOptions</c>
/// builds them from the <c>boot</c> section of an image manifest; the whole-file paths
/// <see cref="KernelPath"/> and <see cref="InitrdPath"/> of work item 2 remain.
/// </summary>
public sealed record EngineStartOptions
{
    /// <summary>The smallest memory v86 boots a Linux kernel with.</summary>
    public const int MinimumMemoryMiB = 16;

    /// <summary>The largest memory the engine accepts (plan: a VM stays well under the browser's budget).</summary>
    public const int MaximumMemoryMiB = 4096;

    /// <summary>The default size of the cache of decompressed frames shared by the disks.</summary>
    public const int DefaultFrameCacheMiB = 32;

    /// <summary>The smallest frame cache.</summary>
    public const int MinimumFrameCacheMiB = 2;

    /// <summary>The largest frame cache.</summary>
    public const int MaximumFrameCacheMiB = 512;

    /// <summary>The default kernel command line: serial console, v86's stable TSC, no mitigations in an emulator.</summary>
    public const string DefaultKernelCommandLine = "console=ttyS0 tsc=reliable mitigations=off";

    /// <summary>
    /// The engine these options are for (ADR 0001 §2). The memory, <see cref="VirtioConsole"/> and
    /// <see cref="Network"/> are common; the boot files, the disks, the VGA, the frame cache and the
    /// keyboard are v86's; <see cref="Unkernel"/> is unkernel's.
    /// </summary>
    public EngineKind Engine { get; init; } = EngineKind.V86;

    /// <summary>The part of an unkernel start (required with <see cref="EngineKind.Unkernel"/>, refused with v86).</summary>
    public UnkernelStartOptions? Unkernel { get; init; }

    /// <summary>What boots (v86).</summary>
    public EngineBootKind Kind { get; init; } = EngineBootKind.Linux;

    /// <summary>OPFS path of a kernel (bzImage) read whole; or give <see cref="Kernel"/>.</summary>
    public string? KernelPath { get; init; }

    /// <summary>OPFS path of an initramfs read whole; or give <see cref="Initrd"/>.</summary>
    public string? InitrdPath { get; init; }

    /// <summary>The kernel as a source (a range of an image payload, compressed or not).</summary>
    public EngineFileSource? Kernel { get; init; }

    /// <summary>The initramfs as a source.</summary>
    public EngineFileSource? Initrd { get; init; }

    /// <summary>The disks of the guest by name (<c>hda</c>, <c>hdb</c>).</summary>
    public IReadOnlyDictionary<string, EngineDiskOptions> Disks { get; init; } = new Dictionary<string, EngineDiskOptions>();

    /// <summary>The kernel command line (Linux only).</summary>
    public string KernelCommandLine { get; init; } = DefaultKernelCommandLine;

    /// <summary>Guest memory in MiB (<see cref="MinimumMemoryMiB"/> to <see cref="MaximumMemoryMiB"/>).</summary>
    public int MemoryMiB { get; init; } = 128;

    /// <summary>VGA memory in MiB (1 to 64).</summary>
    public int VgaMemoryMiB { get; init; } = 2;

    /// <summary>The bound of the cache of decompressed disk frames, in MiB.</summary>
    public int FrameCacheMiB { get; init; } = DefaultFrameCacheMiB;

    /// <summary>Whether the guest gets the virtio-console device (four ports, <c>hvc0</c> to <c>hvc3</c> under Linux).</summary>
    public bool VirtioConsole { get; init; } = true;

    /// <summary>
    /// Whether scancodes may be sent to the guest's PS/2 keyboard (<see cref="ITextModeEngine.SendScancodesAsync"/>):
    /// the DOS way of work item 11 only (215 A); the other guests are reached through their consoles.
    /// </summary>
    public bool Keyboard { get; init; }

    /// <summary>
    /// Whether the guest gets a network card (virtio-net) whose frames go to the host through
    /// <see cref="INetworkEngine"/> (work item 12, decision 161 A): never a relay URL, so v86 has no
    /// network adapter of its own and the guest cannot reach anything but the private switch (E6).
    /// For an engine that leaves at the level of connections (unkernel, ADR 0004 of Os-x86), it says
    /// that the guest gets the network of <see cref="IConnectionNetworkEngine"/>: its connections go
    /// to the relay through the user's rules, never to a Wisp server.
    /// </summary>
    public bool Network { get; init; }

    /// <summary>The kernel to boot: <see cref="Kernel"/>, or the whole file of <see cref="KernelPath"/>.</summary>
    public EngineFileSource? EffectiveKernel => Kernel ?? (KernelPath is null ? null : EngineFileSource.WholeFile(KernelPath));

    /// <summary>The initramfs to boot: <see cref="Initrd"/>, or the whole file of <see cref="InitrdPath"/>.</summary>
    public EngineFileSource? EffectiveInitrd => Initrd ?? (InitrdPath is null ? null : EngineFileSource.WholeFile(InitrdPath));

    /// <summary>
    /// What a run with these options takes from the memory budget (decision 165 A), in MiB: the guest
    /// memory for v86, plus the overhead of the kernel and its processors for unkernel (ADR 0001 §4).
    /// </summary>
    public int BudgetMiB => Engine == EngineKind.Unkernel && Unkernel is { } unkernel ? unkernel.BudgetMiB(MemoryMiB) : MemoryMiB;

    /// <summary>Checks the options; throws <see cref="ArgumentException"/> naming the first invalid one.</summary>
    public void Validate()
    {
        if (!Enum.IsDefined(Engine))
        {
            throw new ArgumentOutOfRangeException(nameof(Engine), Engine, "Unknown engine.");
        }

        if (Engine == EngineKind.Unkernel)
        {
            ValidateUnkernel();
            return;
        }

        if (Unkernel is not null)
        {
            throw new ArgumentException("The unkernel options are for an unkernel start only.", nameof(Unkernel));
        }

        ValidateBootFiles();
        ValidateDisks();
        if (MemoryMiB is < MinimumMemoryMiB or > MaximumMemoryMiB)
        {
            throw new ArgumentOutOfRangeException(nameof(MemoryMiB), MemoryMiB, $"The memory must be between {MinimumMemoryMiB} and {MaximumMemoryMiB} MiB.");
        }

        if (VgaMemoryMiB is < 1 or > 64)
        {
            throw new ArgumentOutOfRangeException(nameof(VgaMemoryMiB), VgaMemoryMiB, "The VGA memory must be between 1 and 64 MiB.");
        }

        if (FrameCacheMiB is < MinimumFrameCacheMiB or > MaximumFrameCacheMiB)
        {
            throw new ArgumentOutOfRangeException(nameof(FrameCacheMiB), FrameCacheMiB, $"The frame cache must be between {MinimumFrameCacheMiB} and {MaximumFrameCacheMiB} MiB.");
        }

        if (string.IsNullOrWhiteSpace(KernelCommandLine) || KernelCommandLine.Contains('\n', StringComparison.Ordinal))
        {
            throw new ArgumentException("The kernel command line must be a single non-empty line.", nameof(KernelCommandLine));
        }
    }

    private void ValidateUnkernel()
    {
        (Unkernel ?? throw new ArgumentException("An unkernel start needs its unkernel options.", nameof(Unkernel))).Validate();
        if (MemoryMiB is < UnkernelStartOptions.MinimumMemoryMiB or > MaximumMemoryMiB)
        {
            throw new ArgumentOutOfRangeException(nameof(MemoryMiB), MemoryMiB, $"The memory of an unkernel VM must be between {UnkernelStartOptions.MinimumMemoryMiB} and {MaximumMemoryMiB} MiB.");
        }

        // v86's boot files, disks and keyboard mean nothing to unkernel: refused rather than ignored.
        if (KernelPath is not null || InitrdPath is not null || Kernel is not null || Initrd is not null || Kind != EngineBootKind.Linux)
        {
            throw new ArgumentException("An unkernel start boots its bundled kernel: no kernel, initramfs or DOS boot.", nameof(Kernel));
        }

        if (Disks is null || Disks.Count != 0)
        {
            throw new ArgumentException("An unkernel start has no v86 disk: the distribution image is in the unkernel options.", nameof(Disks));
        }

        if (Keyboard)
        {
            throw new ArgumentException("An unkernel guest is reached through its terminals, not through scancodes.", nameof(Keyboard));
        }

        if (Network)
        {
            throw new ArgumentException("The network of an unkernel guest comes with work item 4 (ADR 0004).", nameof(Network));
        }
    }

    private void ValidateBootFiles()
    {
        if (!Enum.IsDefined(Kind))
        {
            throw new ArgumentOutOfRangeException(nameof(Kind), Kind, "Unknown boot kind.");
        }

        if (KernelPath is not null && Kernel is not null)
        {
            throw new ArgumentException("Give the kernel as a path or as a source, not both.", nameof(Kernel));
        }

        if (InitrdPath is not null && Initrd is not null)
        {
            throw new ArgumentException("Give the initramfs as a path or as a source, not both.", nameof(Initrd));
        }

        if (Kind == EngineBootKind.Linux)
        {
            (EffectiveKernel ?? throw new ArgumentException("A Linux boot needs a kernel.", nameof(Kernel))).Validate(Kernel is null ? nameof(KernelPath) : nameof(Kernel));
            (EffectiveInitrd ?? throw new ArgumentException("A Linux boot needs an initramfs.", nameof(Initrd))).Validate(Initrd is null ? nameof(InitrdPath) : nameof(Initrd));
        }
        else if (EffectiveKernel is not null || EffectiveInitrd is not null)
        {
            throw new ArgumentException("A DOS boot starts from its disk: no kernel nor initramfs.", nameof(Kernel));
        }
    }

    private void ValidateDisks()
    {
        if (Disks is null)
        {
            throw new ArgumentNullException(nameof(Disks));
        }

        foreach ((string name, EngineDiskOptions disk) in Disks)
        {
            if (!EngineDiskOptions.Names.Contains(name))
            {
                throw new ArgumentException($"The engine has no disk '{name}' ({string.Join(", ", EngineDiskOptions.Names)}).", nameof(Disks));
            }

            if (disk?.Source is null || disk.Layer is null)
            {
                throw new ArgumentException($"The disk {name} needs a source and a layer.", nameof(Disks));
            }

            disk.Source.Validate(nameof(Disks));
        }

        if (Kind == EngineBootKind.Dos && !Disks.ContainsKey("hda"))
        {
            throw new ArgumentException("A DOS boot needs the disk hda.", nameof(Disks));
        }
    }
}
