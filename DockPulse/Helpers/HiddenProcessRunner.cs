using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace DockPulse.Helpers;

/// <summary>
/// Runs a console CLI executable completely headlessly on Windows 10/11 so neither the child
/// nor any console grandchild it spawns (e.g. git, bash, cmd, powershell) can flash a terminal window.
/// </summary>
internal static class HiddenProcessRunner
{
    public readonly record struct RunResult(bool Started, bool TimedOut, int ExitCode, string Stdout);

    private static readonly IntPtr ProcThreadAttributeHandleList = (IntPtr)0x00020002;
    private static readonly IntPtr ProcThreadAttributePseudoConsole = (IntPtr)0x00020016;

    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const int StartfUseShowWindow = 0x00000001;
    private const int StartfUseStdHandles = 0x00000100;
    private const short SwHide = 0;
    private const uint HandleFlagInherit = 0x00000001;
    private const uint WaitObject0 = 0x00000000;
    private const uint WaitTimeout = 0x00000102;

    public static RunResult Run(string exe, IEnumerable<string> args, string workingDirectory, TimeSpan timeout)
    {
        if (TryRunInPseudoConsole(exe, args, workingDirectory, timeout, out var conPtyResult))
        {
            return conPtyResult;
        }

        return RunFallback(exe, args, workingDirectory, timeout);
    }

