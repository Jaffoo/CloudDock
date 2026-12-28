using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;

namespace CloudDock.Core;

/// <summary>
/// Windows helper for elevated runs. Drive letters created by an elevated process are placed in the
/// administrator's logon session and are invisible to the standard-user Explorer (UAC linked-token
/// isolation). After WinFsp mounts in the elevated session, this bridge launches a tiny helper mode
/// of CloudDock (--drive-bridge) with the interactive shell's standard-user token so that the same
/// drive letter is also defined in the user's session; Explorer then lists the drive normally.
/// </summary>
[SupportedOSPlatform("windows")]
public static class WindowsDriveBridge
{
    public const string HelperSwitch = "--drive-bridge";

    private const uint DDD_RAW_TARGET_PATH = 0x0001;
    private const uint DDD_REMOVE_DEFINITION = 0x0002;
    private const uint DDD_EXACT_MATCH_ON_REMOVE = 0x0004;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint TOKEN_QUERY = 0x0008;
    private const uint TOKEN_DUPLICATE = 0x0002;
    private const uint TOKEN_ASSIGN_PRIMARY = 0x0001;
    private const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
    private const uint SE_PRIVILEGE_ENABLED = 0x00000002;
    private const uint MAXIMUM_ALLOWED = 0x02000000;
    private const int SecurityImpersonation = 2;
    private const int TokenPrimary = 1;
    private const uint CREATE_NO_WINDOW = 0x08000000;
    private const uint WAIT_OBJECT_0 = 0;
    private const uint WAIT_TIMEOUT = 258;

