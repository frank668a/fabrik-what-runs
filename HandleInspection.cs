using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace WhatRuns;

internal sealed record OpenFilesResult(List<string> Paths, string Message);

internal static class HandleInspection
{
    private const int ExtendedHandleInformation = 64;
    private const int LengthMismatch = unchecked((int)0xC0000004);
    private const int HeaderSize = 16;
    private const int MaximumSnapshotSize = 128 * 1024 * 1024;

    internal static async Task<OpenFilesResult> InspectAsync(ProcessIdentity target, CancellationToken cancellation)
    {
        string? executable = Environment.ProcessPath;
        if (executable is null)
            return new([], "The inspection helper could not be located.");

        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            StandardOutputEncoding = Encoding.UTF8
        };
        if (string.Equals(Path.GetFileName(executable), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "WhatRuns.dll"));
        start.ArgumentList.Add("--inspect-process");
        start.ArgumentList.Add(target.Id.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add(target.CreationTime.ToString(CultureInfo.InvariantCulture));

        using var worker = new Process { StartInfo = start };
        try
        {
            cancellation.ThrowIfCancellationRequested();
            if (!worker.Start())
                return new([], "The inspection helper could not be started.");
        }
        catch (Win32Exception) { return new([], "Windows could not start the inspection helper."); }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        using CancellationTokenRegistration stopOnCancel = deadline.Token.Register(() => StopWorker(worker));
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var paths = new List<string>();
        string? status = null;
        try
        {
            while (await worker.StandardOutput.ReadLineAsync(deadline.Token).ConfigureAwait(false) is { } line)
            {
                ScanMessage? message = JsonSerializer.Deserialize<ScanMessage>(line);
                if (message?.Path is { } path)
                    paths.Add(path);
                else if (message?.Status is { } text)
                    status = text;
            }

            await worker.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            status = "Inspection timed out. Results may be incomplete.";
        }
        catch (Exception exception) when (exception is IOException or JsonException)
        {
            status = "The inspection helper stopped responding. Results may be incomplete.";
        }
        finally { StopWorker(worker); }

        paths.Sort(StringComparer.OrdinalIgnoreCase);
        return new(paths, status ?? "The inspection helper exited without finishing. Results may be incomplete.");
    }

    private static void StopWorker(Process worker)
    {
        try
        {
            if (!worker.HasExited)
                worker.Kill();
        }
        catch (InvalidOperationException) { /* The helper already exited. */ }
        catch (Win32Exception) { /* Windows may finish terminating the helper while Kill runs. */ }
    }

    internal static int RunWorker(ProcessIdentity target)
    {
        using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        try
        {
            output.WriteLine(JsonSerializer.Serialize(new ScanMessage(null, Scan(target, output))));
            return 0;
        }
        catch (IOException) { return 1; }
    }

    private static string Scan(ProcessIdentity target, TextWriter output)
    {
        if (IntPtr.Size != 8)
            return "Open-file inspection requires a 64-bit process.";

        using SafeProcessHandle source = ProcessCatalog.OpenProcess(
            ProcessCatalog.Query | ProcessCatalog.Synchronize | ProcessCatalog.Duplicate, false, target.Id);
        if (source.IsInvalid)
            return $"Windows could not open the process for inspection (error {Marshal.GetLastPInvokeError()}).";
        if (ProcessCatalog.Identify(source, target.Id) != target)
            return "The selected process has already exited or changed.";

        using SafeFileHandle reference = FileUsage.OpenReferenceFile(Environment.ProcessPath!);
        if (reference.IsInvalid)
            return "The inspection helper could not identify the Windows file handle type.";

        nint ntdll = NativeLibrary.Load("ntdll.dll");
        try
        {
            if (!NativeLibrary.TryGetExport(ntdll, "NtQuerySystemInformation", out nint address))
                return "Windows does not support this open-file inspection.";
            var query = Marshal.GetDelegateForFunctionPointer<QuerySystemInformation>(address);
            nint snapshot = 0;
            int size = 1024 * 1024;
            try
            {
                while (size <= MaximumSnapshotSize)
                {
                    snapshot = Marshal.AllocHGlobal(size);
                    int status = query(ExtendedHandleInformation, snapshot, size, out int required);
                    if (status == 0)
                        return ReadSnapshot(snapshot, size, source, reference, target, output);
                    Marshal.FreeHGlobal(snapshot);
                    snapshot = 0;
                    if (status != LengthMismatch)
                        return $"Windows could not enumerate file handles (NTSTATUS 0x{status:X8}).";
                    size = Math.Max(size * 2, required);
                }
                return "The Windows handle list is too large to inspect.";
            }
            finally { Marshal.FreeHGlobal(snapshot); }
        }
        finally { NativeLibrary.Free(ntdll); }
    }

