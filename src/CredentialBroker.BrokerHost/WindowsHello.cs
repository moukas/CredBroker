using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace CredentialBroker.BrokerHost;

// Desktop WinRT ABI from userconsentverifierinterop.h, windows.security.credentials.ui.h
// and asyncinfo.h. Keep the cross-platform broker free of a Windows-only target framework.
[SupportedOSPlatform("windows")]
internal static class WindowsHello
{
    [ComImport, Guid("39e050c3-4e74-441a-8dc0-b81104df949c"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IVerifier
    {
        void GetIids(); void GetRuntimeClassName(); void GetTrustLevel(); // IInspectable slots
        void RequestVerificationForWindowAsync(nint window, nint message, in Guid iid, out nint operation);
    }

    [ComImport, Guid("fd596ffd-2318-558f-9dbe-d21df43764a5"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IOperation
    {
        void GetIids(); void GetRuntimeClassName(); void GetTrustLevel();
        void PutCompleted(); void GetCompleted();
        void GetResults(out int result);
    }

    [ComImport, Guid("af4f3f91-564c-4ddc-b8b5-973447627c65"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IStatics
    {
        void GetIids(); void GetRuntimeClassName(); void GetTrustLevel();
        void CheckAvailabilityAsync(out nint operation);
    }

    [ComImport, Guid("ddd384f3-d818-5d83-ab4b-32119c28587c"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAvailability
    {
        void GetIids(); void GetRuntimeClassName(); void GetTrustLevel();
        void PutCompleted(); void GetCompleted();
        void GetResults(out int result);
    }

    [ComImport, Guid("00000036-0000-0000-c000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAsyncInfo
    {
        void GetIids(); void GetRuntimeClassName(); void GetTrustLevel();
        void GetId(); void GetStatus(out int status); void GetError();
        void Cancel(); void Close();
    }

    [DllImport("combase")] private static extern int RoInitialize(int type);
    [DllImport("combase")] private static extern void RoUninitialize();
    [DllImport("combase", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int WindowsCreateString(string text, int length, out nint value);
    [DllImport("combase")] private static extern int WindowsDeleteString(nint value);
    [DllImport("combase")] private static extern int RoGetActivationFactory(nint name, in Guid iid, out nint factory);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowExW(int exStyle, string type, string title, int style, int x, int y,
        int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32")] private static extern bool DestroyWindow(nint window);
    [DllImport("user32")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32")] private static extern bool PeekMessageW(nint msg, nint window, uint min, uint max, uint remove);
    [DllImport("user32")] private static extern nint DispatchMessageW(nint msg);

    internal static Task<bool> VerifyAsync(string message, CancellationToken ct) =>
        Task.Factory.StartNew(() => Verify(message, ct), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    internal static Task<bool> IsAvailableAsync(CancellationToken ct) =>
        Task.Factory.StartNew(() => Verify(null, ct), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static bool Verify(string? message, CancellationToken ct)
    {
        const string name = "Windows.Security.Credentials.UI.UserConsentVerifier";
        Marshal.ThrowExceptionForHR(RoInitialize(1)); // dedicated MTA thread
        nint owner = 0, className = 0, prompt = 0, factory = 0, operation = 0, msg = 0;
        object? verifier = null, result = null;
        try
        {
            Marshal.ThrowExceptionForHR(WindowsCreateString(name, name.Length, out className));
            Marshal.ThrowExceptionForHR(RoGetActivationFactory(className, typeof(IVerifier).GUID, out factory));
            verifier = Marshal.GetObjectForIUnknown(factory);
            if (message == null)
                ((IStatics)verifier).CheckAvailabilityAsync(out operation);
            else
            {
                Marshal.ThrowExceptionForHR(WindowsCreateString(message, message.Length, out prompt));
                owner = CreateWindowExW(0, "STATIC", "Credential Broker", 0x10c00000,
                    50, 50, 320, 52, 0, 0, 0, 0);
                if (owner == 0) throw new InvalidOperationException("No interactive window.");
                SetForegroundWindow(owner);
                ((IVerifier)verifier).RequestVerificationForWindowAsync(owner, prompt, typeof(IOperation).GUID, out operation);
            }
            result = Marshal.GetObjectForIUnknown(operation);
            var info = (IAsyncInfo)result;
            msg = Marshal.AllocHGlobal(64);
            try
            {
                while (true)
                {
                    if (ct.IsCancellationRequested) { info.Cancel(); return false; }
                    info.GetStatus(out var status);
                    if (status != 0)
                    {
                        if (status != 1) return false;
                        int decision;
                        if (message == null) ((IAvailability)result).GetResults(out decision);
                        else ((IOperation)result).GetResults(out decision);
                        return decision == 0; // UserConsentVerificationResult.Verified
                    }
                    while (PeekMessageW(msg, 0, 0, 0, 1)) DispatchMessageW(msg);
                    Thread.Sleep(50);
                }
            }
            finally { info.Close(); }
        }
        finally
        {
            if (msg != 0) Marshal.FreeHGlobal(msg);
            if (result != null) Marshal.ReleaseComObject(result);
            if (operation != 0) Marshal.Release(operation);
            if (owner != 0) DestroyWindow(owner);
            if (verifier != null) Marshal.ReleaseComObject(verifier);
            if (factory != 0) Marshal.Release(factory);
            if (prompt != 0) WindowsDeleteString(prompt);
            if (className != 0) WindowsDeleteString(className);
            RoUninitialize();
        }
    }
}
