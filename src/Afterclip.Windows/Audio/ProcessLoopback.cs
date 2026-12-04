using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace Afterclip.Windows.Audio;

internal static class ProcessLoopback
{
    private const string Endpoint = @"VAD\Process_Loopback";

    private static unsafe (nint Operation, Task<AudioClient> Completion) Begin(int processId)
    {
        var parameters = new ActivationParameters { Type = 1, ProcessId = (uint)processId };
        var variant = new BlobVariant { Type = 65, Size = (uint)sizeof(ActivationParameters), Data = (nint)(&parameters) };
        var callback = new CompletionHandler();
        var iid = typeof(IAudioClient).GUID;
        Marshal.ThrowExceptionForHR(ActivateAudioInterfaceAsync(Endpoint, in iid, in variant, callback, out nint operation));
        return (operation, callback.Completion.Task);
    }

    public static async Task<AudioClient> OpenAsync(int processId)
    {
        var (operation, completion) = Begin(processId);
        try { return await completion.ConfigureAwait(false); }
        finally { Marshal.Release(operation); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ActivationParameters
    {
        public uint Type;
        public uint ProcessId;
        public uint Mode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BlobVariant
    {
        public ushort Type, Reserved1, Reserved2, Reserved3;
        public uint Size;
        public nint Data;
    }

    [ComImport, Guid("72a22d78-cde4-431d-b8cc-843a71199b6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivationOperation
    {
        [PreserveSig] int GetActivateResult(out int result, [MarshalAs(UnmanagedType.IUnknown)] out object client);
    }

    [ComImport, Guid("41d949ab-9862-444a-80f6-c261334da5eb"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivationCompletion
    {
        [PreserveSig] int ActivateCompleted(IActivationOperation operation);
    }

    [ComImport, Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAgileObject;

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class CompletionHandler : IActivationCompletion, IAgileObject
    {
        public TaskCompletionSource<AudioClient> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int ActivateCompleted(IActivationOperation operation)
        {
            try
            {
                Marshal.ThrowExceptionForHR(operation.GetActivateResult(out int result, out object client));
                Marshal.ThrowExceptionForHR(result);
                Completion.TrySetResult(new AudioClient((IAudioClient)client));
            }
            catch (Exception error)
            {
                Completion.TrySetException(error);
            }
            return 0;
        }
    }

    [DllImport("mmdevapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int ActivateAudioInterfaceAsync(string id, in Guid iid, in BlobVariant activation,
        [MarshalAs(UnmanagedType.Interface)] IActivationCompletion callback, out nint operation);
}
