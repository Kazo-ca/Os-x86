namespace OsX86.Engine.Unkernel;

/// <summary>The kernel an unkernel VM boots (ADR 0001 §8: both are vendored in the Feature).</summary>
public enum UnkernelKernelVariant
{
    /// <summary>The kernel of the distributions (Alpine, Debian): <c>unkernel/default.wasm</c>.</summary>
    Default = 0,

    /// <summary>The kernel with binder, BPF and a touch screen, for the Android image: <c>unkernel/android.wasm</c>.</summary>
    Android = 1,
}

/// <summary>
/// The part of <see cref="EngineStartOptions"/> that only unkernel reads (ADR 0001 §2): which
/// kernel, how many processors, the read-only distribution image, the guest GPU and what is added
/// to the kernel command line. The memory, the consoles and the network stay in the common part.
/// No data disk yet: the writes of the guest live in its memory until work item 3 gives each VM its
/// data disk in the OPFS.
/// </summary>
public sealed record UnkernelStartOptions
{
    /// <summary>The most processors a VM gets on a computer (ADR 0001 §6, as unkernel's page).</summary>
    public const int MaxCpus = 4;

    /// <summary>The most processors a VM gets on a phone (ADR 0001 §6).</summary>
    public const int MaxPhoneCpus = 2;

    /// <summary>The smallest memory the bundled kernel and its base system boot with, in MiB.</summary>
    public const int MinimumMemoryMiB = 64;

    /// <summary>
    /// What the tab spends besides the guest memory, whatever the processors (MiB): the compiled
    /// kernel module (13 MiB of wasm), the SDK and the code the JIT compiles. An estimate, measured
    /// with the trial of work item 2 (docs/fr/moteur.md, « Mesures »).
    /// </summary>
    public const int HostOverheadMiB = 64;

    /// <summary>What each processor adds besides the guest memory (MiB): its worker, its wasm instance, its stacks.</summary>
    public const int HostOverheadPerCpuMiB = 16;

    /// <summary>The kernel to boot.</summary>
    public UnkernelKernelVariant Variant { get; init; } = UnkernelKernelVariant.Default;

    /// <summary>
    /// The processors (1 to <see cref="MaxCpus"/>). One by default (ADR 0001 §6); more only where the
    /// page is cross-origin isolated: elsewhere the worker boots one and says why
    /// (<see cref="EngineErrorCodes.CpusLimited"/>, not fatal).
    /// </summary>
    public int Cpus { get; init; } = 1;

    /// <summary>
    /// The distribution image (an erofs or ext4 file system labelled <c>kwroot</c>, aarch64), read only:
    /// a whole OPFS file or an uncompressed range of an image payload. Required.
    /// </summary>
    public EngineFileSource? Distro { get; init; }

    /// <summary>Whether the guest gets a GPU (virgl over WebGL2): the session of the screen comes with work item 5.</summary>
    public bool Gpu { get; init; }

    /// <summary>Added to the bundled kernel command line (one line), or <see langword="null"/>.</summary>
    public string? KernelCommandLineAppend { get; init; }

    /// <summary>
    /// What a VM of <paramref name="memoryMiB"/> takes from the memory budget (ADR 0001 §4, decision
    /// 165 A): the guest memory plus <see cref="HostOverheadMiB"/> and <see cref="HostOverheadPerCpuMiB"/>
    /// per processor, so that a start that does not fit is refused instead of bringing the tab down.
    /// </summary>
    public int BudgetMiB(int memoryMiB) => memoryMiB + HostOverheadMiB + (HostOverheadPerCpuMiB * Math.Clamp(Cpus, 1, MaxCpus));

    /// <summary>Checks the options; throws <see cref="ArgumentException"/> naming the first invalid one.</summary>
    public void Validate()
    {
        if (!Enum.IsDefined(Variant))
        {
            throw new ArgumentOutOfRangeException(nameof(Variant), Variant, "Unknown kernel variant.");
        }

        if (Cpus is < 1 or > MaxCpus)
        {
            throw new ArgumentOutOfRangeException(nameof(Cpus), Cpus, $"An unkernel VM has 1 to {MaxCpus} processors.");
        }

        EngineFileSource distro = Distro ?? throw new ArgumentException("An unkernel start needs a distribution image.", nameof(Distro));
        distro.Validate(nameof(Distro));
        if (distro.IsCompressed || distro.IsInMemory)
        {
            throw new ArgumentException("The distribution image is read in place: an uncompressed file or range of the OPFS.", nameof(Distro));
        }

        if (KernelCommandLineAppend is not null && (string.IsNullOrWhiteSpace(KernelCommandLineAppend) || KernelCommandLineAppend.Contains('\n', StringComparison.Ordinal)))
        {
            throw new ArgumentException("What is added to the kernel command line must be a single non-empty line.", nameof(KernelCommandLineAppend));
        }
    }
}
