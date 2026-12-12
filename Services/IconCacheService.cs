using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace CleanSweep.Services;

internal static class IconCacheService
{
    public static async Task<string> RebuildAsync()
    {
        // Avoid starting the desktop shell with an elevated token if it does not auto-restart.
        using (var identity = WindowsIdentity.GetCurrent())
            if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                throw new InvalidOperationException("Run CleanSweep normally (not as administrator) to rebuild the icon cache.");
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        if (string.IsNullOrWhiteSpace(local) || !File.Exists(explorer))
            throw new InvalidOperationException("Cannot locate Windows Explorer or the current user's cache.");
        bool restart = false;
        (int Deleted, int Failed, string? Detail) result = default;
        try
        {
            IntPtr shell = GetShellWindow();
            if (shell == IntPtr.Zero)
                throw new InvalidOperationException("No desktop shell found. Restart Explorer before retrying.");
            GetWindowThreadProcessId(shell, out uint pid);
            if (pid == 0) throw new InvalidOperationException("Cannot identify the desktop shell.");
            using Process process = Process.GetProcessById(checked((int)pid));
            using Process self = Process.GetCurrentProcess();
            // Hold the process handle, verify path, session and user; never kill all explorer.exe processes.
            IntPtr handle = process.Handle;
            if (process.SessionId != self.SessionId ||
                !string.Equals(process.MainModule?.FileName, explorer, StringComparison.OrdinalIgnoreCase) ||
                !IsCurrentUser(handle))
                throw new InvalidOperationException("Desktop shell is not the current user's Windows Explorer.");
            restart = true;
            process.Kill(entireProcessTree: false);
            if (!process.WaitForExit(5000)) throw new TimeoutException("Explorer did not exit within five seconds.");
            result = CleanupService.DeleteIconCacheFiles(local);
        }
        finally
        {
            if (restart && GetShellWindow() == IntPtr.Zero)
            {
                using Process? started = Process.Start(new ProcessStartInfo(explorer) { UseShellExecute = true });
                // Windows may restore Explorer automatically. Wait briefly for a shell window, not the process exit.
                for (int attempt = 0; attempt < 20 && GetShellWindow() == IntPtr.Zero; attempt++)
                    await Task.Delay(250).ConfigureAwait(false);
                if (GetShellWindow() == IntPtr.Zero)
                    throw new InvalidOperationException("Desktop shell not detected. Use Task Manager > Run new task > explorer.exe.");
            }
        }
        return result.Failed == 0
            ? $"Explorer restored. {result.Deleted} icon cache file(s) removed; Windows rebuilds them as needed."
            : $"Explorer restored. {result.Deleted} removed, {result.Failed} skipped/failed. {result.Detail}";
    }

    private static bool IsCurrentUser(IntPtr process)
    {
        if (!OpenProcessToken(process, 0x8, out SafeAccessTokenHandle token))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        using (token)
        using (var owner = new WindowsIdentity(token.DangerousGetHandle()))
        using (var current = WindowsIdentity.GetCurrent())
            return owner.User is not null && owner.User.Equals(current.User);
    }

    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);
}
