using OsX86.Interface;

namespace OsX86.Engine;

/// <summary>
/// An engine that shows its guest on a screen (ADR 0002): the picture goes to the canvas given by
/// <see cref="IEngine.AttachDisplayAsync"/>, the input comes from the app's window. The
/// <see cref="Vm.VmScreen"/> of a VM talks to its engine through this interface only, so a second
/// engine (unkernel, chantier 2) brings its own screen without changing the contract.
/// </summary>
public interface IScreenEngine
{
    /// <summary>What the screen of this engine can do.</summary>
    ScreenCapabilities ScreenCapabilities { get; }

    /// <summary>The last mode the guest set, or <see langword="null"/> before it set one.</summary>
    ScreenSizeChangedEventArgs? CurrentScreenSize { get; }

    /// <summary>The density the guest uses, in dots per inch, or 0 when it does not say.</summary>
    int ScreenDensity { get; }

    /// <summary>Whether the guest takes input from the screen now.</summary>
    bool IsScreenInputReady { get; }

    /// <summary>Raised once the guest takes input from the screen (<see cref="IsScreenInputReady"/>).</summary>
    event EventHandler? ScreenInputReady;

    /// <summary>
    /// Turns the input of the screen on or off: while it is off, the guest gets no key nor pointer
    /// from a window (the console ways of 215 A stay as they are).
    /// </summary>
    /// <exception cref="EngineStateException">The engine is not running.</exception>
    ValueTask SetScreenInputAsync(bool enabled, CancellationToken cancellationToken);

    /// <summary>Sends a pointer event, already checked by <see cref="PointerInput.Validate"/>.</summary>
    /// <exception cref="EngineStateException">The engine is not running.</exception>
    ValueTask SendPointerAsync(PointerInput input, CancellationToken cancellationToken);

    /// <summary>Sends a key, already checked by <see cref="KeyInput.Validate"/>; a key the engine cannot translate is ignored.</summary>
    /// <exception cref="EngineStateException">The engine is not running.</exception>
    ValueTask SendKeyAsync(KeyInput input, CancellationToken cancellationToken);

    /// <summary>Offers the guest a size and a density (0: the guest decides); a no-op without <see cref="ScreenCapabilities.Resize"/>.</summary>
    ValueTask ResizeScreenAsync(int width, int height, int density, CancellationToken cancellationToken);

    /// <summary>Applies the volume and the mute; a no-op without <see cref="ScreenCapabilities.Sound"/>.</summary>
    ValueTask SetSoundAsync(ScreenSound sound, CancellationToken cancellationToken);
}