    public static bool IsProcessElevated()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Entry point for the hidden helper mode:
    ///   CloudDock.exe --drive-bridge map   "Y:" "\Device\WinFsp.Disk..."
    ///   CloudDock.exe --drive-bridge unmap "Y:" "\Device\WinFsp.Disk..."
    /// Returns true when the arguments were a helper invocation (exitCode is then the process exit code).
    /// </summary>
    public static bool TryRunHelper(string[] args, out int exitCode)
    {
        exitCode = 0;
        if (args.Length < 4 || !string.Equals(args[0], HelperSwitch, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!OperatingSystem.IsWindows())
        {
            exitCode = 1;
            return true;
        }

        string op = args[1];
        string drive = args[2];
        string target = args[3];
        bool ok;
        if (string.Equals(op, "map", StringComparison.OrdinalIgnoreCase))
        {
            ok = DefineDosDeviceW(DDD_RAW_TARGET_PATH, drive, target);
        }
        else if (string.Equals(op, "unmap", StringComparison.OrdinalIgnoreCase))
        {
            ok = DefineDosDeviceW(DDD_RAW_TARGET_PATH | DDD_REMOVE_DEFINITION | DDD_EXACT_MATCH_ON_REMOVE, drive, target);
            if (!ok)
                ok = DefineDosDeviceW(DDD_RAW_TARGET_PATH | DDD_REMOVE_DEFINITION, drive, null);
        }
        else
        {
            ok = false;
        }
        exitCode = ok ? 0 : Marshal.GetLastWin32Error();
        return true;
    }

    /// <summary>Returns the raw DOS device target of a drive letter defined in the current logon session.</summary>
    public static string? QueryDriveTarget(string driveLetterWithColon)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(driveLetterWithColon)) return null;
        try
        {
            var buffer = new StringBuilder(1024);
            uint length = QueryDosDeviceW(driveLetterWithColon, buffer, (uint)buffer.Capacity);
            return length == 0 ? null : buffer.ToString();
        }
        catch
        {
            return null;
        }
    }

    public static bool TryMapInInteractiveSession(string drive, string target, out string error) =>
        TryRunInInteractiveSession("map", drive, target, out error);

    public static bool TryUnmapInInteractiveSession(string drive, string target, out string error) =>
        TryRunInInteractiveSession("unmap", drive, target, out error);

    private static bool TryRunInInteractiveSession(string op, string drive, string target, out string error)
    {
        error = string.Empty;
        if (!OperatingSystem.IsWindows()) { error = "not running on Windows"; return false; }
        if (string.IsNullOrEmpty(target)) { error = "empty drive target"; return false; }
        if (!IsProcessElevated()) { error = "process is not elevated"; return false; }

        IntPtr processHandle = IntPtr.Zero;
        IntPtr processToken = IntPtr.Zero;
        IntPtr primaryToken = IntPtr.Zero;
        IntPtr hProcess = IntPtr.Zero;
        IntPtr hThread = IntPtr.Zero;
        try
        {
            string exePath = Environment.ProcessPath ?? string.Empty;
            string entryAssembly = Assembly.GetEntryAssembly()?.Location ?? string.Empty;
            if (string.IsNullOrEmpty(exePath)) { error = "cannot resolve executable path"; return false; }

            var commandLine = new StringBuilder();
            commandLine.Append('"').Append(exePath).Append('"');
            if (Path.GetFileNameWithoutExtension(exePath).Equals("dotnet", StringComparison.OrdinalIgnoreCase) &&
                entryAssembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                commandLine.Append(" \"").Append(entryAssembly).Append('"');
            }
            commandLine.Append(' ').Append(HelperSwitch).Append(' ').Append(op)
                .Append(" \"").Append(drive).Append("\" \"").Append(target).Append('"');

            // The desktop shell (explorer.exe) runs with the interactive standard-user token.
            IntPtr shellWindow = GetShellWindow();
            if (shellWindow == IntPtr.Zero) { error = "interactive shell window not found"; return false; }
            GetWindowThreadProcessId(shellWindow, out uint shellPid);
            if (shellPid == 0) { error = "cannot resolve shell process"; return false; }

            processHandle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (int)shellPid);
            if (processHandle == IntPtr.Zero)
            {
                error = "OpenProcess(shell) failed: " + new Win32Exception(Marshal.GetLastWin32Error()).Message;
                return false;
            }
            if (!OpenProcessToken(processHandle, TOKEN_QUERY | TOKEN_DUPLICATE | TOKEN_ASSIGN_PRIMARY, out processToken))
            {
                error = "OpenProcessToken(shell) failed: " + new Win32Exception(Marshal.GetLastWin32Error()).Message;
                return false;
            }
            if (!DuplicateTokenEx(processToken, MAXIMUM_ALLOWED, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out primaryToken))
            {
                error = "DuplicateTokenEx failed: " + new Win32Exception(Marshal.GetLastWin32Error()).Message;
                return false;
            }

            // Make sure the privileges needed to start a process with the duplicated token are enabled.
            EnablePrivilege("SeImpersonatePrivilege");
            EnablePrivilege("SeAssignPrimaryTokenPrivilege");
            EnablePrivilege("SeIncreaseQuotaPrivilege");

            var startup = new STARTUPINFOW { cb = Marshal.SizeOf<STARTUPINFOW>() };
            string workingDirectory = Path.GetDirectoryName(exePath) ?? string.Empty;
            PROCESS_INFORMATION pi;
            bool created = CreateProcessWithTokenW(primaryToken, 0, exePath, commandLine, CREATE_NO_WINDOW, IntPtr.Zero,
                string.IsNullOrEmpty(workingDirectory) ? null : workingDirectory, ref startup, out pi);
            if (!created)
            {
                int firstCode = Marshal.GetLastWin32Error();
                // Fallback for systems/policies where CreateProcessWithTokenW is unavailable.
                startup = new STARTUPINFOW { cb = Marshal.SizeOf<STARTUPINFOW>() };
                created = CreateProcessAsUserW(primaryToken, exePath, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                    CREATE_NO_WINDOW, IntPtr.Zero, string.IsNullOrEmpty(workingDirectory) ? null : workingDirectory, ref startup, out pi);
                if (!created)
                {
                    int code = Marshal.GetLastWin32Error();
                    error = "CreateProcessWithTokenW failed: " + new Win32Exception(firstCode).Message + " (" + firstCode + "); " +
                            "CreateProcessAsUserW failed: " + new Win32Exception(code).Message + " (" + code + ")";
                    return false;
                }
            }
            hProcess = pi.hProcess;
            hThread = pi.hThread;

            uint wait = WaitForSingleObject(hProcess, 10000);
            if (wait == WAIT_TIMEOUT)
            {
                error = "drive bridge helper timed out";
                return false;
            }
            if (wait != WAIT_OBJECT_0)
            {
                error = "WaitForSingleObject failed: " + new Win32Exception(Marshal.GetLastWin32Error()).Message;
                return false;
            }
            if (!GetExitCodeProcess(hProcess, out uint exitCode))
            {
                error = "GetExitCodeProcess failed: " + new Win32Exception(Marshal.GetLastWin32Error()).Message;
                return false;
            }
            if (exitCode != 0)
            {
                error = "drive bridge helper failed with Win32 error " + exitCode + " (" + new Win32Exception((int)exitCode).Message + ")";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            if (hThread != IntPtr.Zero) CloseHandle(hThread);
            if (hProcess != IntPtr.Zero) CloseHandle(hProcess);
            if (primaryToken != IntPtr.Zero) CloseHandle(primaryToken);
            if (processToken != IntPtr.Zero) CloseHandle(processToken);
            if (processHandle != IntPtr.Zero) CloseHandle(processHandle);
        }
    }

    private static void EnablePrivilege(string privilegeName)
    {
        IntPtr token = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out token)) return;
            if (!LookupPrivilegeValueW(null, privilegeName, out LUID luid)) return;
            var tp = new TOKEN_PRIVILEGES
            {
                PrivilegeCount = 1,
                Privileges = new LUID_AND_ATTRIBUTES { Luid = luid, Attributes = SE_PRIVILEGE_ENABLED },
            };
            AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
        }
        catch
        {
            // best effort
        }
        finally
        {
            if (token != IntPtr.Zero) CloseHandle(token);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID_AND_ATTRIBUTES
    {
        public LUID Luid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES
    {
        public uint PrivilegeCount;
        public LUID_AND_ATTRIBUTES Privileges;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFOW
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool DefineDosDeviceW(uint dwFlags, string lpDeviceName, string? lpTargetPath);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDeviceW(string lpDeviceName, StringBuilder lpTargetPath, uint ucchMax);

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(IntPtr hExistingToken, uint dwDesiredAccess, IntPtr lpTokenAttributes,
        int impersonationLevel, int tokenType, out IntPtr phNewToken);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessWithTokenW(IntPtr hToken, uint dwLogonFlags, string? lpApplicationName,
        StringBuilder lpCommandLine, uint dwCreationFlags, IntPtr lpEnvironment, string? lpCurrentDirectory,
        ref STARTUPINFOW lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessAsUserW(IntPtr hToken, string? lpApplicationName,
        StringBuilder lpCommandLine, IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, bool bInheritHandles,
        uint dwCreationFlags, IntPtr lpEnvironment, string? lpCurrentDirectory,
        ref STARTUPINFOW lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LookupPrivilegeValueW(string? lpSystemName, string lpName, out LUID lpLuid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr tokenHandle, bool disableAllPrivileges,
        ref TOKEN_PRIVILEGES newState, uint bufferLength, IntPtr previousState, IntPtr returnLength);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}
