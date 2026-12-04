using System.Runtime.InteropServices;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX.Direct3D11;

namespace Afterclip.Windows.Capture;

internal static class GraphicsInterop
{
    private static readonly Guid CaptureInterop = new("3628e81b-3cac-4c60-b7f4-23ce0e0c3356");
    private static readonly Guid CaptureItem = new("79c3f95b-31f7-4ec2-a464-632ef5d30760");
    private static readonly Guid DxgiDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");

    public static unsafe GraphicsCaptureItem CreateItem(CaptureSource source)
    {
        const string className = "Windows.Graphics.Capture.GraphicsCaptureItem";
        Marshal.ThrowExceptionForHR(WindowsCreateString(className, className.Length, out nint name));
        nint interop = 0;
        nint item = 0;
        try
        {
            Marshal.ThrowExceptionForHR(RoGetActivationFactory(name, CaptureInterop, out interop));
            var methods = *(nint**)interop;
            int slot = source.Mode == CaptureMode.Application ? 3 : 4;
            var create = (delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)methods[slot];
            var iid = CaptureItem;
            Marshal.ThrowExceptionForHR(create(interop, source.Handle, &iid, &item));
            return WinRT.MarshalInterface<GraphicsCaptureItem>.FromAbi(item);
        }
        finally
        {
            Release(item);
            Release(interop);
            WindowsDeleteString(name);
        }
    }

    public static IDirect3DDevice CreateDevice()
    {
        const uint bgraSupport = 0x20;
        const int hardware = 1;
        Marshal.ThrowExceptionForHR(D3D11CreateDevice(0, hardware, 0, bgraSupport, 0, 0, 7,
            out nint device, out _, 0));
        nint dxgi = 0;
        nint inspectable = 0;
        try
        {
            Guid iid = DxgiDevice;
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(device, in iid, out dxgi));
            Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi, out inspectable));
            return WinRT.MarshalInterface<IDirect3DDevice>.FromAbi(inspectable);
        }
        finally
        {
            Release(inspectable);
            Release(dxgi);
            Release(device);
        }
    }

    private static void Release(nint value)
    {
        if (value != 0)
            Marshal.Release(value);
    }

    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string source, int length, out nint handle);

    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(nint handle);

    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(nint classId, in Guid iid, out nint factory);

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(nint adapter, int driver, nint software, uint flags,
        nint levels, uint levelCount, uint sdkVersion, out nint device, out int chosenLevel, nint context);

    [DllImport("d3d11.dll")]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint device, out nint inspectable);
}
