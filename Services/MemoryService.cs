using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CleanSweep.Services;

internal enum MemoryAction { TrimWorkingSets = 2, PurgeStandby = 4 }

internal readonly record struct MemorySnapshot(ulong Total, ulong Available, ulong? Standby, ulong? Free)
{
    public ulong Used => Total >= Available ? Total - Available : 0;
    public static long Delta(ulong before, ulong after) => checked((long)after - (long)before);
}

internal static class MemoryService
{
    internal const string TrimArgument = "--trim-working-sets";
    internal const string StandbyArgument = "--purge-standby";
    private const int SystemMemoryListInformation = 80; // NT internal interface, not a stable public contract.
    private const int ErrorNotAllAssigned = 1300;

    public static MemorySnapshot Read(bool includeLists = false)
    {
        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref status)) throw new Win32Exception(Marshal.GetLastWin32Error());
        ulong? standby = null, free = null;
        if (includeLists)
        {
            // SYSTEM_MEMORY_LIST_INFORMATION: 5 counts, 8 standby priorities,
            // 8 repurposed counts, 1 modified-pagefile count. All SIZE_T.
            var counts = new UIntPtr[22];
            try
            {
                int result = NtQuerySystemInformation(SystemMemoryListInformation, counts,
                    (uint)(counts.Length * UIntPtr.Size), out uint returned);
                if (result >= 0 && returned >= 13 * UIntPtr.Size)
                {
                    ulong standbyPages = 0;
                    for (int i = 5; i < 13; i++) standbyPages += counts[i].ToUInt64();
                    standby = standbyPages * (ulong)Environment.SystemPageSize;
                    free = (counts[0].ToUInt64() + counts[1].ToUInt64()) * (ulong)Environment.SystemPageSize;
                    if (standby > status.TotalPhysical || free > status.TotalPhysical)
                        standby = free = null; // Unrecognised layout; do not display fabricated values.
                }
            }
            catch (EntryPointNotFoundException) { }
        }
        return new MemorySnapshot(status.TotalPhysical, status.AvailablePhysical, standby, free);
    }

    public static async Task RunElevatedAsync(MemoryAction action)
    {
        string argument = action switch
        {
            MemoryAction.TrimWorkingSets => TrimArgument,
            MemoryAction.PurgeStandby => StandbyArgument,
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
        string exe = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot locate CleanSweep executable.");
        if (!string.Equals(System.IO.Path.GetFileName(exe), "CleanSweep.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Run the built CleanSweep.exe to use elevated memory tools.");
        // Only fixed arguments, no arbitrary elevated commands, scripts or downloads.
        using Process helper = Process.Start(new ProcessStartInfo(exe, argument)
        {
            UseShellExecute = true, Verb = "runas",
            WorkingDirectory = Environment.SystemDirectory
        }) ?? throw new InvalidOperationException("Could not start the memory helper.");
        await helper.WaitForExitAsync().ConfigureAwait(false);
        if (helper.ExitCode != 0)
        {
            if (helper.ExitCode == ErrorNotAllAssigned)
                throw new InvalidOperationException("Windows did not grant the memory-management privilege.");
            throw new InvalidOperationException($"Memory command failed (helper exit code 0x{unchecked((uint)helper.ExitCode):X8}).");
        }
    }

    // Runs in the short-lived elevated helper before creating any main window.
    internal static int ExecuteNative(MemoryAction action)
    {
        if (action is not (MemoryAction.TrimWorkingSets or MemoryAction.PurgeStandby)) return 87;
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), 0x20 | 0x8, out SafeAccessTokenHandle token))
                return Marshal.GetLastWin32Error();
            using (token)
            {
                if (!LookupPrivilegeValueW(null, "SeProfileSingleProcessPrivilege", out Luid luid))
                    return Marshal.GetLastWin32Error();
                var privileges = new TokenPrivileges { Count = 1, Luid = luid, Attributes = 2 };
                bool adjusted = AdjustTokenPrivileges(token, false, ref privileges, 0, IntPtr.Zero, IntPtr.Zero);
                int error = Marshal.GetLastWin32Error();
                if (!adjusted || error != 0) return error == 0 ? 1 : error;
                int command = (int)action;
                int status = NtSetSystemInformation(SystemMemoryListInformation, ref command, sizeof(int));
                return status >= 0 ? 0 : status;
                // Token closes and helper exits; privilege is not retained by main app.
            }
        }
        catch (EntryPointNotFoundException) { return 50; }
        catch (Exception) { return 1; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhysical, AvailablePhysical, TotalPageFile, AvailablePageFile,
            TotalVirtual, AvailableVirtual, AvailableExtendedVirtual;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Luid { public uint LowPart; public int HighPart; }
    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges { public uint Count; public Luid Luid; public uint Attributes; }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeValueW(string? system, string name, out Luid luid);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustTokenPrivileges(SafeAccessTokenHandle token, bool disableAll,
        ref TokenPrivileges newState, uint bufferLength, IntPtr previous, IntPtr returnLength);
    [DllImport("ntdll.dll")] private static extern int NtSetSystemInformation(int infoClass, ref int command, uint length);
    [DllImport("ntdll.dll")] private static extern int NtQuerySystemInformation(int infoClass,
        [Out, MarshalAs(UnmanagedType.LPArray, SizeConst = 22)] UIntPtr[] buffer, uint length, out uint returned);
}