    private static bool TryRunInPseudoConsole(
        string exe,
        IEnumerable<string> args,
        string workingDirectory,
        TimeSpan timeout,
        out RunResult result)
    {
        result = default;

        IntPtr ptyInRead = IntPtr.Zero;
        IntPtr ptyInWrite = IntPtr.Zero;
        IntPtr ptyOutRead = IntPtr.Zero;
        IntPtr ptyOutWrite = IntPtr.Zero;
        IntPtr hPc = IntPtr.Zero;

        IntPtr stdInRead = IntPtr.Zero;
        IntPtr stdInWrite = IntPtr.Zero;
        IntPtr stdOutRead = IntPtr.Zero;
        IntPtr stdOutWrite = IntPtr.Zero;
        IntPtr stdErrRead = IntPtr.Zero;
        IntPtr stdErrWrite = IntPtr.Zero;

        IntPtr attrList = IntPtr.Zero;
        bool attrListInitialized = false;
        GCHandle inheritHandlesPin = default;

        IntPtr hProcess = IntPtr.Zero;
        IntPtr hThread = IntPtr.Zero;

        try
        {
            var nonInheritSa = new SecurityAttributes
            {
                Length = Marshal.SizeOf<SecurityAttributes>(),
                SecurityDescriptor = IntPtr.Zero,
                InheritHandle = false,
            };

            // Headless ConPTY pipes (owned by ConPTY — never inherited by child)
            if (!CreatePipe(out ptyInRead, out ptyInWrite, ref nonInheritSa, 0) ||
                !CreatePipe(out ptyOutRead, out ptyOutWrite, ref nonInheritSa, 0))
            {
                return false;
            }

            if (CreatePseudoConsole(new Coord(120, 40), ptyInRead, ptyOutWrite, 0, out hPc) != 0 || hPc == IntPtr.Zero)
            {
                return false;
            }

            // ConPTY duplicated these ends internally; close our copies now
            CloseIfOpen(ref ptyInRead);
            CloseIfOpen(ref ptyOutWrite);

            // Regular anonymous stdio pipes so JSON output stays pure (no VT escape sequences)
            var inheritSa = new SecurityAttributes
            {
                Length = Marshal.SizeOf<SecurityAttributes>(),
                SecurityDescriptor = IntPtr.Zero,
                InheritHandle = true,
            };

            if (!CreatePipe(out stdInRead, out stdInWrite, ref inheritSa, 0) ||
                !CreatePipe(out stdOutRead, out stdOutWrite, ref inheritSa, 0) ||
                !CreatePipe(out stdErrRead, out stdErrWrite, ref inheritSa, 0))
            {
                return false;
            }

            // Keep parent ends non-inheritable; immediately close stdin write end so child gets EOF
            SetHandleInformation(stdInWrite, HandleFlagInherit, 0);
            SetHandleInformation(stdOutRead, HandleFlagInherit, 0);
            SetHandleInformation(stdErrRead, HandleFlagInherit, 0);
            CloseIfOpen(ref stdInWrite);

            // Build attribute list: attach headless ConPTY + restrict inherited handles to our 3 stdio ends
            nuint attrSize = 0;
            InitializeProcThreadAttributeList(IntPtr.Zero, 2, 0, ref attrSize);
            if (attrSize == 0)
            {
                return false;
            }

            attrList = Marshal.AllocHGlobal((int)attrSize);
            if (!InitializeProcThreadAttributeList(attrList, 2, 0, ref attrSize))
            {
                return false;
            }

            attrListInitialized = true;

            // Note: for PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE, lpValue is the HPCON handle value itself
            if (!UpdateProcThreadAttribute(
                    attrList,
                    0,
                    ProcThreadAttributePseudoConsole,
                    hPc,
                    (nuint)IntPtr.Size,
                    IntPtr.Zero,
                    IntPtr.Zero))
            {
                return false;
            }

            IntPtr[] inheritedHandles = [stdInRead, stdOutWrite, stdErrWrite];
            inheritHandlesPin = GCHandle.Alloc(inheritedHandles, GCHandleType.Pinned);
            if (!UpdateProcThreadAttribute(
                    attrList,
                    0,
                    ProcThreadAttributeHandleList,
                    inheritHandlesPin.AddrOfPinnedObject(),
                    (nuint)(inheritedHandles.Length * IntPtr.Size),
                    IntPtr.Zero,
                    IntPtr.Zero))
            {
                return false;
            }

            var startupInfo = new StartupInfoExW
            {
                StartupInfo = new StartupInfoW
                {
                    Cb = Marshal.SizeOf<StartupInfoExW>(),
                    Flags = StartfUseStdHandles | StartfUseShowWindow,
                    ShowWindow = SwHide,
                    StdInput = stdInRead,
                    StdOutput = stdOutWrite,
                    StdError = stdErrWrite,
                },
                AttributeList = attrList,
            };

            string commandLine = BuildCommandLine(exe, args);
            if (!CreateProcessW(
                    lpApplicationName: exe,
                    lpCommandLine: commandLine,
                    lpProcessAttributes: IntPtr.Zero,
                    lpThreadAttributes: IntPtr.Zero,
                    bInheritHandles: true,
                    dwCreationFlags: ExtendedStartupInfoPresent | CreateUnicodeEnvironment,
                    lpEnvironment: IntPtr.Zero,
                    lpCurrentDirectory: workingDirectory,
                    ref startupInfo,
                    out var procInfo))
            {
                return false;
            }

            hProcess = procInfo.Process;
            hThread = procInfo.Thread;
            int pid = procInfo.ProcessId;

            // Close child-side stdio handles in parent so ReadToEnd completes at EOF
            CloseIfOpen(ref stdInRead);
            CloseIfOpen(ref stdOutWrite);
            CloseIfOpen(ref stdErrWrite);
            CloseIfOpen(ref hThread);

            // Drain ConPTY output, stdout, and stderr concurrently so no pipe buffer can deadlock
            var ptyDrainTask = DrainPipeAsync(TakeHandle(ref ptyOutRead));
            var stdoutTask = ReadPipeUtf8Async(TakeHandle(ref stdOutRead));
            var stderrTask = DrainPipeAsync(TakeHandle(ref stdErrRead));

            uint timeoutMs = (uint)Math.Clamp((long)timeout.TotalMilliseconds, 1000, int.MaxValue);
            uint wait = WaitForSingleObject(hProcess, timeoutMs);
            if (wait == WaitTimeout)
            {
                TryKillTree(pid, hProcess);
                ClosePseudoConsoleIfOpen(ref hPc);
                CloseIfOpen(ref ptyInWrite);
                WaitQuietly(ptyDrainTask, stdoutTask, stderrTask);
                result = new RunResult(Started: true, TimedOut: true, ExitCode: -1, Stdout: string.Empty);
                return true;
            }

            int exitCode = -1;
            if (wait == WaitObject0 && GetExitCodeProcess(hProcess, out uint code))
            {
                exitCode = unchecked((int)code);
            }

            // Close ConPTY so any background console host shuts down and ptyDrainTask finishes cleanly
            ClosePseudoConsoleIfOpen(ref hPc);
            CloseIfOpen(ref ptyInWrite);

            string stdout = string.Empty;
            try
            {
                if (stdoutTask.Wait(TimeSpan.FromSeconds(5)))
                {
                    stdout = stdoutTask.Result;
                }
            }
            catch
            {
                // Keep whatever was read
            }

            WaitQuietly(ptyDrainTask, stderrTask);
            result = new RunResult(Started: true, TimedOut: false, ExitCode: exitCode, Stdout: stdout);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (attrListInitialized)
            {
                DeleteProcThreadAttributeList(attrList);
            }

            if (attrList != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(attrList);
            }

            if (inheritHandlesPin.IsAllocated)
            {
                inheritHandlesPin.Free();
            }

            ClosePseudoConsoleIfOpen(ref hPc);
            CloseIfOpen(ref hThread);
            CloseIfOpen(ref hProcess);
            CloseIfOpen(ref ptyInRead);
            CloseIfOpen(ref ptyInWrite);
            CloseIfOpen(ref ptyOutRead);
            CloseIfOpen(ref ptyOutWrite);
            CloseIfOpen(ref stdInRead);
            CloseIfOpen(ref stdInWrite);
            CloseIfOpen(ref stdOutRead);
            CloseIfOpen(ref stdOutWrite);
            CloseIfOpen(ref stdErrRead);
            CloseIfOpen(ref stdErrWrite);
        }
    }

