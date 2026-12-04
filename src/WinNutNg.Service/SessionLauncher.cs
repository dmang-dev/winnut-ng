using System.ComponentModel;
using System.Runtime.InteropServices;

namespace WinNutNg.Service;

/// <summary>Starts a program in a user's session, as that user, from the service (which runs as SYSTEM in session 0).</summary>
internal static partial class SessionLauncher
{
    private const uint CreateUnicodeEnvironment = 0x00000400;

    /// <summary>Throws <see cref="Win32Exception"/> if nobody is logged on in that session, or the program won't start.</summary>
    public static void Start(int sessionId, string exe, string arguments)
    {
        if (!WTSQueryUserToken((uint)sessionId, out var token))
        {
            throw new Win32Exception();
        }

        var environment = IntPtr.Zero;
        var desktop = Marshal.StringToHGlobalUni(@"winsta0\default");
        try
        {
            if (!CreateEnvironmentBlock(out environment, token, inherit: false))
            {
                throw new Win32Exception();
            }

            var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Desktop = desktop };
            // CreateProcess may write to the command line, so it is a buffer of its own.
            var commandLine = $"\"{exe}\" {arguments}\0".ToCharArray();
            if (!CreateProcessAsUser(token, exe, commandLine, IntPtr.Zero, IntPtr.Zero, inheritHandles: false, CreateUnicodeEnvironment,
                    environment, Path.GetDirectoryName(exe), ref startup, out var process))
            {
                throw new Win32Exception();
            }

            CloseHandle(process.Process);
            CloseHandle(process.Thread);
        }
        finally
        {
            if (environment != IntPtr.Zero)
            {
                DestroyEnvironmentBlock(environment);
            }

            Marshal.FreeHGlobal(desktop);
            CloseHandle(token);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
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
        public short Reserved2Size;
        public IntPtr Reserved2;
        public IntPtr StdInput;
        public IntPtr StdOutput;
        public IntPtr StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process;
        public IntPtr Thread;
        public int ProcessId;
        public int ThreadId;
    }

    [LibraryImport("wtsapi32.dll", EntryPoint = "WTSQueryUserToken", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool WTSQueryUserToken(uint sessionId, out IntPtr token);

    [LibraryImport("userenv.dll", EntryPoint = "CreateEnvironmentBlock", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateEnvironmentBlock(out IntPtr environment, IntPtr token, [MarshalAs(UnmanagedType.Bool)] bool inherit);

    [LibraryImport("userenv.dll", EntryPoint = "DestroyEnvironmentBlock")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyEnvironmentBlock(IntPtr environment);

    [LibraryImport("advapi32.dll", EntryPoint = "CreateProcessAsUserW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateProcessAsUser(IntPtr token, string applicationName, [In, Out] char[] commandLine, IntPtr processAttributes,
        IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint creationFlags, IntPtr environment,
        string? currentDirectory, ref StartupInfo startupInfo, out ProcessInformation processInformation);

    [LibraryImport("kernel32.dll", EntryPoint = "CloseHandle")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr handle);
}
