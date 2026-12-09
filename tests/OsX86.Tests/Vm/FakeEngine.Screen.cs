using OsX86.Engine;
using OsX86.Interface;

namespace OsX86.Tests.Vm;

/// <summary>The screen of the fake engine (ADR 0002): what the screen session sends is recorded.</summary>
internal sealed partial class FakeEngine : IScreenEngine
{
    private readonly List<object> _screenInputs = [];
    private ScreenSizeChangedEventArgs? _screenSize;
    private bool _screenInput;

    public event EventHandler? ScreenInputReady;

    /// <summary>The canvas attached, or <see langword="null"/>.</summary>
    public object? Canvas { get; private set; }

    /// <summary>When set, the input becomes ready only when the test calls <see cref="MakeInputReady"/> (a guest that opens its touch screen late).</summary>
    public bool LateInput { get; set; }

    public ScreenCapabilities ScreenCapabilities { get; set; } = ScreenCapabilities.Display2D | ScreenCapabilities.Touch | ScreenCapabilities.Sound | ScreenCapabilities.Resize;

    public ScreenSizeChangedEventArgs? CurrentScreenSize
    {
        get
        {
            lock (_lock)
            {
                return _screenSize;
            }
        }
    }

    public int ScreenDensity { get; set; }

    public bool IsScreenInputReady { get; private set; }

    /// <summary>The pointer events, keys, sizes and sounds received, in order.</summary>
    public IReadOnlyList<object> ScreenInputs
    {
        get
        {
            lock (_lock)
            {
                return [.. _screenInputs];
            }
        }
    }

    /// <summary>Whether a screen turned the input on.</summary>
    public bool ScreenInputOn
    {
        get
        {
            lock (_lock)
            {
                return _screenInput;
            }
        }
    }

    public ValueTask SetScreenInputAsync(bool enabled, CancellationToken cancellationToken)
    {
        RequireRunning();
        lock (_lock)
        {
            _screenInput = enabled;
        }

        if (enabled && !LateInput)
        {
            MakeInputReady();
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>The guest opens its input.</summary>
    public void MakeInputReady()
    {
        if (IsScreenInputReady)
        {
            return;
        }

        IsScreenInputReady = true;
        ScreenInputReady?.Invoke(this, EventArgs.Empty);
    }

    public ValueTask SendPointerAsync(PointerInput input, CancellationToken cancellationToken) => Record(input);

    public ValueTask SendKeyAsync(KeyInput input, CancellationToken cancellationToken) => Record(input);

    public ValueTask ResizeScreenAsync(int width, int height, int density, CancellationToken cancellationToken) => Record((width, height, density));

    public ValueTask SetSoundAsync(ScreenSound sound, CancellationToken cancellationToken) => Record(sound);

    private ValueTask Record(object input)
    {
        RequireRunning();
        lock (_lock)
        {
            _screenInputs.Add(input);
        }

        return ValueTask.CompletedTask;
    }

    private void RequireRunning()
    {
        EngineState state = State;
        if (state != EngineState.Running)
        {
            throw new EngineStateException(EngineOperation.Write, state, "not running");
        }
    }
}
