// The ConPTY half of Microsoft's Pty.Net (github.com/microsoft/vs-pty.net,
// MIT), with the imports pointed at the pseudo-console Windows has
// carried since 1809 rather than the conhost that package ships beside
// itself, and without its winpty fallback. Kept as one file so it reads
// as what it is: CreatePipe twice, CreatePseudoConsole over the pipes,
// CreateProcess with the console in its attribute list.
//
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT license.

using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Lightspeed.Terminal;

/// <summary>A process behind a Windows pseudo-console. <see cref="Output"/>
/// is the VT stream it draws; <see cref="Input"/> is its keyboard. The
/// console dies with its handle, so a crash of ours leaves no orphan.</summary>
internal sealed class PseudoConsole : IPseudoTerminal
{
    private readonly SafePipeHandle _inputTheirs, _inputOurs, _outputTheirs, _outputOurs;
    private readonly SafePseudoConsoleHandle _console;
    private readonly SafeProcessHandle _process;
    private bool _disposed;

    public Stream Output { get; }
    public Stream Input { get; }
    public int ProcessId { get; }

    /// <param name="commandLine">As CreateProcess takes it: the program,
    /// quoted if it needs to be, then its arguments. A bare name is found
    /// on the PATH.</param>
    public PseudoConsole(string commandLine, string workingDirectory, int cols, int rows)
    {
        if (!CreatePipe(out _inputTheirs, out _inputOurs, IntPtr.Zero, 0))
            throw new InvalidOperationException("Could not create a pipe", new Win32Exception());
        if (!CreatePipe(out _outputOurs, out _outputTheirs, IntPtr.Zero, 0))
            throw new InvalidOperationException("Could not create a pipe", new Win32Exception());

        var hr = CreatePseudoConsole(new Coord(cols, rows), _inputTheirs, _outputTheirs, 0, out _console);
        if (hr != 0)
            Marshal.ThrowExceptionForHR(hr);

        // A process whose Ctrl+C is switched off (SetConsoleCtrlHandler
        // with no handler, or a CREATE_NEW_PROCESS_GROUP ancestor) hands
        // that state to every child it creates. Ours is whatever we were
        // launched under; clear it, or Ctrl+C reaches the console and
        // interrupts nothing, and the lines typed after it queue up
        // behind the command that should have died.
        SetConsoleCtrlHandler(IntPtr.Zero, false);

        var attributes = new AttributeList(_console);
        try
        {
            var startup = new STARTUPINFOEX
            {
                // USESTDHANDLES with no handles: the child's standard
                // handles come from the pseudo-console, not from ours.
                StartupInfo = { cb = Marshal.SizeOf<STARTUPINFOEX>(), dwFlags = STARTF_USESTDHANDLES },
                lpAttributeList = attributes.Pointer,
            };
            if (!CreateProcess(null, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                    EXTENDED_STARTUPINFO_PRESENT, IntPtr.Zero, workingDirectory,
                    ref startup, out var info))
            {
                var error = new Win32Exception();
                throw new InvalidOperationException($"Could not start {commandLine}: {error.Message}", error);
            }
            _process = new SafeProcessHandle(info.hProcess, ownsHandle: true);
            CloseHandle(info.hThread);
            ProcessId = info.dwProcessId;
        }
        catch
        {
            _console.Dispose();
            _inputTheirs.Dispose();
            _inputOurs.Dispose();
            _outputTheirs.Dispose();
            _outputOurs.Dispose();
            throw;
        }
        finally
        {
            attributes.Dispose();
        }

        // The console's ends of the pipes are held by the pseudo-console
        // now; ours become streams.
        Output = new AnonymousPipeClientStream(PipeDirection.In, _outputOurs);
        Input = new AnonymousPipeClientStream(PipeDirection.Out, _inputOurs);
    }

    public bool HasExited => _disposed || WaitForSingleObject(_process, 0) == 0;

    public int ExitCode => !_disposed && GetExitCodeProcess(_process, out var code) ? code : -1;

    public void Resize(int cols, int rows)
    {
        var hr = ResizePseudoConsole(_console, new Coord(cols, rows));
        if (hr != 0)
            Marshal.ThrowExceptionForHR(hr);
    }

    public void Kill() => TerminateProcess(_process, 1);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        // Our read end goes first: ClosePseudoConsole waits for the
        // console's last output to be drained, and closing the pipe is
        // what lets it stop waiting.
        Output.Dispose();
        Input.Dispose();
        _console.Dispose();
        _inputTheirs.Dispose();
        _outputTheirs.Dispose();
        _process.Dispose();
    }

    // -- kernel32 -----------------------------------------------------

    private const int EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
    private const int STARTF_USESTDHANDLES = 0x00000100;
    private static readonly IntPtr PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE = new(22 | 0x20000);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreatePipe(out SafePipeHandle hReadPipe, out SafePipeHandle hWritePipe, IntPtr lpPipeAttributes, int nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int CreatePseudoConsole(Coord size, SafePipeHandle hInput, SafePipeHandle hOutput, uint dwFlags, out SafePseudoConsoleHandle phPC);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int ResizePseudoConsole(SafePseudoConsoleHandle hPC, Coord size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void ClosePseudoConsole(IntPtr hPC);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr lpAttributeList, int dwAttributeCount, int dwFlags, ref IntPtr lpSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(IntPtr lpAttributeList, uint dwFlags, IntPtr attribute, IntPtr lpValue, IntPtr cbSize, IntPtr lpPreviousValue, IntPtr lpReturnSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcess(string? lpApplicationName, string lpCommandLine, IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, bool bInheritHandles, int dwCreationFlags, IntPtr lpEnvironment, string lpCurrentDirectory, ref STARTUPINFOEX lpStartupInfo, out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetConsoleCtrlHandler(IntPtr handlerRoutine, bool add);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle hProcess, out int lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeProcessHandle hProcess, uint uExitCode);

    [StructLayout(LayoutKind.Sequential)]
    private struct Coord(int x, int y)
    {
        public ushort X = (ushort)x;
        public ushort Y = (ushort)y;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public IntPtr lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8, CharSet = CharSet.Unicode)]
    private struct STARTUPINFOEX
    {
        public STARTUPINFO StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    private sealed class SafePseudoConsoleHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafePseudoConsoleHandle() : base(ownsHandle: true) { }

        protected override bool ReleaseHandle()
        {
            ClosePseudoConsole(handle);
            return true;
        }
    }

    /// <summary>The one-entry attribute list that hands CreateProcess
    /// the console.</summary>
    private sealed class AttributeList : IDisposable
    {
        public IntPtr Pointer { get; private set; }

        public AttributeList(SafePseudoConsoleHandle console)
        {
            var size = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            if (size == IntPtr.Zero)
                throw new InvalidOperationException("Could not size the attribute list", new Win32Exception());
            Pointer = Marshal.AllocHGlobal(size);
            if (!InitializeProcThreadAttributeList(Pointer, 1, 0, ref size))
            {
                Marshal.FreeHGlobal(Pointer);
                throw new InvalidOperationException("Could not initialise the attribute list", new Win32Exception());
            }
            var raw = console.DangerousGetHandle();
            if (!UpdateProcThreadAttribute(Pointer, 0, PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE, raw, IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
            {
                var error = new Win32Exception();
                Dispose();
                throw new InvalidOperationException("Could not attach the console", error);
            }
        }

        public void Dispose()
        {
            if (Pointer == IntPtr.Zero)
                return;
            DeleteProcThreadAttributeList(Pointer);
            Marshal.FreeHGlobal(Pointer);
            Pointer = IntPtr.Zero;
        }
    }
}
