using System.Collections.Frozen;
using OsX86.Interface;

namespace OsX86.Engine.V86;

/// <summary>
/// Translates the key names of <see cref="KeyInput"/> (the browser's <c>KeyboardEvent.code</c> and the
/// <see cref="SystemKeys"/>) into PS/2 scancodes of set 1, the ones v86's keyboard takes
/// (<c>keyboard_send_scancodes</c>): the make code when the key goes down, the break code (make with
/// bit 7 set, after <c>0xE0</c> for an extended key) when it goes up. The codes are the physical
/// positions of a US keyboard; the guest applies its own layout, as on a real PC. Unlike
/// <see cref="Dos.GuestKeyboard"/>, which types characters, this map presses physical keys.
/// </summary>
public static class Ps2KeyMap
{
    private const byte Extended = 0xE0;
    private const byte Release = 0x80;

    private static readonly FrozenDictionary<string, byte[]> Makes = Build();

    /// <summary>The scancodes of a key going down or up, or an empty list when the key has no PS/2 code (it is then ignored).</summary>
    public static IReadOnlyList<byte> Translate(KeyInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!Makes.TryGetValue(input.Code, out byte[]? make))
        {
            return [];
        }

        if (input.Code == "Pause")
        {
            return input.Pressed ? make : []; // Pause sends its make and break together when pressed, nothing when released
        }

        if (input.Pressed)
        {
            return make;
        }

        return make.Length == 2 ? [Extended, (byte)(make[1] | Release)] : [(byte)(make[0] | Release)];
    }

    /// <summary>Whether the key has a PS/2 code.</summary>
    public static bool IsKnown(string? code) => code is not null && Makes.ContainsKey(code);

    private static FrozenDictionary<string, byte[]> Build()
    {
        var map = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        AddRow(map, 0x02, "Digit1", "Digit2", "Digit3", "Digit4", "Digit5", "Digit6", "Digit7", "Digit8", "Digit9", "Digit0", "Minus", "Equal", "Backspace", "Tab");
        AddRow(map, 0x10, "KeyQ", "KeyW", "KeyE", "KeyR", "KeyT", "KeyY", "KeyU", "KeyI", "KeyO", "KeyP", "BracketLeft", "BracketRight", "Enter", "ControlLeft");
        AddRow(map, 0x1E, "KeyA", "KeyS", "KeyD", "KeyF", "KeyG", "KeyH", "KeyJ", "KeyK", "KeyL", "Semicolon", "Quote", "Backquote", "ShiftLeft", "Backslash");
        AddRow(map, 0x2C, "KeyZ", "KeyX", "KeyC", "KeyV", "KeyB", "KeyN", "KeyM", "Comma", "Period", "Slash", "ShiftRight", "NumpadMultiply", "AltLeft", "Space", "CapsLock");
        AddRow(map, 0x3B, "F1", "F2", "F3", "F4", "F5", "F6", "F7", "F8", "F9", "F10", "NumLock", "ScrollLock");
        AddRow(map, 0x47, "Numpad7", "Numpad8", "Numpad9", "NumpadSubtract", "Numpad4", "Numpad5", "Numpad6", "NumpadAdd", "Numpad1", "Numpad2", "Numpad3", "Numpad0", "NumpadDecimal");
        map["Escape"] = [0x01];
        map["IntlBackslash"] = [0x56];
        map["F11"] = [0x57];
        map["F12"] = [0x58];
        map["IntlRo"] = [0x73];
        map["IntlYen"] = [0x7D];
        foreach ((string name, byte code) in new (string, byte)[]
        {
            ("NumpadEnter", 0x1C), ("ControlRight", 0x1D), ("NumpadDivide", 0x35), ("PrintScreen", 0x37), ("AltRight", 0x38),
            ("Home", 0x47), ("ArrowUp", 0x48), ("PageUp", 0x49), ("ArrowLeft", 0x4B), ("ArrowRight", 0x4D), ("End", 0x4F),
            ("ArrowDown", 0x50), ("PageDown", 0x51), ("Insert", 0x52), ("Delete", 0x53), ("MetaLeft", 0x5B), ("MetaRight", 0x5C),
            ("ContextMenu", 0x5D), ("AudioVolumeMute", 0x20), ("AudioVolumeDown", 0x2E), ("AudioVolumeUp", 0x30),
            ("BrowserHome", 0x32), ("BrowserBack", 0x6A), ("Power", 0x5E),

            // The keys of a phone, on the PS/2 codes Linux (atkbd) turns into the same input codes.
            (SystemKeys.Back, 0x6A), (SystemKeys.Home, 0x32), (SystemKeys.Menu, 0x5D), (SystemKeys.Power, 0x5E),
            (SystemKeys.VolumeUp, 0x30), (SystemKeys.VolumeDown, 0x2E),
        })
        {
            map[name] = [Extended, code];
        }

        map["Pause"] = [0xE1, 0x1D, 0x45, 0xE1, 0x9D, 0xC5];

        // KEY_APPSELECT has no PS/2 code: a PC guest has no list of recent applications to show.
        return map.ToFrozenDictionary(StringComparer.Ordinal);
    }

    private static void AddRow(Dictionary<string, byte[]> map, byte first, params string[] names)
    {
        for (int index = 0; index < names.Length; index++)
        {
            map[names[index]] = [(byte)(first + index)];
        }
    }
}
