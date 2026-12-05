using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.ApplicationModel;
using Windows.Graphics.Capture;
using Windows.Security.Authorization.AppCapabilityAccess;

namespace Afterclip.App;

internal static class BorderlessCapture
{
    public static bool HasPackageIdentity()
    {
        try
        {
            _ = Package.Current.Id;
            return true;
        }
        catch (Exception error) when (error is InvalidOperationException or COMException)
        {
            return false;
        }
    }

    public static async Task<string?> RequestAsync()
    {
        if (!HasPackageIdentity())
            return "Install the packaged build to allow borderless capture.";
        try
        {
            var access = await GraphicsCaptureAccess.RequestAccessAsync(GraphicsCaptureAccessKind.Borderless);
            return access == AppCapabilityAccessStatus.Allowed ? null
                : "Windows capture borders remain visible until borderless capture is allowed.";
        }
        catch (Exception error) when (error is UnauthorizedAccessException or InvalidOperationException or COMException)
        {
            return "Windows could not grant borderless capture access.";
        }
    }
}
