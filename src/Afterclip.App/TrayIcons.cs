using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace Afterclip.App;

internal static class TrayIcons
{
    public static Icon CreateArmed()
    {
        using var bitmap = new Bitmap(32, 32);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.DrawIcon(SystemIcons.Application, new Rectangle(0, 0, 30, 30));
        using var outline = new SolidBrush(Color.FromArgb(255, 20, 36, 27));
        using var green = new SolidBrush(Color.FromArgb(255, 67, 224, 112));
        graphics.FillEllipse(outline, 16, 16, 16, 16);
        graphics.FillEllipse(green, 18, 18, 12, 12);

        nint handle = bitmap.GetHicon();
        try
        {
            using var icon = Icon.FromHandle(handle);
            return (Icon)icon.Clone();
        }
        finally { DestroyIcon(handle); }
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint icon);
}
