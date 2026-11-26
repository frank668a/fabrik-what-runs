using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace WhatRuns;

internal readonly record struct ProcessIdentity(int Id, long CreationTime);

internal sealed record ProcessEntry(int Id, string Name, string? Path, int? Session,
    ProcessIdentity? Identity, bool CanStop, string? StopRestriction);

internal static class ProcessCatalog
{
    internal const uint Query = 0x1000;
    internal const uint Synchronize = 0x100000;
    internal const uint Duplicate = 0x0040;
    private const uint Terminate = 0x0001;
    private const uint WaitSignaled = 0;
    private const uint WaitTimeout = 258;
    private const uint CloseMessage = 0x0010;
    private static readonly int CurrentSession = FindSession(Environment.ProcessId) ?? -1;

    internal static List<ProcessEntry> Capture()
    {
        HashSet<int>? serviceIds = GetServiceIds();
        var entries = new List<ProcessEntry>();
        foreach (Process process in Process.GetProcesses())
        {
            using (process)
            {
                int pid = process.Id;
                string name;
                try { name = process.ProcessName; }
                catch (InvalidOperationException) { name = "Unknown"; }
                catch (System.ComponentModel.Win32Exception) { name = "Unknown"; }

                using SafeProcessHandle handle = OpenProcess(Query | Synchronize, false, pid);
                ProcessIdentity? identity = Identify(handle, pid);
                string? path = identity.HasValue ? ImagePath(handle) : null;
                int? session = FindSession(pid);
                string? restriction = StopRestriction(handle, pid, session, serviceIds, path ?? name);
                entries.Add(new(pid, path is null ? name : Path.GetFileName(path), path, session,
                    identity, identity.HasValue && restriction is null, restriction));
            }
        }

        return entries;
    }

    internal static string Stop(ProcessIdentity target, bool force)
    {
        uint access = Query | Synchronize | (force ? Terminate : 0);
        using SafeProcessHandle handle = OpenProcess(access, false, target.Id);
        if (handle.IsInvalid)
            return $"Could not open the process (Windows error {Marshal.GetLastPInvokeError()}).";
        if (Identify(handle, target.Id) != target)
            return "The selected process has already exited or changed. Refresh the list.";

        string? restriction = StopRestriction(handle, target.Id, FindSession(target.Id),
            GetServiceIds(), ImagePath(handle));
        if (restriction is not null)
            return restriction;

        if (force)
        {
            if (!TerminateProcess(handle, 1))
                return $"Windows could not stop the process (error {Marshal.GetLastPInvokeError()}).";
        }
        else
        {
            nint window;
            try
            {
                using Process process = Process.GetProcessById(target.Id);
                window = process.MainWindowHandle;
            }
            catch (InvalidOperationException) { return "The process has already exited."; }
            catch (ArgumentException) { return "The process has already exited."; }
            catch (System.ComponentModel.Win32Exception) { return "The application window could not be accessed."; }

            if (window == 0 || GetWindowThreadProcessId(window, out int owner) == 0 || owner != target.Id)
                return "No application window was found. You can choose Force Stop.";
            if (WaitForSingleObject(handle, 0) != WaitTimeout)
                return "The process has already exited.";
            if (!PostMessageW(window, CloseMessage, 0, 0))
                return $"Windows could not send the close request (error {Marshal.GetLastPInvokeError()}).";
        }

        return WaitForSingleObject(handle, 5000) switch
        {
            WaitSignaled => "The process exited.",
            WaitTimeout when !force => "Close was requested. The application is still running and may be waiting for a reply.",
            WaitTimeout => "The stop was requested. Windows has not yet reported that the process exited.",
            _ => "Windows could not verify that the process exited."
        };
    }

    internal static ProcessIdentity? Identify(SafeProcessHandle handle, int pid)
    {
        if (handle.IsInvalid || WaitForSingleObject(handle, 0) != WaitTimeout
            || !GetProcessTimes(handle, out long created, out _, out _, out _))
            return null;

        return new(pid, created);
    }