    private static string ReadSnapshot(nint snapshot, int size, SafeProcessHandle source,
        SafeFileHandle reference, ProcessIdentity target, TextWriter output)
    {
        int entrySize = Marshal.SizeOf<SystemHandleEntry>();
        long count = Marshal.ReadInt64(snapshot);
        if (count < 0 || count > (size - HeaderSize) / entrySize)
            return "Windows returned an unsupported handle list.";

        ushort? fileType = null;
        var targetHandles = new List<SystemHandleEntry>();
        for (int index = 0; index < count; index++)
        {
            var entry = Marshal.PtrToStructure<SystemHandleEntry>(snapshot + HeaderSize + index * entrySize);
            if (entry.ProcessId == Environment.ProcessId && entry.Handle == reference.DangerousGetHandle())
                fileType = entry.Type;
            if (entry.ProcessId == target.Id)
                targetHandles.Add(entry);
        }

        if (fileType is null)
            return "Windows did not report the file handle type.";

        bool incomplete = false;
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pathBuffer = new StringBuilder(512);
        nint current = GetCurrentProcess();
        foreach (SystemHandleEntry entry in targetHandles)
        {
            if (entry.Type != fileType)
                continue;
            bool copied = DuplicateHandle(source, entry.Handle, current, out SafeFileHandle file, 0, false, 2);
            using (file)
            {
                if (!copied)
                {
                    incomplete = true;
                    continue;
                }
                if (GetFileType(file) != 1)
                    continue;
                if (!GetFileInformationByHandle(file, out FileInformation information))
                {
                    incomplete = true;
                    continue;
                }
                if ((information.Attributes & FileAttributes.Directory) != 0)
                    continue;

                pathBuffer.Clear();
                uint length = GetFinalPathNameByHandleW(file, pathBuffer, (uint)pathBuffer.Capacity, 8);
                if (length >= pathBuffer.Capacity && length <= 32768)
                {
                    pathBuffer.EnsureCapacity((int)length + 1);
                    length = GetFinalPathNameByHandleW(file, pathBuffer, (uint)pathBuffer.Capacity, 8);
                }
                if (length == 0 || length >= pathBuffer.Capacity)
                {
                    incomplete = true;
                    continue;
                }
                if (FileUsage.TryGetLocalPath(pathBuffer.ToString(), out string path) && paths.Add(path))
                    output.WriteLine(JsonSerializer.Serialize(new ScanMessage(path, null)));
            }
        }

        if (ProcessCatalog.Identify(source, target.Id) != target)
            return "The process exited during inspection. Results may be incomplete.";
        return incomplete ? $"Found {paths.Count} local file(s). Some handles could not be inspected."
            : $"Found {paths.Count} open local file(s).";
    }

    public sealed record ScanMessage(string? Path, string? Status);

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemHandleEntry
    {
        internal nint Object;
        internal nint ProcessId;
        internal nint Handle;
        internal uint Access;
        internal ushort Trace;
        internal ushort Type;
        internal uint Attributes;
        internal uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        internal FileAttributes Attributes;
        internal System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        internal System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        internal System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        internal uint VolumeSerial;
        internal uint SizeHigh;
        internal uint SizeLow;
        internal uint LinkCount;
        internal uint IndexHigh;
        internal uint IndexLow;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int QuerySystemInformation(int informationClass, nint information, int length, out int required);

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DuplicateHandle(SafeProcessHandle source, nint sourceHandle, nint target,
        out SafeFileHandle targetHandle, uint access, bool inherit, uint options);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetFileType(SafeFileHandle file);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path,
        uint size, uint flags);
}
