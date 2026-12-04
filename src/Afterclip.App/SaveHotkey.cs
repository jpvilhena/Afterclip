using System.Windows.Input;

namespace Afterclip.App;

internal readonly record struct SaveHotkey(Key Key, ModifierKeys Modifiers)
{
    public static SaveHotkey Default => new(Key.F10, ModifierKeys.Control | ModifierKeys.Shift);

    internal uint NativeModifiers =>
        (Modifiers.HasFlag(ModifierKeys.Alt) ? 1u : 0u) |
        (Modifiers.HasFlag(ModifierKeys.Control) ? 2u : 0u) |
        (Modifiers.HasFlag(ModifierKeys.Shift) ? 4u : 0u) |
        (Modifiers.HasFlag(ModifierKeys.Windows) ? 8u : 0u);

    public override string ToString() =>
        (Modifiers.HasFlag(ModifierKeys.Control) ? "Ctrl+" : "") +
        (Modifiers.HasFlag(ModifierKeys.Shift) ? "Shift+" : "") +
        (Modifiers.HasFlag(ModifierKeys.Alt) ? "Alt+" : "") +
        (Modifiers.HasFlag(ModifierKeys.Windows) ? "Win+" : "") +
        new KeyConverter().ConvertToInvariantString(Key);

    public static ModifierKeys ModifierFor(Key key) => key switch
    {
        Key.LeftCtrl or Key.RightCtrl => ModifierKeys.Control,
        Key.LeftShift or Key.RightShift => ModifierKeys.Shift,
        Key.LeftAlt or Key.RightAlt => ModifierKeys.Alt,
        Key.LWin or Key.RWin => ModifierKeys.Windows,
        _ => ModifierKeys.None
    };
}
