using System.Windows.Input;

namespace TaskPlanner.App.Services.Shell;

/// <summary>Глобальное сочетание клавиш: модификаторы Win32 (MOD_*) и виртуальный код клавиши.</summary>
public sealed record Hotkey(ModifierKeys Modifiers, Key Key)
{
    public const string Default = "Ctrl+Alt+N";

    public uint NativeModifiers =>
        (Modifiers.HasFlag(ModifierKeys.Control) ? NativeShell.MOD_CONTROL : 0) |
        (Modifiers.HasFlag(ModifierKeys.Alt) ? NativeShell.MOD_ALT : 0) |
        (Modifiers.HasFlag(ModifierKeys.Shift) ? NativeShell.MOD_SHIFT : 0) |
        (Modifiers.HasFlag(ModifierKeys.Windows) ? NativeShell.MOD_WIN : 0) |
        NativeShell.MOD_NOREPEAT;

    public uint VirtualKey => (uint)KeyInterop.VirtualKeyFromKey(Key);

    /// <summary>«Ctrl+Alt+N», «Ctrl+Shift+F9».</summary>
    public override string ToString()
    {
        var parts = new List<string>();
        if (Modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (Modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (Modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (Modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(KeyName(Key));
        return string.Join("+", parts);
    }

    /// <summary>Нужна хотя бы клавиша Ctrl, Alt или Win — иначе сочетание мешало бы обычному набору текста.</summary>
    public static bool IsAcceptable(ModifierKeys modifiers, Key key) =>
        (modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) != 0 && !IsModifierKey(key)
        && key is not (Key.None or Key.Escape or Key.Tab or Key.Back or Key.Enter);

    public static bool IsModifierKey(Key key) => key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
        or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.System;

    public static bool TryParse(string? text, out Hotkey hotkey)
    {
        hotkey = null!;
        if (string.IsNullOrWhiteSpace(text))
            return false;
        var parts = text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2)
            return false;

        var modifiers = ModifierKeys.None;
        foreach (var p in parts[..^1])
        {
            switch (p.ToLowerInvariant())
            {
                case "ctrl" or "control": modifiers |= ModifierKeys.Control; break;
                case "alt": modifiers |= ModifierKeys.Alt; break;
                case "shift": modifiers |= ModifierKeys.Shift; break;
                case "win" or "windows": modifiers |= ModifierKeys.Windows; break;
                default: return false;
            }
        }

        var keyText = parts[^1];
        if (keyText.Length == 1 && char.IsDigit(keyText[0]))
            keyText = "D" + keyText; // «1» → Key.D1
        if (!Enum.TryParse<Key>(keyText, ignoreCase: true, out var key) || !IsAcceptable(modifiers, key))
            return false;
        hotkey = new Hotkey(modifiers, key);
        return true;
    }

    private static string KeyName(Key key) => key switch
    {
        >= Key.D0 and <= Key.D9 => ((int)(key - Key.D0)).ToString(),
        _ => key.ToString()
    };
}