    private static string? StopRestriction(SafeProcessHandle handle, int pid, int? session,
        HashSet<int>? serviceIds, string? image)
    {
        if (pid == Environment.ProcessId)
            return "Use Exit from the notification area to stop What Runs.";
        if (session is null || session == 0 || session != CurrentSession)
            return "Closing is available only for processes in your interactive session.";
        if (serviceIds is null)
            return "Windows could not verify whether this process hosts a service.";
        string? imageName = Path.GetFileNameWithoutExtension(image);
        if (serviceIds.Contains(pid) || string.Equals(imageName, "svchost", StringComparison.OrdinalIgnoreCase)
            || string.Equals(imageName, "services", StringComparison.OrdinalIgnoreCase))
            return "Windows services cannot be closed here.";
        if (handle.IsInvalid || !IsProcessCritical(handle, out bool critical))
            return "Windows could not verify whether this process is critical.";
        return critical ? "Critical Windows processes cannot be closed here." : null;
    }

    private static int? FindSession(int pid) =>
        ProcessIdToSessionId(pid, out int session) ? session : null;

    private static string? ImagePath(SafeProcessHandle handle)
    {
        var path = new StringBuilder(512);
        int length = path.Capacity;
        if (QueryFullProcessImageNameW(handle, 0, path, ref length))
            return path.ToString();
        if (Marshal.GetLastPInvokeError() != 122)
            return null;
        path.EnsureCapacity(32768);
        length = path.Capacity;
        return QueryFullProcessImageNameW(handle, 0, path, ref length) ? path.ToString() : null;
    }

    private static HashSet<int>? GetServiceIds()
    {
        using ServiceManagerHandle manager = OpenSCManagerW(null, null, 0x0004);
        if (manager.IsInvalid)
            return null;

        const int batchSize = 256 * 1024;
        const int moreData = 234;
        const uint serviceWin32 = 0x30;
        const uint serviceActive = 1;
        var serviceIds = new HashSet<int>();
        int entrySize = Marshal.SizeOf<ServiceProcessEntry>();
        int resume = 0;
        nint buffer = Marshal.AllocHGlobal(batchSize);
        try
        {
            bool complete;
            do
            {
                int previousResume = resume;
                complete = EnumServicesStatusExW(manager, 0, serviceWin32, serviceActive, buffer,
                    batchSize, out _, out int count, ref resume, null);
                if (!complete && (Marshal.GetLastPInvokeError() != moreData || resume == previousResume))
                    return null;
                for (int index = 0; index < count; index++)
                {
                    var entry = Marshal.PtrToStructure<ServiceProcessEntry>(buffer + index * entrySize);
                    if (entry.ProcessId != 0)
                        serviceIds.Add(entry.ProcessId);
                }
            }
            while (!complete);
            return serviceIds;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceProcessEntry
    {
        internal nint Name;
        internal nint DisplayName;
        internal uint ServiceType;
        internal uint CurrentState;
        internal uint ControlsAccepted;
        internal uint Win32ExitCode;
        internal uint ServiceSpecificExitCode;
        internal uint CheckPoint;
        internal uint WaitHint;
        internal int ProcessId;
        internal uint ServiceFlags;
    }

    private sealed class ServiceManagerHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public ServiceManagerHandle() : base(true) { }
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation,
        out long exit, out long kernel, out long user);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool IsProcessCritical(SafeProcessHandle process, out bool critical);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ProcessIdToSessionId(int processId, out int sessionId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags,
        StringBuilder path, ref int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(SafeProcessHandle handle, uint exitCode);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(nint window, out int processId);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool PostMessageW(nint window, uint message, nint wParam, nint lParam);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern ServiceManagerHandle OpenSCManagerW(string? machineName, string? databaseName,
        uint access);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool EnumServicesStatusExW(ServiceManagerHandle manager, int infoLevel,
        uint serviceType, uint serviceState, nint buffer, int bufferSize, out int bytesNeeded,
        out int servicesReturned, ref int resume, string? groupName);

    [DllImport("advapi32.dll")]
    private static extern bool CloseServiceHandle(nint handle);
}
