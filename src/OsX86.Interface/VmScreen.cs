namespace OsX86.Interface;

/// <summary>
/// How a screen session is opened (<see cref="Ix86.OpenScreenAsync"/>, ADR 0002). Every field is a
/// wish: the engine applies what its guest supports and <see cref="IVmScreen.Mode"/> says what the
/// guest really shows.
/// </summary>
public sealed record ScreenOptions
{
    /// <summary>The largest width or height a client may ask for, in pixels.</summary>
    public const int MaxPixels = 8192;

    /// <summary>The smallest density a client may ask for, in dots per inch.</summary>
    public const int MinDensity = 60;

    /// <summary>The largest density a client may ask for, in dots per inch.</summary>
    public const int MaxDensity = 640;

    /// <summary>
    /// The width the window offers the guest, in pixels, or 0 to let the guest choose. A guest
    /// that sets its own video mode (v86: the BIOS and the VGA) ignores it.
    /// </summary>
    public int Width { get; init; }

    /// <summary>The height the window offers the guest, in pixels, or 0 to let the guest choose.</summary>
    public int Height { get; init; }

    /// <summary>The density of the window, in dots per inch, or 0 for the guest's default.</summary>
    public int Density { get; init; }

    /// <summary>Checks the options; throws <see cref="ArgumentOutOfRangeException"/> naming the first invalid one.</summary>
    public void Validate() => ScreenSize.Validate(Width, Height, Density);
}

/// <summary>The checks shared by <see cref="ScreenOptions"/> and <see cref="IVmScreen.ResizeAsync"/>.</summary>
public static class ScreenSize
{
    /// <summary>Throws <see cref="ArgumentOutOfRangeException"/> when a size or a density is out of range (0 means "the guest decides").</summary>
    /// <param name="width">0, or 1 to <see cref="ScreenOptions.MaxPixels"/>.</param>
    /// <param name="height">0, or 1 to <see cref="ScreenOptions.MaxPixels"/>.</param>
    /// <param name="density">0, or <see cref="ScreenOptions.MinDensity"/> to <see cref="ScreenOptions.MaxDensity"/>.</param>
    public static void Validate(int width, int height, int density)
    {
        if (width is < 0 or > ScreenOptions.MaxPixels)
        {
            throw new ArgumentOutOfRangeException(nameof(width), width, $"The width must be 0 (the guest decides) or 1 to {ScreenOptions.MaxPixels} pixels.");
        }

        if (height is < 0 or > ScreenOptions.MaxPixels)
        {
            throw new ArgumentOutOfRangeException(nameof(height), height, $"The height must be 0 (the guest decides) or 1 to {ScreenOptions.MaxPixels} pixels.");
        }

        if ((width == 0) != (height == 0))
        {
            throw new ArgumentOutOfRangeException(nameof(height), height, "Give both the width and the height, or neither.");
        }

        if (density != 0 && density is < ScreenOptions.MinDensity or > ScreenOptions.MaxDensity)
        {
            throw new ArgumentOutOfRangeException(nameof(density), density, $"The density must be 0 (the guest's default) or {ScreenOptions.MinDensity} to {ScreenOptions.MaxDensity} dots per inch.");
        }
    }
}

/// <summary>What the screen of a VM can do; it depends on the engine and on the guest.</summary>
[Flags]
public enum ScreenCapabilities
{
    /// <summary>Nothing beyond the picture.</summary>
    None = 0,

    /// <summary>The guest picture is drawn on a 2D canvas.</summary>
    Display2D = 1,

    /// <summary>The guest draws with a GPU (virgl replayed on WebGL2 in the worker).</summary>
    Gpu = 2,

    /// <summary>The guest plays sound (<see cref="IVmScreen.SetSoundAsync"/>).</summary>
    Sound = 4,

    /// <summary>The guest takes touch input at absolute positions (a touch screen or a tablet).</summary>
    Touch = 8,

    /// <summary>The guest takes a relative mouse (PS/2): positions are turned into movements.</summary>
    RelativeMouse = 16,

    /// <summary>The guest can take a size from the window (<see cref="IVmScreen.ResizeAsync"/>).</summary>
    Resize = 32,
}

