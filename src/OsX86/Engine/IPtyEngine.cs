namespace OsX86.Engine;

/// <summary>
/// An engine that opens terminal sessions (pseudo-terminals) in its guest, the way a terminal
/// emulator opens a login shell on a real Linux machine: a program runs on a fresh pty, its output
/// comes back as raw bytes (escape sequences included) and the keys typed go in. The unkernel engine
/// is one (ADR 0001 §4): its Linux guest has no serial line to log in on, so <c>x86 shell</c> opens
/// a pty instead of reading a console port.
/// </summary>
public interface IPtyEngine
{
    /// <summary>Starts a program on a new pty of the guest.</summary>
    /// <param name="options">The program, its arguments and the terminal size.</param>
    /// <param name="cancellationToken">Cancels the wait for the session to open.</param>
    /// <returns>The open session; dispose it to end the program.</returns>
    /// <exception cref="EngineStateException">The engine is not running.</exception>
    /// <exception cref="EngineException">Code <see cref="EngineErrorCodes.PtyFailed"/>: the guest refused the session.</exception>
    ValueTask<IEnginePty> OpenPtyAsync(EnginePtyOptions options, CancellationToken cancellationToken);
}

/// <summary>What <see cref="IPtyEngine.OpenPtyAsync"/> starts.</summary>
public sealed record EnginePtyOptions
{
    /// <summary>The largest terminal accepted, in columns or rows (a guard against absurd sizes).</summary>
    public const int MaxSize = 1000;

    /// <summary>The program to run; <see langword="null"/> for the guest's login shell.</summary>
    public string? Program { get; init; }

    /// <summary>Its arguments, after the program name.</summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];

    /// <summary>Columns of the terminal.</summary>
    public int Columns { get; init; } = 80;

    /// <summary>Rows of the terminal.</summary>
    public int Rows { get; init; } = 25;

    /// <summary>Checks the options.</summary>
    /// <exception cref="ArgumentException">An empty program, a null argument, or a size out of 1..<see cref="MaxSize"/>.</exception>
    public void Validate()
    {
        if (Program is not null && string.IsNullOrWhiteSpace(Program))
        {
            throw new ArgumentException("The program is empty.", nameof(Program));
        }

        if (Arguments is null || Arguments.Any(a => a is null))
        {
            throw new ArgumentException("An argument is null.", nameof(Arguments));
        }

        ValidateSize(Columns, Rows);
    }

    /// <summary>Checks a terminal size.</summary>
    /// <exception cref="ArgumentOutOfRangeException">A size out of 1..<see cref="MaxSize"/>.</exception>
    public static void ValidateSize(int columns, int rows)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(columns, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(columns, MaxSize);
        ArgumentOutOfRangeException.ThrowIfLessThan(rows, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(rows, MaxSize);
    }
}

/// <summary>
/// One terminal session in the guest. Its output is read once, in order, as it arrives; the stream
/// ends when the program exits. Disposing it kills the program if it still runs.
/// </summary>
public interface IEnginePty : IAsyncDisposable
{
    /// <summary>What the program writes to its terminal, as it arrives.</summary>
    /// <param name="cancellationToken">Ends the stream (the program keeps running).</param>
    IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutputAsync(CancellationToken cancellationToken);

    /// <summary>Sends bytes, as typed on the keyboard.</summary>
    /// <exception cref="EngineStateException">The session has ended or the engine is not running.</exception>
    ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken);

    /// <summary>Changes the terminal size (the guest gets SIGWINCH).</summary>
    ValueTask ResizeAsync(int columns, int rows, CancellationToken cancellationToken);

    /// <summary>Ends the program (SIGHUP, as when a terminal window closes).</summary>
    ValueTask KillAsync(CancellationToken cancellationToken);

    /// <summary>Completes with the exit code when the program ends (-1 when the engine stopped first).</summary>
    Task<int> Exited { get; }
}
