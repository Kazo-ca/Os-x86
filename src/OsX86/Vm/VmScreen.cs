using OsX86.Engine;
using OsX86.Interface;

namespace OsX86.Vm;

/// <summary>
/// The screen of a VM open for an app's window (ADR 0002): an application of the VM (166 A) that
/// passes the canvas, the input and the sound to the engine through <see cref="IScreenEngine"/>.
/// One per VM (<see cref="X86ErrorCodes.ScreenBusy"/>); it closes when disposed or when the VM stops.
/// </summary>
internal sealed class VmScreen : IVmScreen
{
    /// <summary>The width of a VGA text cell, in pixels (the 9-dot font of the VGA BIOS).</summary>
    internal const int TextCellWidth = 9;

    /// <summary>The height of a VGA text cell, in pixels.</summary>
    internal const int TextCellHeight = 16;

    private readonly VmInstance _instance;
    private readonly VmApplication _application;
    private readonly IEngine _engine;
    private readonly IScreenEngine _screen;
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _lock = new();
    private ScreenMode _mode;
    private bool _inputReady;
    private bool _attached;
    private int _closing;

    public VmScreen(VmInstance instance, VmApplication application, IEngine engine, IScreenEngine screen)
    {
        _instance = instance;
        _application = application;
        _engine = engine;
        _screen = screen;
        _mode = ToMode(screen.CurrentScreenSize, screen.ScreenDensity);
        _engine.ScreenSizeChanged += OnScreenSizeChanged;
        _screen.ScreenInputReady += OnScreenInputReady;
        _inputReady = screen.IsScreenInputReady;
    }

    /// <inheritdoc />
    public Guid VmId => _instance.Id;

    /// <inheritdoc />
    public ScreenCapabilities Capabilities => _screen.ScreenCapabilities;

    /// <inheritdoc />
    public ScreenMode Mode
    {
        get
        {
            lock (_lock)
            {
                return _mode;
            }
        }
    }

    /// <inheritdoc />
    public bool IsInputReady
    {
        get
        {
            lock (_lock)
            {
                return _inputReady;
            }
        }
    }

    /// <inheritdoc />
    public ScreenSound Sound => _instance.Sound;

    /// <inheritdoc />
    public Task Closed => _closed.Task;

    /// <summary>Whether the screen is closed.</summary>
    public bool IsClosed => Volatile.Read(ref _closing) != 0;

    /// <inheritdoc />
    public event EventHandler<ScreenModeChangedEventArgs>? ModeChanged;

    /// <inheritdoc />
    public event EventHandler? InputReady;

    /// <summary>The mode of a VGA size: text cells become pixels of the 9x16 font.</summary>
    internal static ScreenMode ToMode(ScreenSizeChangedEventArgs? size, int density) => size switch
    {
        null => ScreenMode.Unknown,
        { IsText: true } => new ScreenMode(size.Columns * TextCellWidth, size.Rows * TextCellHeight, true, size.Columns, size.Rows, density),
        _ => new ScreenMode(size.Columns, size.Rows, false, 0, 0, density),
    };

    /// <summary>Turns the input of the screen on: called once by <see cref="VmInstance.OpenScreenAsync"/> after it registered the screen.</summary>
    internal async ValueTask OpenAsync(ScreenOptions options, CancellationToken cancellationToken)
    {
        await RunAsync(() => _screen.SetScreenInputAsync(true, cancellationToken)).ConfigureAwait(false);
        if (options.Width != 0 || options.Density != 0)
        {
            await RunAsync(() => _screen.ResizeScreenAsync(options.Width, options.Height, options.Density, cancellationToken)).ConfigureAwait(false);
        }

        await RunAsync(() => _screen.SetSoundAsync(_instance.Sound, cancellationToken)).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask AttachAsync(object canvas, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        await RunAsync(() => _engine.AttachDisplayAsync(canvas, cancellationToken)).ConfigureAwait(false);
        lock (_lock)
        {
            _attached = true;
        }
    }

    /// <inheritdoc />
    public async ValueTask DetachAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (!_attached || IsClosed)
            {
                return;
            }

            _attached = false;
        }

