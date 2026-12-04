using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Afterclip.Windows.Capture;

public enum CaptureMode { Display, Application }

public sealed record CaptureSource(CaptureMode Mode, nint Handle, string Label, string ClipName,
    string Identity, int ProcessId = 0, bool Primary = false)
{
    public override string ToString() => Label;
}

public static class CaptureSources
{
    public static IReadOnlyList<CaptureSource> List(CaptureMode mode) =>
        mode == CaptureMode.Display ? Displays() : Windows();

    private static IReadOnlyList<CaptureSource> Displays()
    {
        var sources = new List<CaptureSource>();
        EnumDisplayMonitors(0, 0, (monitor, _, _, _) =>
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                bool primary = (info.Flags & 1) != 0;
                string dimensions = $"{info.Monitor.Right - info.Monitor.Left} × {info.Monitor.Bottom - info.Monitor.Top}";
                string label = primary ? $"Primary display · {dimensions}" : $"{info.Device} · {dimensions}";
                sources.Add(new CaptureSource(CaptureMode.Display, monitor, label, "Desktop", info.Device, Primary: primary));
            }

            return true;
        }, 0);
        return sources.OrderByDescending(source => source.Primary).ToArray();
    }

    private static IReadOnlyList<CaptureSource> Windows()
    {
        var sources = new List<CaptureSource>();
        var title = new StringBuilder(512);
        EnumWindows((window, _) =>
        {
            if (!IsWindowVisible(window) || GetWindow(window, 4) != 0 ||
                (DwmGetWindowAttribute(window, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0) ||
                GetWindowText(window, title, title.Capacity) == 0)
                return true;

            GetWindowThreadProcessId(window, out int processId);
            if (processId == 0 || processId == Environment.ProcessId)
                return true;

            try
            {
                using var process = Process.GetProcessById(processId);
                string name = process.ProcessName;
                string path = name;
                try
                {
                    string? executable = process.MainModule?.FileName;
                    if (executable != null)
                    {
                        path = executable;
                        string? description = FileVersionInfo.GetVersionInfo(executable).FileDescription;
                        if (!string.IsNullOrWhiteSpace(description))
                            name = description;
                    }
                }
                catch (System.ComponentModel.Win32Exception)
                {
                    // Elevated applications may expose only their process name.
                }

                sources.Add(new CaptureSource(CaptureMode.Application, window, $"{name} · {title}",
                    name, $"{path}|{title}", processId));
            }
            catch (ArgumentException)
            {
                // The process exited during enumeration.
            }
            catch (InvalidOperationException)
            {
                // The process exited while querying its metadata.
            }

            return true;
        }, 0);
        return sources.OrderBy(source => source.Label, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public static bool IsAvailable(CaptureSource source)
    {
        if (source.Mode == CaptureMode.Display)
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            return GetMonitorInfo(source.Handle, ref info) && info.Device == source.Identity;
        }

        GetWindowThreadProcessId(source.Handle, out int processId);
        return processId == source.ProcessId && IsWindowVisible(source.Handle) && !IsIconic(source.Handle)
            && (DwmGetWindowAttribute(source.Handle, 14, out int cloaked, sizeof(int)) != 0 || cloaked == 0);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rectangle
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int Size;
        public Rectangle Monitor, Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string Device;
    }

    private delegate bool MonitorCallback(nint monitor, nint dc, nint rectangle, nint data);
    private delegate bool WindowCallback(nint window, nint data);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(nint dc, nint clip, MonitorCallback callback, nint data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(WindowCallback callback, nint data);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint window);

    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint window, uint command);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint window, StringBuilder title, int maxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out int processId);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);
}
