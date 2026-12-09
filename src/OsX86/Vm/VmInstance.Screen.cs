using OsX86.Engine;
using OsX86.Interface;

namespace OsX86.Vm;

/// <content>
/// ADR 0002: the screen of the VM, one at a time, and its sound (decision 133: per VM, kept while
/// the instance lives, so a window that reopens the screen finds its volume).
/// </content>
public sealed partial class VmInstance
{
    private VmScreen? _screen;
    private ScreenSound _sound = ScreenSound.Default;

    /// <summary>The volume and mute of the VM, as its last screen set them.</summary>
    public ScreenSound Sound
    {
        get
        {
            lock (_lock)
            {
                return _sound;
            }
        }

        internal set
        {
            ArgumentNullException.ThrowIfNull(value);
            lock (_lock)
            {
                _sound = value;
            }
        }
    }

    /// <summary>Whether a screen is open on the VM.</summary>
    public bool HasScreen
    {
        get
        {
            lock (_lock)
            {
                return _screen is not null;
            }
        }
    }

    /// <summary>
    /// Opens the screen of the VM (ADR 0002), starting it when needed. The screen is an application of
    /// the VM; a second screen is refused while the first is open.
    /// </summary>
    /// <exception cref="X86Exception"><see cref="X86ErrorCodes.ScreenBusy"/>, <see cref="X86ErrorCodes.EngineUnavailable"/> when the engine has no screen, or a start failure.</exception>
    public async ValueTask<IVmScreen> OpenScreenAsync(ScreenOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        ThrowIfScreenBusy(); // before starting a VM for nothing
        VmApplication application = await AcquireAsync("screen", cancellationToken).ConfigureAwait(false);
        VmScreen? screen = null;
        try
        {
            lock (_lock)
            {
                if (_screen is not null)
                {
                    throw ScreenBusy();
                }

                IEngine engine = _engine ?? throw new X86Exception(X86ErrorCodes.EngineUnavailable, "The virtual machine has no engine.");
                if (engine is not IScreenEngine screenEngine)
                {
                    throw new X86Exception(X86ErrorCodes.EngineUnavailable, "The engine of this virtual machine has no screen.");
                }

                screen = new VmScreen(this, application, engine, screenEngine);
                _screen = screen;
            }

            await screen.OpenAsync(options, cancellationToken).ConfigureAwait(false);
            return screen;
        }
        catch
        {
            if (screen is not null)
            {
                await screen.DisposeAsync().ConfigureAwait(false); // releases the application too
            }
            else
            {
                application.Dispose();
            }

            throw;
        }
    }

    /// <summary>Called by a screen that closes: the VM may open another one.</summary>
    internal void ForgetScreen(VmScreen screen)
    {
        lock (_lock)
        {
            if (ReferenceEquals(_screen, screen))
            {
                _screen = null;
            }
        }
    }

    /// <summary>Closes the screen of a run that ends (called by the teardown, outside the lock).</summary>
    private void CloseScreenOfStoppedRun(VmScreen? screen) => screen?.Fail();

    /// <summary>Takes the open screen away from the instance, under its lock (the teardown).</summary>
    private VmScreen? TakeScreenUnsafe()
    {
        VmScreen? screen = _screen;
        _screen = null;
        return screen;
    }

    private void ThrowIfScreenBusy()
    {
        lock (_lock)
        {
            if (_screen is not null)
            {
                throw ScreenBusy();
            }
        }
    }

    private static X86Exception ScreenBusy() =>
        new(X86ErrorCodes.ScreenBusy, "This virtual machine already has a screen open (one screen per VM); close it first.");
}