    private static RunResult RunFallback(string exe, IEnumerable<string> args, string workingDirectory, TimeSpan timeout)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = workingDirectory,
        };
        foreach (string arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = Process.Start(psi);
        if (proc is null)
        {
            return new RunResult(false, false, -1, string.Empty);
        }

        try
        {
            proc.StandardInput.Close();
        }
        catch
        {
            // Ignore if already closed
        }

        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();

        if (!proc.WaitForExit((int)timeout.TotalMilliseconds))
        {
            try
            {
                proc.Kill(entireProcessTree: true);
            }
            catch
            {
                // Already gone
            }

            return new RunResult(true, true, -1, string.Empty);
        }

        string stdout = stdoutTask.GetAwaiter().GetResult();
        _ = stderrTask.GetAwaiter().GetResult();
        return new RunResult(true, false, proc.ExitCode, stdout);
    }

    private static Task<string> ReadPipeUtf8Async(IntPtr handle) =>
        Task.Run(() =>
        {
            using var safeHandle = new SafeFileHandle(handle, ownsHandle: true);
            using var stream = new FileStream(safeHandle, FileAccess.Read, 4096, isAsync: false);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        });

    private static Task DrainPipeAsync(IntPtr handle) =>
        Task.Run(() =>
        {
            using var safeHandle = new SafeFileHandle(handle, ownsHandle: true);
            using var stream = new FileStream(safeHandle, FileAccess.Read, 4096, isAsync: false);
            byte[] buf = new byte[4096];
            try
            {
                while (stream.Read(buf, 0, buf.Length) > 0)
                {
                }
            }
            catch
            {
                // Pipe closed
            }
        });

    private static void TryKillTree(int pid, IntPtr hProcess)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            proc.Kill(entireProcessTree: true);
            return;
        }
        catch
        {
            // Fall back to direct termination
        }

        try
        {
            TerminateProcess(hProcess, 1);
        }
        catch
        {
            // Already exited
        }
    }

    private static void WaitQuietly(params Task[] tasks)
    {
        try
        {
            Task.WaitAll(tasks, TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Ignore drain timeout/errors on shutdown
        }
    }

    private static IntPtr TakeHandle(ref IntPtr handle)
    {
        IntPtr taken = handle;
        handle = IntPtr.Zero;
        return taken;
    }

    private static void CloseIfOpen(ref IntPtr handle)
    {
        if (handle != IntPtr.Zero)
        {
            CloseHandle(handle);
            handle = IntPtr.Zero;
        }
    }

    private static void ClosePseudoConsoleIfOpen(ref IntPtr hPc)
    {
        if (hPc != IntPtr.Zero)
        {
            ClosePseudoConsole(hPc);
            hPc = IntPtr.Zero;
        }
    }

    private static string BuildCommandLine(string exe, IEnumerable<string> args)
    {
        var sb = new StringBuilder();
        AppendQuotedArg(sb, exe);
        foreach (string arg in args)
        {
            sb.Append(' ');
            AppendQuotedArg(sb, arg);
        }

        return sb.ToString();
    }

    private static void AppendQuotedArg(StringBuilder sb, string arg)
    {
        if (arg.Length > 0 && arg.IndexOfAny([' ', '\t', '\n', '\v', '"']) < 0)
        {
            sb.Append(arg);
            return;
        }

        sb.Append('"');
        int backslashes = 0;
        foreach (char ch in arg)
        {
            if (ch == '\\')
            {
                backslashes++;
            }
            else if (ch == '"')
            {
                sb.Append('\\', (backslashes * 2) + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                }

                sb.Append(ch);
            }
        }

        if (backslashes > 0)
        {
            sb.Append('\\', backslashes * 2);
        }

        sb.Append('"');
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Coord(short x, short y)
    {
        public readonly short X = x;
        public readonly short Y = y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr SecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)]
        public bool InheritHandle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfoW
    {
        public int Cb;
        public IntPtr Reserved;
        public IntPtr Desktop;
        public IntPtr Title;
        public int X;
        public int Y;
        public int XSize;
        public int YSize;
        public int XCountChars;
        public int YCountChars;
        public int FillAttribute;
        public int Flags;
        public short ShowWindow;
        public short Reserved2;
        public IntPtr Reserved2Ptr;
        public IntPtr StdInput;
        public IntPtr StdOutput;
        public IntPtr StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoExW
    {
        public StartupInfoW StartupInfo;
        public IntPtr AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process;
        public IntPtr Thread;
        public int ProcessId;
        public int ThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreatePipe(out IntPtr hReadPipe, out IntPtr hWritePipe, ref SecurityAttributes lpPipeAttributes, uint nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetHandleInformation(IntPtr hObject, uint dwMask, uint dwFlags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int CreatePseudoConsole(Coord size, IntPtr hInput, IntPtr hOutput, uint dwFlags, out IntPtr phPC);

    [DllImport("kernel32.dll")]
    private static extern void ClosePseudoConsole(IntPtr hPC);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr lpAttributeList, int dwAttributeCount, int dwFlags, ref nuint lpSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(
        IntPtr lpAttributeList,
        uint dwFlags,
        IntPtr attribute,
        IntPtr lpValue,
        nuint cbSize,
        IntPtr lpPreviousValue,
        IntPtr lpReturnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(
        string? lpApplicationName,
        string lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref StartupInfoExW lpStartupInfo,
        out ProcessInformation lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