        await RunAsync(() => _engine.DetachDisplayAsync(cancellationToken)).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public ValueTask ResizeAsync(int width, int height, int density, CancellationToken cancellationToken)
    {
        ScreenSize.Validate(width, height, density);
        return RunAsync(() => _screen.ResizeScreenAsync(width, height, density, cancellationToken));
    }

    /// <inheritdoc />
    public ValueTask SendPointerAsync(PointerInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        input.Validate();
        return RunAsync(() => _screen.SendPointerAsync(input, cancellationToken));
    }

    /// <inheritdoc />
    public ValueTask SendKeyAsync(KeyInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        input.Validate();
        return RunAsync(() => _screen.SendKeyAsync(input, cancellationToken));
    }

    /// <inheritdoc />
    public async ValueTask SetSoundAsync(ScreenSound sound, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sound);
        sound.Validate();
        ThrowIfClosed();
        _instance.Sound = sound; // per VM (133): the next screen of this VM finds it
        await RunAsync(() => _screen.SetSoundAsync(sound, cancellationToken)).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (!BeginClose())
        {
            return;
        }

        try
        {
            if (_engine.State == EngineState.Running)
            {
                await QuietlyAsync(() => _screen.SetScreenInputAsync(false, CancellationToken.None)).ConfigureAwait(false);
                await QuietlyAsync(() => _engine.DetachDisplayAsync(CancellationToken.None)).ConfigureAwait(false);
            }
        }
        finally
        {
            _instance.ForgetScreen(this);
            _application.Dispose();
            _closed.TrySetResult();
        }
    }

    /// <summary>Closes the screen because its VM stopped: no call reaches the engine any more.</summary>
    internal void Fail()
    {
        if (!BeginClose())
        {
            return;
        }

        _application.Dispose();
        _closed.TrySetResult();
    }

    private bool BeginClose()
    {
        if (Interlocked.Exchange(ref _closing, 1) != 0)
        {
            return false;
        }

        _engine.ScreenSizeChanged -= OnScreenSizeChanged;
        _screen.ScreenInputReady -= OnScreenInputReady;
        return true;
    }

    private void ThrowIfClosed()
    {
        if (IsClosed)
        {
            throw new X86Exception(X86ErrorCodes.ScreenClosed, "The screen is closed.");
        }
    }

    /// <summary>Runs an engine call; a closed screen or a stopped engine becomes <see cref="X86ErrorCodes.ScreenClosed"/>.</summary>
    private async ValueTask RunAsync(Func<ValueTask> call)
    {
        ThrowIfClosed();
        try
        {
            await call().ConfigureAwait(false);
        }
        catch (EngineStateException exception)
        {
            throw new X86Exception(X86ErrorCodes.ScreenClosed, $"The screen is closed: {exception.Message}", exception);
        }
        catch (ObjectDisposedException exception)
        {
            throw new X86Exception(X86ErrorCodes.ScreenClosed, "The screen is closed: the virtual machine stopped.", exception);
        }
        catch (EngineException exception)
        {
            throw new X86Exception(X86ErrorCodes.ScreenClosed, $"{exception.Code}: {exception.Message}", exception);
        }
    }

    private static async ValueTask QuietlyAsync(Func<ValueTask> call)
    {
        try
        {
            await call().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is EngineException or ObjectDisposedException or InvalidOperationException)
        {
            // Closing: the VM may be stopping under the screen; nothing is left to undo.
        }
    }

    private void OnScreenSizeChanged(object? sender, ScreenSizeChangedEventArgs e)
    {
        ScreenMode previous;
        ScreenMode current = ToMode(e, _screen.ScreenDensity);
        lock (_lock)
        {
            previous = _mode;
            if (previous == current)
            {
                return;
            }

            _mode = current;
        }

        ModeChanged?.Invoke(this, new ScreenModeChangedEventArgs(previous, current));
    }

    private void OnScreenInputReady(object? sender, EventArgs e)
    {
        lock (_lock)
        {
            if (_inputReady)
            {
                return;
            }

            _inputReady = true;
        }

        InputReady?.Invoke(this, EventArgs.Empty);
    }
}
