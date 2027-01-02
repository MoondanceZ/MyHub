using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace DeskHub.Mobile;

/// <summary>
/// Full RustDesk / ToDesk / TailRemote-grade Windows SYSTEM service &amp; interactive session worker
/// for DeskHub remote desktop:
///   - --install-rd-service  : copies binaries to hardened C:\Program Files\DeskHubService, installs &amp; starts LocalSystem service
///   - --uninstall-rd-service: stops &amp; deletes service and removes protected directory
///   - --rd-service          : Session 0 SYSTEM SCM service that spawns --rd-worker in active console session + handles SendSAS
///   - --rd-worker           : Interactive-session SYSTEM worker hosting capture + input Named Pipes (cross-desktop Winlogon/UAC capable)
/// </summary>
internal static class PrivilegedRemoteService
{
    const uint SC_MANAGER_ALL_ACCESS = 0xF003F;
    const uint SERVICE_ALL_ACCESS = 0xF01FF;
    const uint SERVICE_WIN32_OWN_PROCESS = 0x00000010;
    const uint SERVICE_AUTO_START = 0x00000002;
    const uint SERVICE_DEMAND_START = 0x00000003;
    const uint SERVICE_NO_CHANGE = 0xFFFFFFFF;
    const uint SERVICE_ERROR_NORMAL = 0x00000001;
    const uint SERVICE_CONTROL_STOP = 0x00000001;
    const uint SERVICE_CONTROL_INTERROGATE = 0x00000004;
    const uint SERVICE_CONTROL_SHUTDOWN = 0x00000005;
    const uint SERVICE_CONTROL_SESSIONCHANGE = 0x0000000E;
    const uint SERVICE_STOPPED = 0x00000001;
    const uint SERVICE_START_PENDING = 0x00000002;
    const uint SERVICE_STOP_PENDING = 0x00000003;
    const uint SERVICE_RUNNING = 0x00000004;
    const uint SERVICE_ACCEPT_STOP = 0x00000001;
    const uint SERVICE_ACCEPT_SHUTDOWN = 0x00000004;
    const uint SERVICE_ACCEPT_SESSIONCHANGE = 0x00000080;
    const uint SERVICE_CONFIG_DESCRIPTION = 1;
    const uint SERVICE_CONFIG_FAILURE_ACTIONS = 2;
    const uint SC_ACTION_RESTART = 1;
    const uint TOKEN_ALL_ACCESS = 0xF01FF;
    const uint TOKEN_DUPLICATE = 0x0002;
    const uint TOKEN_QUERY = 0x0008;
    const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
    const uint MAXIMUM_ALLOWED = 0x02000000;
    const uint SE_PRIVILEGE_ENABLED = 0x00000002;
    const int SecurityIdentification = 1;
    const int TokenPrimary = 1;
    const int TokenSessionId = 12;
    const uint CREATE_NO_WINDOW = 0x08000000;
    const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    const uint WAIT_OBJECT_0 = 0;
    const uint WAIT_TIMEOUT = 258;
    const uint EVENT_MODIFY_STATE = 0x0002;
    const uint SDDL_REVISION_1 = 1;
    const uint DACL_SECURITY_INFORMATION = 0x00000004;
    const uint PROTECTED_DACL_SECURITY_INFORMATION = 0x80000000;
    const uint SE_FILE_OBJECT = 1;

