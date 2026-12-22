// Runs a PowerShell test script on a separate Windows desktop that is never shown, so nothing it opens can take focus,
// be seen, or get mouse and keyboard input on the user's desktop. Everything the script starts runs in a job object
// and is closed when the script ends or times out.
// usage: deskrun <desktop name> <timeout seconds> <output file> <script.ps1>
using System.Runtime.InteropServices;
using System.Text;

if (args.Length < 4) { Console.Error.WriteLine("usage: deskrun <desktop> <timeout s> <output file> <script.ps1>"); return 2; }
string name = args[0], output = args[2], script = args[3]; int timeout = int.Parse(args[1]);

IntPtr desk = N.CreateDesktop(name, IntPtr.Zero, IntPtr.Zero, 0, 0x10000000 /* GENERIC_ALL */, IntPtr.Zero);
if (desk == IntPtr.Zero) { Console.Error.WriteLine("CreateDesktop failed: " + Marshal.GetLastWin32Error()); return 3; }

IntPtr job = N.CreateJobObject(IntPtr.Zero, null);
var info = new N.JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
info.BasicLimitInformation.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
N.SetInformationJobObject(job, 9 /* JobObjectExtendedLimitInformation */, ref info, Marshal.SizeOf(info));

string cmd = $"powershell.exe -NoProfile -ExecutionPolicy Bypass -Command \"& '{script}' *>&1 | Out-File -Width 250 -Encoding utf8 '{output}'\"";
var si = new N.STARTUPINFO { cb = Marshal.SizeOf<N.STARTUPINFO>(), lpDesktop = "WinSta0\\" + name };
const uint CREATE_SUSPENDED = 0x4, CREATE_NO_WINDOW = 0x08000000, BELOW_NORMAL = 0x4000;
if (!N.CreateProcess(null, new StringBuilder(cmd), IntPtr.Zero, IntPtr.Zero, false, CREATE_SUSPENDED | CREATE_NO_WINDOW | BELOW_NORMAL,
                     IntPtr.Zero, null, ref si, out var pi))
{ Console.Error.WriteLine("CreateProcess failed: " + Marshal.GetLastWin32Error()); return 4; }
N.AssignProcessToJobObject(job, pi.hProcess);
N.ResumeThread(pi.hThread);

uint wait = N.WaitForSingleObject(pi.hProcess, (uint)timeout * 1000);
if (wait != 0) Console.Error.WriteLine($"timed out after {timeout} s; closing everything the test started");
N.GetExitCodeProcess(pi.hProcess, out uint code);
N.CloseHandle(pi.hThread); N.CloseHandle(pi.hProcess);
N.CloseHandle(job);   // kills anything still running from the test (Nocturne, yt-dlp, ...)
Thread.Sleep(500);
N.CloseDesktop(desk);
return wait == 0 ? (int)code : 1;

static class N
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct STARTUPINFO
    {
        public int cb; public string? lpReserved; public string? lpDesktop; public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }
    [StructLayout(LayoutKind.Sequential)] public struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }
    [StructLayout(LayoutKind.Sequential)]
    public struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit; public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize; public uint ActiveProcessLimit;
        public UIntPtr Affinity; public uint PriorityClass, SchedulingClass;
    }
    [StructLayout(LayoutKind.Sequential)] public struct IO_COUNTERS { public ulong a, b, c, d, e, f; }
    [StructLayout(LayoutKind.Sequential)]
    public struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation; public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern IntPtr CreateDesktop(string name, IntPtr dev, IntPtr mode, uint flags, uint access, IntPtr sa);
    [DllImport("user32.dll")] public static extern bool CloseDesktop(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool CreateProcess(string? app, StringBuilder cmd, IntPtr pa, IntPtr ta, bool inherit, uint flags, IntPtr env, string? dir, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr CreateJobObject(IntPtr sa, string? name);
    [DllImport("kernel32.dll")] public static extern bool SetInformationJobObject(IntPtr job, int cls, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info, int size);
    [DllImport("kernel32.dll")] public static extern bool AssignProcessToJobObject(IntPtr job, IntPtr proc);
    [DllImport("kernel32.dll")] public static extern uint ResumeThread(IntPtr t);
    [DllImport("kernel32.dll")] public static extern uint WaitForSingleObject(IntPtr h, uint ms);
    [DllImport("kernel32.dll")] public static extern bool GetExitCodeProcess(IntPtr h, out uint code);
    [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);
}