/// <summary>What the guest shows.</summary>
/// <param name="Width">The width of the picture in pixels (in a text mode, the cells times their width).</param>
/// <param name="Height">The height of the picture in pixels.</param>
/// <param name="IsText">Whether the guest is in a text mode (the VGA text of a DOS or a booting Linux).</param>
/// <param name="Columns">The text columns in a text mode, 0 otherwise.</param>
/// <param name="Rows">The text rows in a text mode, 0 otherwise.</param>
/// <param name="Density">The density the guest uses, in dots per inch, or 0 when it does not say.</param>
public sealed record ScreenMode(int Width, int Height, bool IsText, int Columns, int Rows, int Density)
{
    /// <summary>The mode before the guest has set one.</summary>
    public static ScreenMode Unknown { get; } = new(0, 0, false, 0, 0, 0);
}

/// <summary>Arguments of <see cref="IVmScreen.ModeChanged"/>.</summary>
public sealed class ScreenModeChangedEventArgs(ScreenMode previous, ScreenMode current) : EventArgs
{
    /// <summary>The mode before the change.</summary>
    public ScreenMode Previous { get; } = previous;

    /// <summary>The mode after the change.</summary>
    public ScreenMode Current { get; } = current;
}

/// <summary>The kind of device a pointer event comes from.</summary>
public enum PointerKind
{
    /// <summary>A mouse or a touchpad.</summary>
    Mouse = 0,

    /// <summary>A finger on a touch screen.</summary>
    Touch = 1,

    /// <summary>A stylus.</summary>
    Pen = 2,
}

/// <summary>What a pointer event does.</summary>
public enum PointerAction
{
    /// <summary>A button is pressed or a finger touches.</summary>
    Down = 0,

    /// <summary>The pointer moves (dragging when a button is held).</summary>
    Move = 1,

    /// <summary>A button is released or a finger lifts.</summary>
    Up = 2,

    /// <summary>The gesture is abandoned (the window lost the pointer): the guest forgets it without a click.</summary>
    Cancel = 3,

    /// <summary>The wheel turns (<see cref="PointerInput.WheelX"/>, <see cref="PointerInput.WheelY"/>).</summary>
    Wheel = 4,
}

/// <summary>The mouse buttons held during a pointer event.</summary>
[Flags]
public enum PointerButtons
{
    /// <summary>No button.</summary>
    None = 0,

    /// <summary>The main button (or the finger, or the pen tip).</summary>
    Primary = 1,

    /// <summary>The secondary button (usually the right one).</summary>
    Secondary = 2,

    /// <summary>The middle button.</summary>
    Middle = 4,
}

/// <summary>
/// One pointer event for the guest (<see cref="IVmScreen.SendPointerAsync"/>), in the coordinates of
/// the guest screen (<see cref="IVmScreen.Mode"/>): the window scales its own coordinates first.
/// </summary>
public sealed record PointerInput
{
    /// <summary>The largest wheel step of one event, in either direction.</summary>
    public const double MaxWheel = 100;

    /// <summary>What the event does.</summary>
    public required PointerAction Action { get; init; }

    /// <summary>The device.</summary>
    public PointerKind Kind { get; init; } = PointerKind.Mouse;

    /// <summary>Which finger, for several fingers at once (0 to 9); always 0 for a mouse.</summary>
    public int PointerId { get; init; }

    /// <summary>The horizontal position, in guest pixels from the left edge.</summary>
    public double X { get; init; }

    /// <summary>The vertical position, in guest pixels from the top edge.</summary>
    public double Y { get; init; }

    /// <summary>The buttons held after the event.</summary>
    public PointerButtons Buttons { get; init; }

    /// <summary>The horizontal wheel steps of a <see cref="PointerAction.Wheel"/> event (positive: to the right).</summary>
    public double WheelX { get; init; }

    /// <summary>The vertical wheel steps of a <see cref="PointerAction.Wheel"/> event (positive: towards the user, down the page).</summary>
    public double WheelY { get; init; }

    /// <summary>Checks the event; throws <see cref="ArgumentException"/> naming the first invalid field.</summary>
    public void Validate()
    {
        if (!Enum.IsDefined(Action))
        {
            throw new ArgumentOutOfRangeException(nameof(Action), Action, "Unknown pointer action.");
        }

        if (!Enum.IsDefined(Kind))
        {
            throw new ArgumentOutOfRangeException(nameof(Kind), Kind, "Unknown pointer kind.");
        }

        if (PointerId is < 0 or > 9)
        {
            throw new ArgumentOutOfRangeException(nameof(PointerId), PointerId, "The pointer identifier must be 0 to 9.");
        }

        if (!double.IsFinite(X) || !double.IsFinite(Y) || X < 0 || Y < 0 || X > ScreenOptions.MaxPixels || Y > ScreenOptions.MaxPixels)
        {
            throw new ArgumentOutOfRangeException(nameof(X), $"The position must be finite, from 0 to {ScreenOptions.MaxPixels}.");
        }

        if ((Buttons & ~(PointerButtons.Primary | PointerButtons.Secondary | PointerButtons.Middle)) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(Buttons), Buttons, "Unknown pointer buttons.");
        }

