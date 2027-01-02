using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace DeskHub;

internal static unsafe class DesktopToast
{
    [DllImport("DeskHub.Panel.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern void DesktopToastSetCallback(delegate* unmanaged[Cdecl]<IntPtr, void> callback);

    [DllImport("DeskHub.Panel.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    static extern int DesktopToastShow(
        string aumid,
        string? tag,
        string? group,
        string title,
        string body,
        string payload,
        int silent);

    [DllImport("DeskHub.Panel.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern void DesktopToastShutdown();

    internal static event Action<string>? Activated;

    static int initialized;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnNativeActivated(IntPtr payloadPtr)
    {
        try
        {
            string payload = payloadPtr != IntPtr.Zero
                ? Marshal.PtrToStringUni(payloadPtr) ?? ""
                : "";
            Activated?.Invoke(payload);
        }
        catch { }
    }

    internal static void Initialize()
    {
        if (Interlocked.Exchange(ref initialized, 1) != 0) return;
        try
        {
            DesktopToastSetCallback(&OnNativeActivated);
        }
        catch
        {
            Interlocked.Exchange(ref initialized, 0);
        }
    }

    internal static bool Show(
        string id,
        string title,
        string body,
        string payload,
        string? group = null,
        bool silent = false)
    {
        try
        {
            if (Volatile.Read(ref initialized) == 0) Initialize();
            int rc = DesktopToastShow(
                Program.AppUserModelId,
                id,
                group,
                title,
                body,
                payload,
                silent ? 1 : 0);
            return rc == 0;
        }
        catch
        {
            return false;
        }
    }

    internal static void Shutdown()
    {
        if (Interlocked.Exchange(ref initialized, 0) == 0) return;
        try
        {
            DesktopToastShutdown();
        }
        catch { }
    }
}
