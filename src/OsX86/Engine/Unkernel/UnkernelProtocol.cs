using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using OsX86.Engine.V86;

namespace OsX86.Engine.Unkernel;

/// <summary>The <c>start</c> command of the unkernel worker (<c>unkernel-worker.js</c>).</summary>
internal sealed class UnkernelStartCommand
{
    /// <summary>Always <c>start</c>.</summary>
    public string Type { get; } = "start";

    /// <summary>What to boot.</summary>
    public required UnkernelStartCommandOptions Options { get; init; }
}

/// <summary>The options of <see cref="UnkernelStartCommand"/>, as the worker reads them.</summary>
internal sealed class UnkernelStartCommandOptions
{
    /// <summary><c>default</c> or <c>android</c>: which vendored kernel the worker loads.</summary>
    public required string Variant { get; init; }

    /// <summary>The processors asked for.</summary>
    public int Cpus { get; init; }

    /// <summary>Guest memory in MiB.</summary>
    public int MemoryMiB { get; init; }

    /// <summary>The read-only distribution image.</summary>
    public required SourceCommand Distro { get; init; }

    /// <summary>Whether the guest gets virgl.</summary>
    public bool Gpu { get; init; }

    /// <summary>Added to the bundled kernel command line.</summary>
    public string? CmdlineAppend { get; init; }

    /// <summary>Whether the guest gets a network card whose connections leave through <c>net-*</c> messages (ADR 0004).</summary>
    public bool Network { get; init; }

    /// <summary>Builds the command options from the public options (already validated).</summary>
    public static UnkernelStartCommandOptions From(EngineStartOptions options)
    {
        UnkernelStartOptions unkernel = options.Unkernel
            ?? throw new ArgumentException("The options of an unkernel engine have no unkernel part.", nameof(options));
        return new UnkernelStartCommandOptions
        {
            Variant = unkernel.Variant == UnkernelKernelVariant.Android ? "android" : "default",
            Cpus = unkernel.Cpus,
            MemoryMiB = options.MemoryMiB,
            Distro = SourceCommand.From(unkernel.Distro)
                ?? throw new ArgumentException("The options of an unkernel engine have no distribution image.", nameof(options)),
            Gpu = unkernel.Gpu,
            CmdlineAppend = unkernel.KernelCommandLineAppend,
            Network = options.Network,
        };
    }
}

/// <summary>The <c>pty-open</c> command: a program on a new pty of the guest.</summary>
internal sealed class PtyOpenCommand
{
    public string Type { get; } = "pty-open";

    public required int Pty { get; init; }

    public string? Program { get; init; }

    public required string[] Args { get; init; }

    public required int Cols { get; init; }

    public required int Rows { get; init; }
}

/// <summary>The <c>pty-write</c> command: typed bytes.</summary>
internal sealed class PtyWriteCommand
{
    public string Type { get; } = "pty-write";

    public required int Pty { get; init; }

    /// <summary>The bytes, base64.</summary>
    public required string Data { get; init; }
}

/// <summary>The <c>pty-resize</c> command.</summary>
internal sealed class PtyResizeCommand
{
    public string Type { get; } = "pty-resize";

    public required int Pty { get; init; }

    public required int Cols { get; init; }

    public required int Rows { get; init; }
}

/// <summary><c>pty-kill</c> (SIGHUP to the program) and <c>pty-close</c> (hang up the session).</summary>
internal sealed class PtySimpleCommand
{
    public required string Type { get; init; }

    public required int Pty { get; init; }
}

/// <summary>Source-generated JSON for the unkernel commands (the library is trimmed in Kazo OS).</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(UnkernelStartCommand))]
[JsonSerializable(typeof(PtyOpenCommand))]
[JsonSerializable(typeof(PtyWriteCommand))]
[JsonSerializable(typeof(PtyResizeCommand))]
[JsonSerializable(typeof(PtySimpleCommand))]
internal sealed partial class UnkernelJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Serializes the commands only the unkernel worker knows. The rest of its protocol is the common
/// one (<see cref="WorkerProtocol"/>): <c>ready</c>, <c>state</c>, <c>error</c>, <c>console</c> on
/// <c>serial0</c> (the kernel console, <c>hvc0</c> in the guest), <c>stop</c>; and the messages
/// <c>pty-opened</c>, <c>pty-output</c>, <c>pty-exit</c>.
/// </summary>
internal static class UnkernelProtocol
{
    public static string Start(EngineStartOptions options) =>
        Serialize(new UnkernelStartCommand { Options = UnkernelStartCommandOptions.From(options) }, UnkernelJsonContext.Default.UnkernelStartCommand);

    public static string PtyOpen(int pty, EnginePtyOptions options) => Serialize(
        new PtyOpenCommand { Pty = pty, Program = options.Program, Args = [.. options.Arguments], Cols = options.Columns, Rows = options.Rows },
        UnkernelJsonContext.Default.PtyOpenCommand);

    public static string PtyWrite(int pty, ReadOnlySpan<byte> data) =>
        Serialize(new PtyWriteCommand { Pty = pty, Data = Convert.ToBase64String(data) }, UnkernelJsonContext.Default.PtyWriteCommand);

    public static string PtyResize(int pty, int columns, int rows) =>
        Serialize(new PtyResizeCommand { Pty = pty, Cols = columns, Rows = rows }, UnkernelJsonContext.Default.PtyResizeCommand);

    public static string PtyKill(int pty) => Serialize(new PtySimpleCommand { Type = "pty-kill", Pty = pty }, UnkernelJsonContext.Default.PtySimpleCommand);

    public static string PtyClose(int pty) => Serialize(new PtySimpleCommand { Type = "pty-close", Pty = pty }, UnkernelJsonContext.Default.PtySimpleCommand);

    private static string Serialize<T>(T value, JsonTypeInfo<T> typeInfo) => JsonSerializer.Serialize(value, typeInfo);
}
