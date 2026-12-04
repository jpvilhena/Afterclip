using System.Runtime.InteropServices;
using Vortice.MediaFoundation;

namespace Afterclip.Windows.Encoding;

internal static class MfEncoderActivation
{
    public static IMFActivate? Find(Guid category, uint flags, RegisterTypeInfo input, RegisterTypeInfo output)
    {
        MediaFactory.MFTEnumEx(category, flags, input, output, out nint entries, out uint count);
        try
        {
            for (int index = 1; index < count; index++)
                Marshal.Release(Marshal.ReadIntPtr(entries, index * IntPtr.Size));

            return count == 0 ? null : new IMFActivate(Marshal.ReadIntPtr(entries));
        }
        finally
        {
            Marshal.FreeCoTaskMem(entries);
        }
    }
}
