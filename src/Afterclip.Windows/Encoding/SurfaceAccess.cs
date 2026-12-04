using System.Runtime.InteropServices;
using Windows.Graphics.DirectX.Direct3D11;
using Vortice.Direct3D11;

namespace Afterclip.Windows.Encoding;

internal static class SurfaceAccess
{
    private static readonly Guid AccessId = new("a9b3d012-3df2-4ee3-b8d1-8695f457d3c1");
    private static readonly Guid TextureId = typeof(ID3D11Texture2D).GUID;

    public static unsafe ID3D11Texture2D Open(IDirect3DSurface surface)
    {
        using var inspectable = WinRT.MarshalInterface<IDirect3DSurface>.CreateMarshaler(surface);
        Guid iid = AccessId;
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(inspectable.ThisPtr, in iid, out nint access));
        try
        {
            var get = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(nint**)access)[3];
            iid = TextureId;
            nint texture;
            Marshal.ThrowExceptionForHR(get(access, &iid, &texture));
            return new ID3D11Texture2D(texture);
        }
        finally
        {
            Marshal.Release(access);
        }
    }
}
