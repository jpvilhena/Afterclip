using System;
using System.Runtime.InteropServices;
using Forms = System.Windows.Forms;

namespace Afterclip.App;

internal sealed class TrayMenu : IDisposable
{
    private readonly MenuWindow owner = new();

    public int Show(bool active, bool canArm, bool canSave)
    {
        nint menu = CreatePopupMenu();
        if (menu == 0)
            return 0;

        try
        {
            AppendMenu(menu, 0, 1, "Settings");
            AppendMenu(menu, canArm ? 0u : 1u, 2, active ? "Disarm" : "Arm");
            AppendMenu(menu, canSave ? 0u : 1u, 3, "Save replay");
            AppendMenu(menu, 0x800, 0, null);
            AppendMenu(menu, 0, 4, "Exit");

            var cursor = Forms.Cursor.Position;
            SetForegroundWindow(owner.Handle);
            return TrackPopupMenuEx(menu, 0x102, cursor.X, cursor.Y, owner.Handle, 0);
        }
        finally
        {
            PostMessage(owner.Handle, 0, 0, 0);
            DestroyMenu(menu);
        }
    }

    public void Dispose() => owner.DestroyHandle();

    private sealed class MenuWindow : Forms.NativeWindow
    {
        public MenuWindow() => CreateHandle(new Forms.CreateParams
        {
            Style = unchecked((int)0x80000000),
            ExStyle = 0x80
        });
    }

    [DllImport("user32.dll")]
    private static extern nint CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenu(nint menu, uint flags, nuint id, string? text);

    [DllImport("user32.dll")]
    private static extern int TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint owner, nint parameters);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint window);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(nint menu);
}