    [StructLayout(LayoutKind.Sequential)]
    struct SERVICE_TABLE_ENTRYW
    {
        public nint lpServiceName;
        public nint lpServiceProc;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SERVICE_DESCRIPTIONW
    {
        public string lpDescription;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SC_ACTION
    {
        public uint Type;
        public uint Delay;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SERVICE_FAILURE_ACTIONSW
    {
        public uint dwResetPeriod;
        public nint lpRebootMsg;
        public nint lpCommand;
        public uint cActions;
        public nint lpsaActions;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct LUID { public uint LowPart; public int HighPart; }

    [StructLayout(LayoutKind.Sequential)]
    struct TOKEN_PRIVILEGES
    {
        public uint PrivilegeCount;
        public LUID Luid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct STARTUPINFOW
    {
        public int cb;
        public nint lpReserved;
        public string? lpDesktop;
        public nint lpTitle;
        public uint dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public ushort wShowWindow, cbReserved2;
        public nint lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_INFORMATION
    {
        public nint hProcess;
        public nint hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint OpenSCManagerW(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint OpenServiceW(nint hSCManager, string lpServiceName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint CreateServiceW(
        nint hSCManager, string lpServiceName, string lpDisplayName, uint dwDesiredAccess,
        uint dwServiceType, uint dwStartType, uint dwErrorControl, string lpBinaryPathName,
        string? lpLoadOrderGroup, nint lpdwTagId, string? lpDependencies, string? lpServiceStartName, string? lpPassword);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool ChangeServiceConfigW(
        nint hService, uint dwServiceType, uint dwStartType, uint dwErrorControl, string lpBinaryPathName,
        string? lpLoadOrderGroup, nint lpdwTagId, string? lpDependencies, string? lpServiceStartName,
        string? lpPassword, string? lpDisplayName);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool ChangeServiceConfig2W(nint hService, uint dwInfoLevel, nint lpInfo);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool StartServiceW(nint hService, uint dwNumServiceArgs, nint lpServiceArgVectors);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool ControlService(nint hService, uint dwControl, out SERVICE_STATUS lpServiceStatus);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool QueryServiceStatus(nint hService, out SERVICE_STATUS lpServiceStatus);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool DeleteService(nint hService);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool CloseServiceHandle(nint hSCObject);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool StartServiceCtrlDispatcherW(SERVICE_TABLE_ENTRYW[] lpServiceStartTable);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint RegisterServiceCtrlHandlerExW(string lpServiceName, nint lpHandlerProc, nint lpContext);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool SetServiceStatus(nint hServiceStatus, ref SERVICE_STATUS lpServiceStatus);

    [DllImport("kernel32.dll")]
    static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", SetLastError = true)]
    static extern bool WTSQueryUserToken(uint sessionId, out nint phToken);

    [DllImport("kernel32.dll")]
    static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint WaitForSingleObject(nint hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool TerminateProcess(nint hProcess, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetExitCodeProcess(nint hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(nint hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern nint LocalFree(nint hMem);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool OpenProcessToken(nint processHandle, uint desiredAccess, out nint tokenHandle);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool LookupPrivilegeValueW(string? lpSystemName, string lpName, out LUID lpLuid);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool AdjustTokenPrivileges(nint tokenHandle, [MarshalAs(UnmanagedType.Bool)] bool disableAllPrivileges,
        ref TOKEN_PRIVILEGES newState, uint bufferLength, nint previousState, nint returnLength);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool DuplicateTokenEx(nint hExistingToken, uint dwDesiredAccess, nint lpTokenAttributes,
        int impersonationLevel, int tokenType, out nint phNewToken);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool SetTokenInformation(nint tokenHandle, int tokenInformationClass, ref uint tokenInformation, uint tokenInformationLength);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcessAsUserW(
        nint hToken, string? lpApplicationName, string lpCommandLine, nint lpProcessAttributes, nint lpThreadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles, uint dwCreationFlags, nint lpEnvironment,
        string? lpCurrentDirectory, ref STARTUPINFOW lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string sddl, uint revision, out nint sd, out uint sdSize);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool GetSecurityDescriptorDacl(nint pSecurityDescriptor, out bool bDaclPresent, out nint pDacl, out bool bDaclDefaulted);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint SetNamedSecurityInfoW(
        string pObjectName, uint objectType, uint securityInfo, nint psidOwner, nint psidGroup, nint pDacl, nint pSacl);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint LoadLibraryW(string lpLibFileName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    static extern nint GetProcAddress(nint hModule, string procName);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate void SendSasDelegate([MarshalAs(UnmanagedType.Bool)] bool asUser);

    // ===== CLI Dispatch =====

    internal static bool TryHandleCliArgs(string[] args, out int exitCode)
    {
        exitCode = 0;
        if (args.Contains("--rd-service"))
        {
            string? ownerSid = ReadArg(args, "--owner-sid");
            exitCode = RunServiceMain(ownerSid);
            return true;
        }
        if (args.Contains("--rd-worker"))
        {
            string? ownerSid = ReadArg(args, "--owner-sid");
            uint.TryParse(ReadArg(args, "--session"), out uint sessId);
            int.TryParse(ReadArg(args, "--parent-pid"), out int parentPid);
            exitCode = RunInteractiveWorker(sessId, parentPid, ownerSid);
            return true;
        }
        if (args.Contains("--install-rd-service"))
        {
            string sourceDir = ReadArg(args, "--source-dir") ?? AppContext.BaseDirectory;
            string? ownerSid = ReadArg(args, "--owner-sid");
            string version = ReadArg(args, "--version") ?? "";
            exitCode = InstallService(sourceDir, ownerSid, version);
            return true;
        }
        if (args.Contains("--uninstall-rd-service"))
        {
            exitCode = UninstallService();
            return true;
        }
        if (args.Contains("--stop-rd-service"))
        {
            exitCode = StopAndDisableAutoStartService();
            return true;
        }
        return false;
    }

    static string? ReadArg(string[] args, string flag)
    {
        for (int i = 0; i + 1 < args.Length; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.Ordinal))
                return args[i + 1];
        }
        return null;
    }

    // ===== Install & Uninstall (Elevated Admin via UAC) =====

    internal static int InstallService(string sourceDir, string? ownerSid, string version)
    {
        if (!PrivilegedRemoteProtocol.IsCurrentProcessElevated()) return 5;
        string cleanSrc = Path.GetFullPath(sourceDir.Trim().Trim('"'));
        string srcExe = Path.Combine(cleanSrc, "DeskHub.exe");
        string srcPanel = Path.Combine(cleanSrc, "DeskHub.Panel.dll");
        if (!File.Exists(srcExe) || !File.Exists(srcPanel)) return 2;

        if (!PrivilegedRemoteProtocol.IsValidSid(ownerSid))
            ownerSid = PrivilegedRemoteProtocol.GetCurrentUserSid();

        // 1. Stop existing service & any old worker processes holding binaries
        StopExistingServiceAndWorkers();

        // 2. Prepare hardened C:\Program Files\DeskHubService directory
        Directory.CreateDirectory(PrivilegedRemoteProtocol.InstallDir);
        ApplyHardenedDirectoryAcl(PrivilegedRemoteProtocol.InstallDir);

        string dstExe = Path.Combine(PrivilegedRemoteProtocol.InstallDir, PrivilegedRemoteProtocol.ServiceExeName);
        string dstPanel = Path.Combine(PrivilegedRemoteProtocol.InstallDir, "DeskHub.Panel.dll");
        CopyWithRetry(srcExe, dstExe);
        CopyWithRetry(srcPanel, dstPanel);

        File.WriteAllText(
            Path.Combine(PrivilegedRemoteProtocol.InstallDir, PrivilegedRemoteProtocol.VersionFileName),
            (version ?? "").Trim(),
            Encoding.UTF8);
        if (PrivilegedRemoteProtocol.IsValidSid(ownerSid))
        {
            File.WriteAllText(
                Path.Combine(PrivilegedRemoteProtocol.InstallDir, PrivilegedRemoteProtocol.OwnerSidFileName),
                ownerSid!.Trim(),
                Encoding.UTF8);
        }

        // 3. Enable SoftwareSASGeneration policy so SendSAS(FALSE) works for remote Ctrl+Alt+Del
        EnsureSoftwareSasEnabled();

        // 4. Register or update DeskHubRemoteService (LocalSystem, AutoStart) and start it
        string binPath = PrivilegedRemoteProtocol.IsValidSid(ownerSid)
            ? $"\"{dstExe}\" --rd-service --owner-sid {ownerSid!.Trim()}"
            : $"\"{dstExe}\" --rd-service";

        nint scm = OpenSCManagerW(null, null, SC_MANAGER_ALL_ACCESS);
        if (scm == 0) return Marshal.GetLastWin32Error();
        try
        {
            nint svc = OpenServiceW(scm, PrivilegedRemoteProtocol.ServiceName, SERVICE_ALL_ACCESS);
            if (svc == 0)
            {
                svc = CreateServiceW(
                    scm,
                    PrivilegedRemoteProtocol.ServiceName,
                    PrivilegedRemoteProtocol.ServiceDisplayName,
                    SERVICE_ALL_ACCESS,
                    SERVICE_WIN32_OWN_PROCESS,
                    SERVICE_AUTO_START,
                    SERVICE_ERROR_NORMAL,
                    binPath,
                    null, 0, null, null, null);
                if (svc == 0) return Marshal.GetLastWin32Error();
            }
            else
            {
                if (!ChangeServiceConfigW(
                        svc,
                        SERVICE_WIN32_OWN_PROCESS,
                        SERVICE_AUTO_START,
                        SERVICE_ERROR_NORMAL,
                        binPath,
                        null, 0, null, null, null,
                        PrivilegedRemoteProtocol.ServiceDisplayName))
                {
                    int err = Marshal.GetLastWin32Error();
                    CloseServiceHandle(svc);
                    return err;
                }
            }

            try
            {
                ConfigureServiceMetadata(svc);
                if (!StartServiceW(svc, 0, 0))
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err != 1056) return err; // 1056 = ERROR_SERVICE_ALREADY_RUNNING
                }
                WaitServiceState(svc, SERVICE_RUNNING, 8000);
                return 0;
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    internal static int UninstallService()
    {
        if (!PrivilegedRemoteProtocol.IsCurrentProcessElevated()) return 5;
        nint scm = OpenSCManagerW(null, null, SC_MANAGER_ALL_ACCESS);
        if (scm != 0)
        {
            try
            {
                nint svc = OpenServiceW(scm, PrivilegedRemoteProtocol.ServiceName, SERVICE_ALL_ACCESS);
                if (svc != 0)
                {
                    try
                    {
                        ControlService(svc, SERVICE_CONTROL_STOP, out _);
                        WaitServiceState(svc, SERVICE_STOPPED, 8000);
                        DeleteService(svc);
                    }
                    finally { CloseServiceHandle(svc); }
                }
            }
            finally { CloseServiceHandle(scm); }
        }

        KillStrayServiceBinaries();
        try
        {
            if (Directory.Exists(PrivilegedRemoteProtocol.InstallDir))
                Directory.Delete(PrivilegedRemoteProtocol.InstallDir, recursive: true);
        }
        catch { }
        return 0;
    }

    internal static int StopAndDisableAutoStartService()
    {
        if (!PrivilegedRemoteProtocol.IsCurrentProcessElevated()) return 5;
        nint scm = OpenSCManagerW(null, null, SC_MANAGER_ALL_ACCESS);
        if (scm != 0)
        {
            try
            {
                nint svc = OpenServiceW(scm, PrivilegedRemoteProtocol.ServiceName, SERVICE_ALL_ACCESS);
                if (svc != 0)
                {
                    try
                    {
                        ControlService(svc, SERVICE_CONTROL_STOP, out _);
                        WaitServiceState(svc, SERVICE_STOPPED, 8000);
                        ChangeServiceConfigW(
                            svc,
                            SERVICE_NO_CHANGE,
                            SERVICE_DEMAND_START,
                            SERVICE_NO_CHANGE,
                            null!, null, 0, null, null, null, null!);
                    }
                    finally { CloseServiceHandle(svc); }
                }
            }
            finally { CloseServiceHandle(scm); }
        }
        KillStrayServiceBinaries();
        return 0;
    }

    static void StopExistingServiceAndWorkers()
    {
        nint scm = OpenSCManagerW(null, null, SC_MANAGER_ALL_ACCESS);
        if (scm != 0)
        {
            try
            {
                nint svc = OpenServiceW(scm, PrivilegedRemoteProtocol.ServiceName, SERVICE_ALL_ACCESS);
                if (svc != 0)
                {
                    try
                    {
                        ControlService(svc, SERVICE_CONTROL_STOP, out _);
                        WaitServiceState(svc, SERVICE_STOPPED, 8000);
                    }
                    finally { CloseServiceHandle(svc); }
                }
            }
            finally { CloseServiceHandle(scm); }
        }
        KillStrayServiceBinaries();
    }

    static void KillStrayServiceBinaries()
    {
        string svcExe = Path.Combine(PrivilegedRemoteProtocol.InstallDir, PrivilegedRemoteProtocol.ServiceExeName);
        string procName = Path.GetFileNameWithoutExtension(PrivilegedRemoteProtocol.ServiceExeName);
        int myPid = Environment.ProcessId;
        foreach (var p in Process.GetProcessesByName(procName))
        {
            try
            {
                if (p.Id == myPid) continue;
                string? path = p.MainModule?.FileName;
                if (path != null && string.Equals(Path.GetFullPath(path), Path.GetFullPath(svcExe), StringComparison.OrdinalIgnoreCase))
                {
                    p.Kill(entireProcessTree: true);
                    p.WaitForExit(2000);
                }
            }
            catch { }
            finally { p.Dispose(); }
        }
    }

    static void CopyWithRetry(string src, string dst)
    {
        for (int i = 0; i < 6; i++)
        {
            try
            {
                File.Copy(src, dst, overwrite: true);
                return;
            }
            catch when (i < 5)
            {
                Thread.Sleep(250);
            }
        }
    }

    static void ApplyHardenedDirectoryAcl(string dir)
    {
        // Protected DACL: SYSTEM=Full, Administrators=Full, Users=Read&Execute only (no standard-user write/tamper).
        const string sddl = "D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)";
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, SDDL_REVISION_1, out nint sd, out _))
            return;
        try
        {
            if (GetSecurityDescriptorDacl(sd, out bool present, out nint dacl, out _) && present && dacl != 0)
            {
                SetNamedSecurityInfoW(dir, SE_FILE_OBJECT, DACL_SECURITY_INFORMATION | PROTECTED_DACL_SECURITY_INFORMATION, 0, 0, dacl, 0);
            }
        }
        finally { LocalFree(sd); }
    }

    static void EnsureSoftwareSasEnabled()
    {
        try
        {
            using var key = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", writable: true);
            if (key == null) return;
            int cur = key.GetValue("SoftwareSASGeneration") is int v ? v : 0;
            if ((cur & 1) == 0)
                key.SetValue("SoftwareSASGeneration", cur | 1, RegistryValueKind.DWord);
        }
        catch { }
    }

    static void ConfigureServiceMetadata(nint svc)
    {
        try
        {
            var desc = new SERVICE_DESCRIPTIONW { lpDescription = PrivilegedRemoteProtocol.ServiceDescription };
            nint pDesc = Marshal.AllocHGlobal(Marshal.SizeOf<SERVICE_DESCRIPTIONW>());
            try
            {
                Marshal.StructureToPtr(desc, pDesc, false);
                ChangeServiceConfig2W(svc, SERVICE_CONFIG_DESCRIPTION, pDesc);
            }
            finally
            {
                Marshal.DestroyStructure<SERVICE_DESCRIPTIONW>(pDesc);
                Marshal.FreeHGlobal(pDesc);
            }
        }
        catch { }

        try
        {
            var actions = new SC_ACTION[]
            {
                new() { Type = SC_ACTION_RESTART, Delay = 2000 },
                new() { Type = SC_ACTION_RESTART, Delay = 5000 },
                new() { Type = SC_ACTION_RESTART, Delay = 10000 },
            };
            int elemSize = Marshal.SizeOf<SC_ACTION>();
            nint pActions = Marshal.AllocHGlobal(elemSize * actions.Length);
            nint pFail = Marshal.AllocHGlobal(Marshal.SizeOf<SERVICE_FAILURE_ACTIONSW>());
            try
            {
                for (int i = 0; i < actions.Length; i++)
                    Marshal.StructureToPtr(actions[i], pActions + i * elemSize, false);
                var fa = new SERVICE_FAILURE_ACTIONSW
                {
                    dwResetPeriod = 86400,
                    cActions = (uint)actions.Length,
                    lpsaActions = pActions,
                };
                Marshal.StructureToPtr(fa, pFail, false);
                ChangeServiceConfig2W(svc, SERVICE_CONFIG_FAILURE_ACTIONS, pFail);
            }
            finally
            {
                Marshal.FreeHGlobal(pFail);
                Marshal.FreeHGlobal(pActions);
            }
        }
        catch { }
    }

    static bool WaitServiceState(nint svc, uint targetState, int timeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (QueryServiceStatus(svc, out var st) && st.dwCurrentState == targetState)
                return true;
            Thread.Sleep(120);
        }
        return false;
    }

    // ===== Session 0 Windows SCM Service (--rd-service) =====

    static nint svcStatusHandle;
    static SERVICE_STATUS svcStatus;
    static ManualResetEventSlim? svcStopEvent;
    static AutoResetEvent? svcWakeEvent;
    static string? svcOwnerSid;

    static unsafe int RunServiceMain(string? ownerSid)
    {
        svcOwnerSid = ResolveOwnerSidForService(ownerSid);
        svcStopEvent = new ManualResetEventSlim(false);
        svcWakeEvent = new AutoResetEvent(false);

        nint namePtr = Marshal.StringToHGlobalUni(PrivilegedRemoteProtocol.ServiceName);
        try
        {
            delegate* unmanaged[Stdcall]<uint, nint, void> mainPtr = &ServiceMainNative;
            var table = new SERVICE_TABLE_ENTRYW[]
            {
                new() { lpServiceName = namePtr, lpServiceProc = (nint)mainPtr },
                new() { lpServiceName = 0, lpServiceProc = 0 },
            };
            if (!StartServiceCtrlDispatcherW(table))
                return Marshal.GetLastWin32Error();
            return 0;
        }
        finally
        {
            Marshal.FreeHGlobal(namePtr);
            svcWakeEvent?.Dispose();
            svcStopEvent?.Dispose();
        }
    }

    static string? ResolveOwnerSidForService(string? cliSid)
    {
        if (PrivilegedRemoteProtocol.IsValidSid(cliSid)) return cliSid!.Trim();
        try
        {
            string sidFile = Path.Combine(PrivilegedRemoteProtocol.InstallDir, PrivilegedRemoteProtocol.OwnerSidFileName);
            if (File.Exists(sidFile))
            {
                string raw = File.ReadAllText(sidFile, Encoding.UTF8).Trim();
                if (PrivilegedRemoteProtocol.IsValidSid(raw)) return raw;
            }
        }
        catch { }
        return null;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static unsafe void ServiceMainNative(uint argc, nint argv)
    {
        delegate* unmanaged[Stdcall]<uint, uint, nint, nint, uint> handlerPtr = &ServiceCtrlHandlerExNative;
        svcStatusHandle = RegisterServiceCtrlHandlerExW(PrivilegedRemoteProtocol.ServiceName, (nint)handlerPtr, 0);
        if (svcStatusHandle == 0) return;

        ReportServiceState(SERVICE_START_PENDING, 0, 3000);
        ReportServiceState(SERVICE_RUNNING, SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_SHUTDOWN | SERVICE_ACCEPT_SESSIONCHANGE, 0);

        try
        {
            RunServiceSupervisorLoop();
        }
        catch { }
        finally
        {
            ReportServiceState(SERVICE_STOPPED, 0, 0);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    static uint ServiceCtrlHandlerExNative(uint control, uint eventType, nint eventData, nint context)
    {
        switch (control)
        {
            case SERVICE_CONTROL_STOP:
            case SERVICE_CONTROL_SHUTDOWN:
                ReportServiceState(SERVICE_STOP_PENDING, 0, 5000);
                svcStopEvent?.Set();
                svcWakeEvent?.Set();
                return 0;
            case SERVICE_CONTROL_SESSIONCHANGE:
                svcWakeEvent?.Set();
                return 0;
            case SERVICE_CONTROL_INTERROGATE:
                return 0;
            default:
                return 120; // ERROR_CALL_NOT_IMPLEMENTED
        }
    }

    static void ReportServiceState(uint state, uint accepted, uint waitHint)
    {
        if (svcStatusHandle == 0) return;
        svcStatus = new SERVICE_STATUS
        {
            dwServiceType = SERVICE_WIN32_OWN_PROCESS,
            dwCurrentState = state,
            dwControlsAccepted = accepted,
            dwWin32ExitCode = 0,
            dwServiceSpecificExitCode = 0,
            dwCheckPoint = 0,
            dwWaitHint = waitHint,
        };
        SetServiceStatus(svcStatusHandle, ref svcStatus);
    }

    static string? ResolveSessionUserSid(uint sessionId)
    {
        if (sessionId == uint.MaxValue) return null;
        if (!WTSQueryUserToken(sessionId, out nint userToken) || userToken == 0)
            return null;
        try
        {
            string? sid = PrivilegedRemoteProtocol.GetTokenUserSid(userToken);
            return PrivilegedRemoteProtocol.IsValidSid(sid) ? sid!.Trim() : null;
        }
        finally
        {
            CloseHandle(userToken);
        }
    }

    static void RunServiceSupervisorLoop()
    {
        // Ensure SoftwareSASGeneration policy allows SYSTEM SendSAS(FALSE) even when installed directly by MSI.
        EnsureSoftwareSasEnabled();

        // Only SYSTEM worker & Administrators need to signal Global\DeskHub.SendSAS.
        string sasSddl = PrivilegedRemoteProtocol.BuildEventSddl(null);
        nint sasEvent = PrivilegedRemoteProtocol.CreateSecureEvent(PrivilegedRemoteProtocol.SasEventName, sasSddl);

        Thread? sasThread = null;
        if (sasEvent != 0)
        {
            sasThread = new Thread(() =>
            {
                while (svcStopEvent != null && !svcStopEvent.IsSet)
                {
                    uint wait = WaitForSingleObject(sasEvent, 500);
                    if (wait == WAIT_OBJECT_0 && !svcStopEvent.IsSet)
                        InvokeSendSas();
                }
            })
            {
                IsBackground = true,
                Name = "DeskHub.SasListener",
            };
            sasThread.Start();
        }

        nint workerProc = 0;
        uint workerSession = uint.MaxValue;
        string? workerOwnerSid = null;
        long nextLaunchAllowedMs = 0;

        try
        {
            while (svcStopEvent != null && !svcStopEvent.IsSet)
            {
                uint activeSession = WTSGetActiveConsoleSessionId();
                // Dynamically authorize the active interactive console user SID so MSI-installed services
                // work out-of-the-box with zero manual setup and follow fast user switching securely.
                string? effectiveOwnerSid = ResolveSessionUserSid(activeSession) ?? svcOwnerSid;

                // Check if existing worker exited
                if (workerProc != 0 && WaitForSingleObject(workerProc, 0) == WAIT_OBJECT_0)
                {
                    CloseHandle(workerProc);
                    workerProc = 0;
                    workerSession = uint.MaxValue;
                    workerOwnerSid = null;
                    nextLaunchAllowedMs = Environment.TickCount64 + 1200;
                }

                // If console session or logged-in user changed (e.g. logon / fast user switch), recycle worker cleanly
                if (workerProc != 0 &&
                    (activeSession != workerSession ||
                     !string.Equals(effectiveOwnerSid, workerOwnerSid, StringComparison.OrdinalIgnoreCase)))
                {
                    TerminateProcess(workerProc, 0);
                    WaitForSingleObject(workerProc, 2000);
                    CloseHandle(workerProc);
                    workerProc = 0;
                    workerSession = uint.MaxValue;
                    workerOwnerSid = null;
                }

                // Launch SYSTEM worker inside active console session
                if (workerProc == 0 && activeSession != uint.MaxValue && Environment.TickCount64 >= nextLaunchAllowedMs)
                {
                    workerProc = LaunchWorkerInSession(activeSession, effectiveOwnerSid);
                    if (workerProc != 0)
                    {
                        workerSession = activeSession;
                        workerOwnerSid = effectiveOwnerSid;
                    }
                    else
                    {
                        nextLaunchAllowedMs = Environment.TickCount64 + 2000;
                    }
                }

                svcWakeEvent?.WaitOne(1000);
            }
        }
        finally
        {
            if (workerProc != 0)
            {
                try
                {
                    TerminateProcess(workerProc, 0);
                    WaitForSingleObject(workerProc, 2000);
                }
                catch { }
                CloseHandle(workerProc);
            }
            if (sasEvent != 0)
            {
                PrivilegedRemoteProtocol.SetEvent(sasEvent);
                try { sasThread?.Join(1000); } catch { }
                CloseHandle(sasEvent);
            }
        }
    }

    static void EnablePrivilege(nint token, string privName)
    {
        if (!LookupPrivilegeValueW(null, privName, out var luid)) return;
        var tp = new TOKEN_PRIVILEGES
        {
            PrivilegeCount = 1,
            Luid = luid,
            Attributes = SE_PRIVILEGE_ENABLED,
        };
        AdjustTokenPrivileges(token, false, ref tp, 0, 0, 0);
    }

    static nint LaunchWorkerInSession(uint sessionId, string? ownerSid)
    {
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_DUPLICATE | TOKEN_QUERY | TOKEN_ADJUST_PRIVILEGES, out nint procToken))
            return 0;
        try
        {
            EnablePrivilege(procToken, "SeTcbPrivilege");
            EnablePrivilege(procToken, "SeAssignPrimaryTokenPrivilege");
            EnablePrivilege(procToken, "SeIncreaseQuotaPrivilege");

            if (!DuplicateTokenEx(procToken, MAXIMUM_ALLOWED, 0, SecurityIdentification, TokenPrimary, out nint dupToken))
                return 0;
            try
            {
                uint sidVal = sessionId;
                if (!SetTokenInformation(dupToken, TokenSessionId, ref sidVal, sizeof(uint)))
                    return 0;

                string exeDir = AppContext.BaseDirectory.TrimEnd('\\');
                string exePath = Path.Combine(exeDir, PrivilegedRemoteProtocol.ServiceExeName);
                if (!File.Exists(exePath))
                    exePath = Environment.ProcessPath ?? Path.Combine(exeDir, "DeskHub.exe");
                string cmd = PrivilegedRemoteProtocol.IsValidSid(ownerSid)
                    ? $"\"{exePath}\" --rd-worker --session {sessionId} --parent-pid {Environment.ProcessId} --owner-sid {ownerSid!.Trim()}"
                    : $"\"{exePath}\" --rd-worker --session {sessionId} --parent-pid {Environment.ProcessId}";

                var si = new STARTUPINFOW
                {
                    cb = Marshal.SizeOf<STARTUPINFOW>(),
                    lpDesktop = @"winsta0\default",
                };
                if (!CreateProcessAsUserW(
                        dupToken, null, cmd, 0, 0, false,
                        CREATE_NO_WINDOW | CREATE_UNICODE_ENVIRONMENT,
                        0, exeDir, ref si, out var pi))
                    return 0;

                CloseHandle(pi.hThread);
                return pi.hProcess;
            }
            finally { CloseHandle(dupToken); }
        }
        finally { CloseHandle(procToken); }
    }

    static void InvokeSendSas()
    {
        try
        {
            nint mod = LoadLibraryW("sas.dll");
            if (mod == 0) return;
            nint fnPtr = GetProcAddress(mod, "SendSAS");
            if (fnPtr == 0) return;
            var sendSas = Marshal.GetDelegateForFunctionPointer<SendSasDelegate>(fnPtr);
            sendSas(false);
        }
        catch { }
    }

    // ===== Interactive-Session SYSTEM Worker (--rd-worker) =====

    static int RunInteractiveWorker(uint sessionId, int parentPid, string? ownerSid)
    {
        PcControlService.EnableDesktopSync = true;
        string sddl = PrivilegedRemoteProtocol.BuildPipeSddl(ownerSid);
        using var cts = new CancellationTokenSource();

        // Watch parent service PID so worker never survives as an orphan if service is killed
        if (parentPid > 0)
        {
            var parentWatch = new Thread(() =>
            {
                try
                {
                    using var parent = Process.GetProcessById(parentPid);
                    parent.WaitForExit();
                }
                catch { }
                cts.Cancel();
                Environment.Exit(0);
            })
            {
                IsBackground = true,
                Name = "DeskHub.WorkerParentWatch",
            };
            parentWatch.Start();
        }

        // Thread 1: High-priority MTA Capture Pipe Server (cross-desktop DXGI/GDI + HW encoder)
        var capThread = new Thread(() => RunCapturePipeServer(sddl, cts.Token))
        {
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
            Name = "DeskHub.WorkerCapturePipe",
        };
        capThread.SetApartmentState(ApartmentState.MTA);
        capThread.Start();

        // Thread 2: Headless Input Pipe Server (cross-desktop SetThreadDesktop + SendInput + SAS)
        RunInputPipeServer(sddl, cts.Token);
        return 0;
    }

    static void RunCapturePipeServer(string sddl, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            SafeFileHandle? pipeHandle = null;
            try
            {
                pipeHandle = PrivilegedRemoteProtocol.CreateSecureNamedPipeServer(
                    PrivilegedRemoteProtocol.CapturePipeName,
                    sddl,
                    outBufBytes: 512 * 1024,
                    inBufBytes: 64 * 1024,
                    maxInstances: 4);

                bool connected = PrivilegedRemoteProtocol.ConnectNamedPipe(pipeHandle, 0) ||
                                 Marshal.GetLastWin32Error() == 535; // ERROR_PIPE_CONNECTED
                if (!connected)
                {
                    pipeHandle.Dispose();
                    continue;
                }

                var acceptedHandle = pipeHandle;
                pipeHandle = null; // owned by client thread
                var clientThread = new Thread(() =>
                {
                    try
                    {
                        using var fs = new FileStream(acceptedHandle, FileAccess.ReadWrite, 64 * 1024, isAsync: false);
                        ServeCaptureClient(fs, ct);
                    }
                    catch { acceptedHandle.Dispose(); }
                })
                {
                    IsBackground = true,
                    Priority = ThreadPriority.AboveNormal,
                    Name = "DeskHub.WorkerCaptureClient",
                };
                clientThread.SetApartmentState(ApartmentState.MTA);
                clientThread.Start();
            }
            catch
            {
                pipeHandle?.Dispose();
                Thread.Sleep(80);
            }
        }
    }

    static void ServeCaptureClient(FileStream stream, CancellationToken ct)
    {
        nint session = 0;
        byte[] reqBuf = new byte[4096];
        byte[] frameBuf = new byte[4 * 1024 * 1024];
        byte[] replyBuf = new byte[4 * 1024 * 1024 + 32];

        try
        {
            while (!ct.IsCancellationRequested &&
                   PrivilegedRemoteProtocol.TryReadFrame(stream, ref reqBuf, 64 * 1024, out byte op, out int len))
            {
                switch ((CapturePipeOp)op)
                {
                    case CapturePipeOp.Ping:
                    {
                        DesktopStreamNative.DesktopGetInputDesktopState(out int isSec);
                        Span<byte> p = stackalloc byte[6];
                        BinaryPrimitives.WriteInt32LittleEndian(p, Environment.ProcessId);
                        p[4] = PrivilegedRemoteProtocol.IsCurrentProcessSystem() ? (byte)1 : (byte)0;
                        p[5] = isSec != 0 ? (byte)1 : (byte)0;
                        PrivilegedRemoteProtocol.WriteFrame(stream, (byte)CapturePipeOp.ReplyOk, p);
                        break;
                    }
                    case CapturePipeOp.SupportsHevc:
                    {
                        byte v = DesktopStreamNative.DesktopSupportsHevc() != 0 ? (byte)1 : (byte)0;
                        PrivilegedRemoteProtocol.WriteFrame(stream, (byte)CapturePipeOp.ReplyOk, [v]);
                        break;
                    }
                    case CapturePipeOp.EnumMonitors:
                    {
                        DesktopStreamNative.DesktopSyncInputDesktop(out _);
                        var raw = new DesktopStreamNative.DesktopMonitorNative[8];
                        int count = DesktopStreamNative.DesktopEnumMonitors(raw, raw.Length);
                        if (count < 0) count = 0;
                        using var ms = new MemoryStream(512);
                        using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
                        {
                            w.Write(count);
                            for (int i = 0; i < count; i++)
                            {
                                var m = raw[i];
                                w.Write(m.Index);
                                w.Write(m.Left);
                                w.Write(m.Top);
                                w.Write(m.Width);
                                w.Write(m.Height);
                                w.Write(m.RefreshHz);
                                w.Write(m.IsPrimary);
                                PrivilegedRemoteProtocol.WriteString(w, m.DeviceName);
                                PrivilegedRemoteProtocol.WriteString(w, m.FriendlyName);
                            }
                        }
                        PrivilegedRemoteProtocol.WriteFrame(stream, (byte)CapturePipeOp.ReplyOk, ms.GetBuffer().AsSpan(0, (int)ms.Length));
                        break;
                    }
                    case CapturePipeOp.Configure:
                    {
                        if (len < 25)
                        {
                            PrivilegedRemoteProtocol.WriteFrame(stream, (byte)CapturePipeOp.ReplyError, []);
                            break;
                        }
                        int monIdx = BinaryPrimitives.ReadInt32LittleEndian(reqBuf.AsSpan(0, 4));
                        int maxW = BinaryPrimitives.ReadInt32LittleEndian(reqBuf.AsSpan(4, 4));
                        int maxH = BinaryPrimitives.ReadInt32LittleEndian(reqBuf.AsSpan(8, 4));
                        int fps = BinaryPrimitives.ReadInt32LittleEndian(reqBuf.AsSpan(12, 4));
                        int kbps = BinaryPrimitives.ReadInt32LittleEndian(reqBuf.AsSpan(16, 4));
                        int codecPref = BinaryPrimitives.ReadInt32LittleEndian(reqBuf.AsSpan(20, 4));
                        int showCursor = reqBuf[24];

                        if (session == 0) session = DesktopStreamNative.DesktopSessionCreate();
                        DesktopStreamNative.DesktopStreamInfoNative info = default;
                        int rc = session != 0
                            ? DesktopStreamNative.DesktopSessionConfigure(session, monIdx, maxW, maxH, fps, kbps, codecPref, showCursor, out info)
                            : -1;
                        if (rc <= 0)
                        {
                            Span<byte> errPayload = stackalloc byte[4];
                            BinaryPrimitives.WriteInt32LittleEndian(errPayload, rc);
                            PrivilegedRemoteProtocol.WriteFrame(stream, (byte)CapturePipeOp.ReplyOk, errPayload);
                            break;
                        }

                        // Re-read info cleanly when rc > 0
                        using var ms = new MemoryStream(256);
                        using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
                        {
                            // Note: info is definitely assigned in the positive branch above; call helper to keep definite assignment clean.
                            WriteConfigureReply(w, rc, info);
                        }
                        PrivilegedRemoteProtocol.WriteFrame(stream, (byte)CapturePipeOp.ReplyOk, ms.GetBuffer().AsSpan(0, (int)ms.Length));
                        break;
                    }
                    case CapturePipeOp.Capture:
                    {
                        int timeoutMs = len >= 4 ? BinaryPrimitives.ReadInt32LittleEndian(reqBuf.AsSpan(0, 4)) : 16;
                        if (session == 0)
                        {
                            Span<byte> r = stackalloc byte[4];
                            BinaryPrimitives.WriteInt32LittleEndian(r, -1);
                            PrivilegedRemoteProtocol.WriteFrame(stream, (byte)CapturePipeOp.ReplyOk, r);
                            break;
                        }
                        int got = DesktopStreamNative.DesktopSessionCapture(session, timeoutMs, frameBuf, frameBuf.Length, out var meta);
                        if (got == -2 && frameBuf.Length < 12 * 1024 * 1024)
                        {
                            frameBuf = new byte[Math.Min(12 * 1024 * 1024, frameBuf.Length * 2)];
                            replyBuf = new byte[frameBuf.Length + 32];
                        }
                        int payloadLen = 28 + (got > 0 && meta.Size > 0 ? meta.Size : 0);
                        if (replyBuf.Length < payloadLen) replyBuf = new byte[payloadLen];
                        BinaryPrimitives.WriteInt32LittleEndian(replyBuf.AsSpan(0, 4), got);
                        BinaryPrimitives.WriteInt32LittleEndian(replyBuf.AsSpan(4, 4), meta.Codec);
                        BinaryPrimitives.WriteUInt32LittleEndian(replyBuf.AsSpan(8, 4), meta.Flags);
                        BinaryPrimitives.WriteInt32LittleEndian(replyBuf.AsSpan(12, 4), meta.Width);
                        BinaryPrimitives.WriteInt32LittleEndian(replyBuf.AsSpan(16, 4), meta.Height);
                        BinaryPrimitives.WriteInt32LittleEndian(replyBuf.AsSpan(20, 4), meta.Size);
                        BinaryPrimitives.WriteInt32LittleEndian(replyBuf.AsSpan(24, 4), meta.Changed);
                        if (got > 0 && meta.Size > 0)
                            Buffer.BlockCopy(frameBuf, 0, replyBuf, 28, meta.Size);
                        PrivilegedRemoteProtocol.WriteFrame(stream, (byte)CapturePipeOp.ReplyOk, replyBuf.AsSpan(0, payloadLen));
                        break;
                    }
                    case CapturePipeOp.RequestKeyFrame:
                        if (session != 0) DesktopStreamNative.DesktopSessionRequestKeyFrame(session);
                        PrivilegedRemoteProtocol.WriteFrame(stream, (byte)CapturePipeOp.ReplyOk, []);
                        break;
                    case CapturePipeOp.SetBitrate:
                        if (session != 0 && len >= 4)
                            DesktopStreamNative.DesktopSessionSetBitrate(session, BinaryPrimitives.ReadInt32LittleEndian(reqBuf.AsSpan(0, 4)));
                        PrivilegedRemoteProtocol.WriteFrame(stream, (byte)CapturePipeOp.ReplyOk, []);
                        break;
                    case CapturePipeOp.SetShowCursor:
                        if (session != 0 && len >= 1)
                            DesktopStreamNative.DesktopSessionSetShowCursor(session, reqBuf[0]);
                        PrivilegedRemoteProtocol.WriteFrame(stream, (byte)CapturePipeOp.ReplyOk, []);
                        break;
                    case CapturePipeOp.Shutdown:
                        PrivilegedRemoteProtocol.WriteFrame(stream, (byte)CapturePipeOp.ReplyOk, []);
                        return;
                    default:
                        PrivilegedRemoteProtocol.WriteFrame(stream, (byte)CapturePipeOp.ReplyError, []);
                        break;
                }
            }
        }
        catch { }
        finally
        {
            if (session != 0) DesktopStreamNative.DesktopSessionDestroy(session);
        }
    }

    static void WriteConfigureReply(BinaryWriter w, int rc, DesktopStreamNative.DesktopStreamInfoNative info)
    {
        w.Write(rc);
        w.Write(info.Codec);
        w.Write(info.MonitorIndex);
        w.Write(info.MonitorLeft);
        w.Write(info.MonitorTop);
        w.Write(info.MonitorWidth);
        w.Write(info.MonitorHeight);
        w.Write(info.OutWidth);
        w.Write(info.OutHeight);
        w.Write(info.Fps);
        w.Write(info.BitrateKbps);
        PrivilegedRemoteProtocol.WriteString(w, info.EncoderName);
    }

    static void RunInputPipeServer(string sddl, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            SafeFileHandle? pipeHandle = null;
            try
            {
                pipeHandle = PrivilegedRemoteProtocol.CreateSecureNamedPipeServer(
                    PrivilegedRemoteProtocol.InputPipeName,
                    sddl,
                    outBufBytes: 16 * 1024,
                    inBufBytes: 32 * 1024,
                    maxInstances: 4);

                bool connected = PrivilegedRemoteProtocol.ConnectNamedPipe(pipeHandle, 0) ||
                                 Marshal.GetLastWin32Error() == 535;
                if (!connected)
                {
                    pipeHandle.Dispose();
                    continue;
                }

                var acceptedHandle = pipeHandle;
                pipeHandle = null;
                var clientThread = new Thread(() =>
                {
                    try
                    {
                        using var fs = new FileStream(acceptedHandle, FileAccess.ReadWrite, 16 * 1024, isAsync: false);
                        ServeInputClient(fs, ct);
                    }
                    catch { acceptedHandle.Dispose(); }
                })
                {
                    IsBackground = true,
                    Name = "DeskHub.WorkerInputClient",
                };
                clientThread.Start();
            }
            catch
            {
                pipeHandle?.Dispose();
                Thread.Sleep(80);
            }
        }
    }

    static void ServeInputClient(FileStream stream, CancellationToken ct)
    {
        byte[] reqBuf = new byte[4096];
        try
        {
            while (!ct.IsCancellationRequested &&
                   PrivilegedRemoteProtocol.TryReadFrame(stream, ref reqBuf, PrivilegedRemoteProtocol.MaxInputPayloadBytes, out byte op, out int len))
            {
                switch ((InputPipeOp)op)
                {
                    case InputPipeOp.Ping:
                    {
                        DesktopStreamNative.DesktopGetInputDesktopState(out int isSec);
                        Span<byte> p = stackalloc byte[6];
                        BinaryPrimitives.WriteInt32LittleEndian(p, Environment.ProcessId);
                        p[4] = PrivilegedRemoteProtocol.IsCurrentProcessSystem() ? (byte)1 : (byte)0;
                        p[5] = isSec != 0 ? (byte)1 : (byte)0;
                        PrivilegedRemoteProtocol.WriteFrame(stream, (byte)InputPipeOp.ReplyOk, p);
                        break;
                    }
                    case InputPipeOp.MoveMouseRelative:
                    {
                        DesktopStreamNative.DesktopSyncInputDesktop(out _);
                        int dx = len >= 8 ? BinaryPrimitives.ReadInt32LittleEndian(reqBuf.AsSpan(0, 4)) : 0;
                        int dy = len >= 8 ? BinaryPrimitives.ReadInt32LittleEndian(reqBuf.AsSpan(4, 4)) : 0;
                        PcControlService.MoveMouseRelative(dx, dy);
                        PrivilegedRemoteProtocol.WriteFrame(stream, (byte)InputPipeOp.ReplyOk, [1]);
                        break;
                    }
                    case InputPipeOp.MoveMouseNormalized:
                    {
                        DesktopStreamNative.DesktopSyncInputDesktop(out _);
                        if (len >= 32)
                        {
                            int left = BinaryPrimitives.ReadInt32LittleEndian(reqBuf.AsSpan(0, 4));
                            int top = BinaryPrimitives.ReadInt32LittleEndian(reqBuf.AsSpan(4, 4));
                            int w = BinaryPrimitives.ReadInt32LittleEndian(reqBuf.AsSpan(8, 4));
                            int h = BinaryPrimitives.ReadInt32LittleEndian(reqBuf.AsSpan(12, 4));
                            double nx = BinaryPrimitives.ReadDoubleLittleEndian(reqBuf.AsSpan(16, 8));
                            double ny = BinaryPrimitives.ReadDoubleLittleEndian(reqBuf.AsSpan(24, 8));
                            PcControlService.MoveMouseNormalized(left, top, w, h, nx, ny);
                        }
                        PrivilegedRemoteProtocol.WriteFrame(stream, (byte)InputPipeOp.ReplyOk, [1]);
                        break;
                    }
                    case InputPipeOp.SendMouseButton:
                    {
                        DesktopStreamNative.DesktopSyncInputDesktop(out _);
                        if (len >= 2)
                        {
                            using var ms = new MemoryStream(reqBuf, 0, len, writable: false);
                            using var r = new BinaryReader(ms, Encoding.UTF8);
                            string btn = PrivilegedRemoteProtocol.ReadString(r, 32);
                            string act = PrivilegedRemoteProtocol.ReadString(r, 32);
                            PcControlService.SendMouseButton(btn, act);
                        }
                        PrivilegedRemoteProtocol.WriteFrame(stream, (byte)InputPipeOp.ReplyOk, [1]);
                        break;
                    }
                    case InputPipeOp.SendMouseWheel:
                    {
                        DesktopStreamNative.DesktopSyncInputDesktop(out _);
                        if (len >= 8)
                        {
                            int dx = BinaryPrimitives.ReadInt32LittleEndian(reqBuf.AsSpan(0, 4));
                            int dy = BinaryPrimitives.ReadInt32LittleEndian(reqBuf.AsSpan(4, 4));
                            PcControlService.SendMouseWheel(dx, dy);
                        }
                        PrivilegedRemoteProtocol.WriteFrame(stream, (byte)InputPipeOp.ReplyOk, [1]);
                        break;
                    }
                    case InputPipeOp.SendKeyEvent:
                    {
                        DesktopStreamNative.DesktopSyncInputDesktop(out _);
                        using var ms = new MemoryStream(reqBuf, 0, len, writable: false);
                        using var r = new BinaryReader(ms, Encoding.UTF8);
                        string key = PrivilegedRemoteProtocol.ReadString(r, 64);
                        string action = PrivilegedRemoteProtocol.ReadString(r, 32);
                        int modCount = ms.Position < ms.Length ? r.ReadByte() : 0;
                        List<string>? mods = modCount > 0 ? new List<string>(modCount) : null;
                        for (int i = 0; i < modCount && ms.Position < ms.Length; i++)
                            mods!.Add(PrivilegedRemoteProtocol.ReadString(r, 32));
                        PcControlService.SendKeyEvent(key, action, mods);
                        PrivilegedRemoteProtocol.WriteFrame(stream, (byte)InputPipeOp.ReplyOk, [1]);
                        break;
                    }
                    case InputPipeOp.SendHotkey:
                    {
                        DesktopStreamNative.DesktopSyncInputDesktop(out _);
                        string combo = len > 0 ? Encoding.UTF8.GetString(reqBuf, 0, len) : "";
                        if (string.Equals(combo.Replace(" ", "", StringComparison.Ordinal), "Ctrl+Alt+Del", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(combo.Replace(" ", "", StringComparison.Ordinal), "Ctrl+Alt+Delete", StringComparison.OrdinalIgnoreCase))
                        {
                            SignalServiceSendSas();
                        }
                        else
                        {
                            PcControlService.SendHotkey(combo);
                        }
                        PrivilegedRemoteProtocol.WriteFrame(stream, (byte)InputPipeOp.ReplyOk, [1]);
                        break;
                    }
                    case InputPipeOp.SendUnicodeText:
                    {
                        DesktopStreamNative.DesktopSyncInputDesktop(out _);
                        if (len >= 1)
                        {
                            bool enter = reqBuf[0] != 0;
                            string text = len > 1 ? Encoding.UTF8.GetString(reqBuf, 1, len - 1) : "";
                            PcControlService.SendUnicodeText(text, enter, allowClipboardFallback: false);
                        }
                        PrivilegedRemoteProtocol.WriteFrame(stream, (byte)InputPipeOp.ReplyOk, [1]);
                        break;
                    }
                    case InputPipeOp.SendCtrlAltDel:
                    {
                        bool signaled = SignalServiceSendSas();
                        PrivilegedRemoteProtocol.WriteFrame(stream, (byte)InputPipeOp.ReplyOk, [signaled ? (byte)1 : (byte)0]);
                        break;
                    }
                    default:
                        PrivilegedRemoteProtocol.WriteFrame(stream, (byte)InputPipeOp.ReplyError, []);
                        break;
                }
            }
        }
        catch { }
    }

    static bool SignalServiceSendSas()
    {
        nint ev = PrivilegedRemoteProtocol.OpenEventW(EVENT_MODIFY_STATE, false, PrivilegedRemoteProtocol.SasEventName);
        if (ev == 0) return false;
        try { return PrivilegedRemoteProtocol.SetEvent(ev); }
        finally { PrivilegedRemoteProtocol.CloseHandle(ev); }
    }
}
