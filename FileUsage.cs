using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace WhatRuns;

internal enum SharingState { Available, Conflict, Denied, Missing, Error }

internal readonly record struct SharingCheck(SharingState State, string Message);

internal sealed record FileUser(ProcessIdentity Identity, string AppName, string ServiceName, bool IsProtected);

internal sealed record FileSearchResult(List<FileUser> Users, string Message);

internal static class FileUsage
{
    internal static bool TryGetLocalPath(string input, out string path)
    {
        path = "";
        string candidate = input.Trim().Trim('"');
        if (candidate.StartsWith(@"\\?\", StringComparison.Ordinal))
            candidate = candidate[4..];

        if (candidate.Length < 4 || !char.IsAsciiLetter(candidate[0])
            || candidate[1] != ':' || candidate[2] is not ('\\' or '/')
            || candidate.AsSpan(2).IndexOfAny(":*?\"<>|\0") >= 0)
            return false;

        try { path = Path.GetFullPath(candidate); }
        catch (ArgumentException) { return false; }
        catch (PathTooLongException) { return false; }

        return path.Length > 3 && GetDriveTypeW(Path.GetPathRoot(path)) is 2 or 3 or 5 or 6;
    }

    internal static SharingCheck CheckSharing(string path)
    {
        const uint delete = 0x00010000;
        const uint shareAll = 7;
        const uint openExisting = 3;
        using SafeFileHandle file = CreateFileW(@"\\?\" + path, delete, shareAll, 0, openExisting, 0, 0);
        if (!file.IsInvalid)
            return new(SharingState.Available, "No sharing conflict detected for rename access.");

        int error = Marshal.GetLastPInvokeError();
        return error switch
        {
            32 => new(SharingState.Conflict, "Windows detected a sharing conflict for rename access."),
            5 => new(SharingState.Denied, "Windows denied rename access. Check file permissions and whether the path is a file."),
            2 or 3 => new(SharingState.Missing, "The file could not be found."),
            _ => new(SharingState.Error, $"Windows could not check this file (error {error}).")
        };
    }

    internal static FileSearchResult FindUsers(string path)
    {
        try
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.Directory))
                return new([], "Choose a file. Folder searches are unavailable in this version.");
        }
        catch (FileNotFoundException) { return new([], "The file could not be found."); }
        catch (DirectoryNotFoundException) { return new([], "The file could not be found."); }
        catch (UnauthorizedAccessException) { return new([], "Windows denied access to this file."); }
        catch (IOException) { /* Restart Manager may still identify users of an open file. */ }

        int error = RmStartSession(out uint session, 0, new StringBuilder(33));
        if (error != 0)
            return Error(error);

        try
        {
            error = RmRegisterResources(session, 1, [path], 0, 0, 0, 0);
            if (error != 0)
                return Error(error);

            RestartManagerProcess[]? processes = null;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                uint capacity = (uint)(processes?.Length ?? 0);
                error = RmGetList(session, out uint needed, ref capacity, processes, out uint rebootReasons);
                if (error == 0)
                {
                    var users = new List<FileUser>((int)capacity);
                    for (int index = 0; index < capacity; index++)
                    {
                        RestartManagerProcess process = processes![index];
                        long started = ((long)process.TimeHigh << 32) | process.TimeLow;
                        users.Add(new(new(process.Id, started), process.ApplicationName, process.ServiceName,
                            process.ApplicationType is 3 or 1000 || process.ServiceName.Length != 0));
                    }

                    string message = users.Count == 0
                        ? "No file users were detected by Windows."
                        : $"Windows reported {users.Count} file user(s).";
                    if (rebootReasons != 0)
                        message += " Windows reported that some resources may need a reboot.";
                    return new(users, message);
                }

                if (error != 234 || needed == 0 || needed > 100_000)
                    return Error(error);
                processes = new RestartManagerProcess[needed];
            }

            return new([], "The list changed during the search. Try again.");
        }
        finally { RmEndSession(session); }
    }

    internal static SafeFileHandle OpenReferenceFile(string path) =>
        CreateFileW(@"\\?\" + path, 0, 7, 0, 3, 0, 0);

    private static FileSearchResult Error(int error) => error switch
    {
        2 or 3 => new([], "The file could not be found."),
        5 => new([], "Windows denied access to this file."),
        _ => new([], $"Windows could not inspect this file (error {error}).")
    };

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RestartManagerProcess
    {
        internal int Id;
        internal uint TimeLow;
        internal uint TimeHigh;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] internal string ApplicationName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] internal string ServiceName;
        internal int ApplicationType;
        internal uint ApplicationStatus;
        internal uint TerminalSession;
        [MarshalAs(UnmanagedType.Bool)] internal bool Restartable;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share,
        nint securityAttributes, uint creation, uint flags, nint template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetDriveTypeW(string? root);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint session, uint flags, StringBuilder key);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint session, uint fileCount,
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] paths,
        uint applicationCount, nint applications, uint serviceCount, nint services);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(uint session, out uint needed, ref uint count,
        [Out] RestartManagerProcess[]? processes, out uint rebootReasons);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint session);
}
