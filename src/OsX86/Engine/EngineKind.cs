namespace OsX86.Engine;

/// <summary>
/// The emulator behind a VM (ADR 0001): v86, a 32-bit PC (the images of milestone 0), or unkernel,
/// a Linux kernel compiled to WebAssembly that runs aarch64 programs (Alpine, Debian, Android).
/// An image manifest names its engine (<c>engine</c>: <c>{"v86": "0.5.473"}</c> or
/// <c>{"unkernel": "0.3.0"}</c>); an image whose engine is missing or unknown is refused (decision 169).
/// </summary>
public enum EngineKind
{
    /// <summary>v86 (BSD-2-Clause), the engine of the x86 images: Linux i386, Wine, FreeDOS.</summary>
    V86 = 0,

    /// <summary>unkernel (SDK MIT, kernel GPL-2.0-only): Linux 7.x in WebAssembly, aarch64 programs through a JIT.</summary>
    Unkernel = 1,
}

/// <summary>The names an image manifest and the worker protocol give the engines.</summary>
public static class EngineNames
{
    /// <summary>The name of <see cref="EngineKind.V86"/>.</summary>
    public const string V86 = "v86";

    /// <summary>The name of <see cref="EngineKind.Unkernel"/>.</summary>
    public const string Unkernel = "unkernel";

    /// <summary>Every engine this version knows, in the order of <see cref="EngineKind"/>.</summary>
    public static IReadOnlyList<string> All { get; } = [V86, Unkernel];

    /// <summary>The name of <paramref name="kind"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Not an engine of this version.</exception>
    public static string Of(EngineKind kind) => kind switch
    {
        EngineKind.V86 => V86,
        EngineKind.Unkernel => Unkernel,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown engine."),
    };

    /// <summary>Reads an engine name (ordinal: the manifest and the protocol write it in lowercase).</summary>
    public static bool TryParse(string? name, out EngineKind kind)
    {
        switch (name)
        {
            case V86:
                kind = EngineKind.V86;
                return true;
            case Unkernel:
                kind = EngineKind.Unkernel;
                return true;
            default:
                kind = default;
                return false;
        }
    }
}