        if (!double.IsFinite(WheelX) || !double.IsFinite(WheelY) || Math.Abs(WheelX) > MaxWheel || Math.Abs(WheelY) > MaxWheel)
        {
            throw new ArgumentOutOfRangeException(nameof(WheelY), $"The wheel steps must be finite, from -{MaxWheel} to {MaxWheel}.");
        }
    }
}

/// <summary>
/// One key for the guest (<see cref="IVmScreen.SendKeyAsync"/>): a physical key named as the browser
/// names it (<c>KeyboardEvent.code</c>: <c>KeyA</c>, <c>Enter</c>, <c>ShiftLeft</c>), or one of the
/// <see cref="SystemKeys"/>. The engine translates it for its guest; the layout is the guest's.
/// </summary>
/// <param name="Code">The key.</param>
/// <param name="Pressed">Whether it goes down (<see langword="true"/>) or up.</param>
public sealed record KeyInput(string Code, bool Pressed)
{
    /// <summary>The longest key name accepted.</summary>
    public const int MaxCodeLength = 32;

    /// <summary>Checks the key name; throws <see cref="ArgumentException"/> when it is empty, too long or not a plain name.</summary>
    public void Validate()
    {
        if (string.IsNullOrEmpty(Code) || Code.Length > MaxCodeLength)
        {
            throw new ArgumentException($"A key name has 1 to {MaxCodeLength} characters.", nameof(Code));
        }

        foreach (char c in Code)
        {
            if (c is not ((>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_'))
            {
                throw new ArgumentException($"'{Code}' is not a key name (letters, digits and '_').", nameof(Code));
            }
        }
    }
}

/// <summary>
/// Keys a phone or a tablet has and a PC keyboard does not, named after the Linux input codes they
/// become (<c>linux/input-event-codes.h</c>), never after a product (ADR 0002, decision 29 C).
/// </summary>
public static class SystemKeys
{
    /// <summary>Back (<c>KEY_BACK</c>).</summary>
    public const string Back = "KEY_BACK";

    /// <summary>Home (<c>KEY_HOMEPAGE</c>).</summary>
    public const string Home = "KEY_HOMEPAGE";

    /// <summary>The list of recent applications (<c>KEY_APPSELECT</c>).</summary>
    public const string Recents = "KEY_APPSELECT";

    /// <summary>Menu (<c>KEY_MENU</c>).</summary>
    public const string Menu = "KEY_MENU";

    /// <summary>Power (<c>KEY_POWER</c>): a short press wakes the guest or turns its screen off.</summary>
    public const string Power = "KEY_POWER";

    /// <summary>Volume up (<c>KEY_VOLUMEUP</c>), for the guest's own volume.</summary>
    public const string VolumeUp = "KEY_VOLUMEUP";

    /// <summary>Volume down (<c>KEY_VOLUMEDOWN</c>).</summary>
    public const string VolumeDown = "KEY_VOLUMEDOWN";

    /// <summary>Whether <paramref name="code"/> is one of these keys.</summary>
    public static bool IsSystemKey(string? code) => code is Back or Home or Recents or Menu or Power or VolumeUp or VolumeDown;
}

/// <summary>The sound of a VM as its screen sets it (decision 133: volume and mute per VM).</summary>
/// <param name="Volume">From 0 (silent) to 1 (the guest's own level).</param>
/// <param name="Muted">Whether the sound is cut, the volume kept.</param>
public sealed record ScreenSound(double Volume, bool Muted)
{
    /// <summary>Full volume, not muted: the sound of a VM before its screen changes it.</summary>
    public static ScreenSound Default { get; } = new(1, false);

    /// <summary>Checks the volume; throws <see cref="ArgumentOutOfRangeException"/> when it is not from 0 to 1.</summary>
    public void Validate()
    {
        if (!double.IsFinite(Volume) || Volume is < 0 or > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(Volume), Volume, "The volume must be from 0 to 1.");
        }
    }
}

/// <summary>
/// The screen of a VM, open for one app window (ADR 0002): Os-x86 opens no window of its own
/// (decision 106); the app gives it a canvas, which the engine's worker draws on, and sends it the
/// pointer, the keys and the sound settings. One screen per VM at a time
/// (<see cref="X86ErrorCodes.ScreenBusy"/>). The screen is an application of the VM (166 A):
/// disposing it detaches the canvas and releases the VM, which stops with its last application.
/// </summary>
public interface IVmScreen : IAsyncDisposable
{
    /// <summary>The VM the screen shows.</summary>
    Guid VmId { get; }

    /// <summary>What this screen can do, for this engine and this guest.</summary>
    ScreenCapabilities Capabilities { get; }

    /// <summary>What the guest shows now; <see cref="ScreenMode.Unknown"/> until it sets a mode.</summary>
    ScreenMode Mode { get; }

    /// <summary>Whether the guest takes input now (<see cref="InputReady"/> was raised).</summary>
    bool IsInputReady { get; }

    /// <summary>The sound of the VM; <see cref="ScreenSound.Default"/> until a screen changes it.</summary>
    ScreenSound Sound { get; }

    /// <summary>Raised when the guest changes its mode (size, text or graphical).</summary>
    event EventHandler<ScreenModeChangedEventArgs>? ModeChanged;

    /// <summary>
    /// Raised once, when the guest starts to take input (it opened its keyboard or its touch screen).
    /// A handler added after that moment is not called: read <see cref="IsInputReady"/> first.
    /// </summary>
    event EventHandler? InputReady;

    /// <summary>
    /// Gives the screen the canvas of the app's window: a Blazor <c>ElementReference</c> or a JS
    /// object reference to a <c>canvas</c> element. Its control moves to the engine's worker, which
    /// draws on it (2D or WebGL2 depending on the engine). A canvas already attached is replaced.
    /// </summary>
    /// <exception cref="X86Exception"><see cref="X86ErrorCodes.ScreenClosed"/>.</exception>
    ValueTask AttachAsync(object canvas, CancellationToken cancellationToken);

    /// <summary>Stops drawing on the canvas; the guest keeps running. A no-op when none is attached.</summary>
    ValueTask DetachAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Tells the guest the size and density of the window (0 for "the guest decides"). A guest that
    /// cannot take a size (no <see cref="ScreenCapabilities.Resize"/>) keeps its own; the window then
    /// scales the picture.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">A size or a density is out of range (<see cref="ScreenSize.Validate"/>).</exception>
    /// <exception cref="X86Exception"><see cref="X86ErrorCodes.ScreenClosed"/>.</exception>
    ValueTask ResizeAsync(int width, int height, int density, CancellationToken cancellationToken);

    /// <summary>Sends a pointer event to the guest; ignored until <see cref="IsInputReady"/>.</summary>
    /// <exception cref="ArgumentException">The event is not valid (<see cref="PointerInput.Validate"/>).</exception>
    /// <exception cref="X86Exception"><see cref="X86ErrorCodes.ScreenClosed"/>.</exception>
    ValueTask SendPointerAsync(PointerInput input, CancellationToken cancellationToken);

    /// <summary>Sends a key to the guest; a key the engine cannot translate is ignored, and so is any key until <see cref="IsInputReady"/>.</summary>
    /// <exception cref="ArgumentException">The key name is not valid (<see cref="KeyInput.Validate"/>).</exception>
    /// <exception cref="X86Exception"><see cref="X86ErrorCodes.ScreenClosed"/>.</exception>
    ValueTask SendKeyAsync(KeyInput input, CancellationToken cancellationToken);

    /// <summary>
    /// Sets the volume and the mute of the VM. Kept for the VM while it runs, and applied by an engine
    /// that plays sound (<see cref="ScreenCapabilities.Sound"/>). The browser plays nothing before a
    /// gesture of the user in the window: call this from such a gesture the first time.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The volume is not from 0 to 1.</exception>
    /// <exception cref="X86Exception"><see cref="X86ErrorCodes.ScreenClosed"/>.</exception>
    ValueTask SetSoundAsync(ScreenSound sound, CancellationToken cancellationToken);

    /// <summary>Completes when the screen closes: disposed, or the VM stopped under it.</summary>
    Task Closed { get; }
}
