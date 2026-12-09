using OsX86.Interface;

namespace OsX86.Engine.V86;

/// <content>
/// The screen of the v86 engine (ADR 0002, chantier 5 of the Android plan): the worker draws the VGA
/// picture in 2D on the attached canvas (text and graphical modes, <c>vga-display.js</c>), and the
/// window's input reaches the guest's PS/2 keyboard and mouse. v86 sets its own video mode (BIOS,
/// VGA), so it takes no size from the window, and it plays no sound in a worker (its speaker needs
/// an <c>AudioContext</c>, which a worker does not have): the sound settings are kept, not applied.
/// </content>
public sealed partial class V86Engine
{
    private ScreenSizeChangedEventArgs? _screenSize;
    private bool _screenInput;
    private bool _screenInputReadyRaised;

    /// <inheritdoc />
    public ScreenCapabilities ScreenCapabilities => ScreenCapabilities.Display2D | ScreenCapabilities.RelativeMouse;

    /// <inheritdoc />
    public ScreenSizeChangedEventArgs? CurrentScreenSize
    {
        get
        {
            lock (SyncRoot)
            {
                return _screenSize;
            }
        }
    }

    /// <inheritdoc />
    /// <remarks>v86 does not tell: the VGA has no density.</remarks>
    public int ScreenDensity => 0;

    /// <inheritdoc />
    /// <remarks>The PS/2 keyboard and mouse are always there: the input is ready once a screen turned it on.</remarks>
    public bool IsScreenInputReady
    {
        get
        {
            lock (SyncRoot)
            {
                return _screenInput && StateUnsafe == EngineState.Running;
            }
        }
    }

    /// <inheritdoc />
    public event EventHandler? ScreenInputReady;

    /// <inheritdoc />
    public async ValueTask SetScreenInputAsync(bool enabled, CancellationToken cancellationToken)
    {
        bool raise;
        lock (SyncRoot)
        {
            ObjectDisposedException.ThrowIf(IsDisposedUnsafe, this);
            if (StateUnsafe != EngineState.Running && enabled)
            {
                throw new EngineStateException(EngineOperation.Write, StateUnsafe, $"Cannot turn the screen input on: the engine is {Name(StateUnsafe)}.");
            }
        }

        await Channel.PostAsync(WorkerProtocol.ScreenInput(enabled), cancellationToken).ConfigureAwait(false);
        lock (SyncRoot)
        {
            _screenInput = enabled;
            raise = enabled && !_screenInputReadyRaised && StateUnsafe == EngineState.Running;
            _screenInputReadyRaised |= raise;
        }

        if (raise)
        {
            ScreenInputReady?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// The worker turns the positions into PS/2 movements and also sends them as absolute positions,
    /// which a guest with the VMware pointer driver uses. A touch is a press of the main button.
    /// </remarks>
    public async ValueTask SendPointerAsync(PointerInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!CanSendScreenInput())
        {
            return;
        }

        await Channel.PostAsync(WorkerProtocol.Pointer(input), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask SendKeyAsync(KeyInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        IReadOnlyList<byte> scancodes = Ps2KeyMap.Translate(input);
        if (scancodes.Count == 0 || !CanSendScreenInput())
        {
            return;
        }

        await Channel.PostAsync(WorkerProtocol.Keys(scancodes), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>A no-op: the guest sets its own VGA mode.</remarks>
    public ValueTask ResizeScreenAsync(int width, int height, int density, CancellationToken cancellationToken)
    {
        ScreenSize.Validate(width, height, density);
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    /// <remarks>A no-op: v86 plays no sound in a worker.</remarks>
    public ValueTask SetSoundAsync(ScreenSound sound, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sound);
        sound.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.CompletedTask;
    }

    /// <summary>Whether a key or a pointer event may go to the guest now; refused with an exception when the engine is not running.</summary>
    private bool CanSendScreenInput()
    {
        lock (SyncRoot)
        {
            ObjectDisposedException.ThrowIf(IsDisposedUnsafe, this);
            if (StateUnsafe != EngineState.Running)
            {
                throw new EngineStateException(EngineOperation.Write, StateUnsafe, $"Cannot send input: the engine is {Name(StateUnsafe)}.");
            }

            return _screenInput; // before a screen turned the input on, input is dropped (IVmScreen: ignored until ready)
        }
    }

    /// <inheritdoc />
    private protected override void OnScreenSizeUnsafe(ScreenSizeChangedEventArgs size) => _screenSize = size;

    /// <inheritdoc />
    private protected override void OnStateChangedUnsafe(EngineState state)
    {
        if (state == EngineState.Stopped)
        {
            ResetScreenUnsafe(); // a new start begins with no mode and the input of the screen off
        }
    }

    private void ResetScreenUnsafe()
    {
        _screenSize = null;
        _screenInput = false;
        _screenInputReadyRaised = false;
    }
}
