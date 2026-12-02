using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

internal static class RemoteTest
{
    private const uint Access = 0x0002 | 0x0400 | 0x0008 | 0x0020 | 0x0010;
    private const uint CommitReserve = 0x1000 | 0x2000, ReadWrite = 0x04, Release = 0x8000;

    [DllImport("kernel32.dll", SetLastError=true)] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", SetLastError=true)] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", SetLastError=true)] private static extern IntPtr VirtualAllocEx(IntPtr process, IntPtr address, UIntPtr size, uint type, uint protect);
    [DllImport("kernel32.dll", SetLastError=true)] private static extern bool VirtualFreeEx(IntPtr process, IntPtr address, UIntPtr size, uint type);
    [DllImport("kernel32.dll", SetLastError=true)] private static extern bool WriteProcessMemory(IntPtr process, IntPtr address, byte[] buffer, UIntPtr count, out UIntPtr written);
    [DllImport("kernel32.dll", SetLastError=true)] private static extern IntPtr CreateRemoteThread(IntPtr process, IntPtr attributes, UIntPtr size, IntPtr start, IntPtr parameter, uint flags, out uint threadId);
    [DllImport("kernel32.dll", SetLastError=true)] private static extern uint WaitForSingleObject(IntPtr handle, uint timeout);
    [DllImport("kernel32.dll", SetLastError=true)] private static extern bool GetExitCodeThread(IntPtr thread, out uint code);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] private static extern IntPtr LoadLibraryW(string path);
    [DllImport("kernel32.dll", CharSet=CharSet.Ansi, SetLastError=true)] private static extern IntPtr GetProcAddress(IntPtr module, string name);
    [DllImport("kernel32.dll", SetLastError=true)] private static extern bool FreeLibrary(IntPtr module);
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string name);

    [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)]
    private struct ClockOptionsTest
    {
        public uint Size, ControllerPid, TopIsChina, Reserved;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst=32)] public string LocalLabel;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst=32)] public string ChinaLabel;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst=64)] public string TimeFormat;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst=64)] public string DateFormat;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst=96)] public string TopTemplate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst=96)] public string BottomTemplate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst=128)] public string LocalZoneId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst=128)] public string TargetZoneId;
        public UIntPtr TestModule, TestTimeReturn, TestDateReturn, TestLocalReturn;
    }

    private static IntPtr FindModule(uint pid, string name)
    {
        using (Process p = Process.GetProcessById((int)pid))
            foreach (ProcessModule m in p.Modules)
                if (string.Equals(m.ModuleName, name, StringComparison.OrdinalIgnoreCase)) return m.BaseAddress;
        return IntPtr.Zero;
    }

    private static uint InvokeRemote(IntPtr process, IntPtr fn, byte[] data)
    {
        IntPtr ptr = IntPtr.Zero, thread = IntPtr.Zero;
        try {
            if (data != null) {
                ptr = VirtualAllocEx(process, IntPtr.Zero, (UIntPtr)(uint)data.Length, CommitReserve, ReadWrite);
                if (ptr == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                UIntPtr written;
                if (!WriteProcessMemory(process, ptr, data, (UIntPtr)(uint)data.Length, out written) || written.ToUInt64() != (ulong)data.Length)
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            }
            uint tid;
            thread = CreateRemoteThread(process, IntPtr.Zero, UIntPtr.Zero, fn, ptr, 0, out tid);
            if (thread == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            if (WaitForSingleObject(thread, 15000) != 0) throw new Exception("remote call timed out");
            uint code;
            if (!GetExitCodeThread(thread, out code)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            return code;
        } finally {
            if (thread != IntPtr.Zero) CloseHandle(thread);
            if (ptr != IntPtr.Zero) VirtualFreeEx(process, ptr, UIntPtr.Zero, Release);
        }
    }

    private static byte[] ToBytes(ClockOptionsTest value)
    {
        int size = Marshal.SizeOf(typeof(ClockOptionsTest));
        IntPtr p = Marshal.AllocHGlobal(size);
        try {
            Marshal.StructureToPtr(value, p, false);
            byte[] bytes = new byte[size];
            Marshal.Copy(p, bytes, 0, size);
            return bytes;
        } finally { Marshal.FreeHGlobal(p); }
    }

    private static void WaitFrame(Process fixture, string expected)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(8);
        string last = "";
        while (DateTime.UtcNow < deadline) {
            string line = fixture.StandardOutput.ReadLine();
            if (line == null) break;
            last = line.Trim();
            if (last == expected) return;
        }
        throw new Exception("expected " + expected + "; last output was " + last);
    }

    private static IntPtr RemoteLoader(uint pid)
    {
        IntPtr localBase = GetModuleHandleW("KernelBase.dll");
        IntPtr localLoader = GetProcAddress(localBase, "LoadLibraryW");
        IntPtr remoteBase = FindModule(pid, "KernelBase.dll");
        if (localBase == IntPtr.Zero || localLoader == IntPtr.Zero || remoteBase == IntPtr.Zero)
            throw new Exception("loader unavailable");
        return new IntPtr(remoteBase.ToInt64() + (localLoader.ToInt64() - localBase.ToInt64()));
    }

    public static void Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--guardian") {
            System.Threading.Thread.Sleep(30000);
            return;
        }
        if (args.Length != 3) throw new Exception("Usage: remote_test.exe <fixture.exe> <test.dll> <prod.dll>");
        string fixturePath = Path.GetFullPath(args[0]);
        string testDll = Path.GetFullPath(args[1]);
        string prodDll = Path.GetFullPath(args[2]);

        // 1. Remote injection, controller-death auto-restore, reapply, explicit uninstall.
        ProcessStartInfo psi = new ProcessStartInfo(fixturePath);
        psi.WorkingDirectory = Path.GetDirectoryName(fixturePath);
        psi.UseShellExecute = false;
        psi.RedirectStandardOutput = true;
        Process fixture = Process.Start(psi);
        Process guardian = null;
        IntPtr process = IntPtr.Zero;
        IntPtr localHook = IntPtr.Zero;
        try {
            string readyLine = fixture.StandardOutput.ReadLine();
            string[] ready = readyLine == null ? new string[0] : readyLine.Trim().Split(' ');
            if (ready.Length != 6 || ready[0] != "READY") throw new Exception("unexpected READY line: " + readyLine);
            uint pid = uint.Parse(ready[1]);
            ulong modBase = ulong.Parse(ready[2]);
            ulong tRet = ulong.Parse(ready[3]);
            ulong dRet = ulong.Parse(ready[4]);
            ulong lRet = ulong.Parse(ready[5]);

            process = OpenProcess(Access, false, pid);
            if (process == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            InvokeRemote(process, RemoteLoader(pid), Encoding.Unicode.GetBytes(testDll + "\0"));
            IntPtr remoteHook = FindModule(pid, Path.GetFileName(testDll));
            if (remoteHook == IntPtr.Zero) throw new Exception("test DLL did not load");

            localHook = LoadLibraryW(testDll);
            if (localHook == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            IntPtr install = new IntPtr(remoteHook.ToInt64() + (GetProcAddress(localHook, "InstallClockHook").ToInt64() - localHook.ToInt64()));
            IntPtr uninstall = new IntPtr(remoteHook.ToInt64() + (GetProcAddress(localHook, "UninstallClockHook").ToInt64() - localHook.ToInt64()));

            ProcessStartInfo gsi = new ProcessStartInfo(typeof(RemoteTest).Assembly.Location, "--guardian");
            gsi.UseShellExecute = false;
            gsi.CreateNoWindow = true;
            guardian = Process.Start(gsi);

            ClockOptionsTest options = new ClockOptionsTest();
            options.Size = (uint)Marshal.SizeOf(typeof(ClockOptionsTest));
            options.ControllerPid = (uint)guardian.Id;
            options.TopIsChina = 0;
            options.Reserved = 1;
            options.LocalLabel = "USA";
            options.ChinaLabel = "CHINA";
            options.TimeFormat = "HH:mm";
            options.DateFormat = "yyyy/MM/dd";
            options.TopTemplate = "%label% %time%";
            options.BottomTemplate = "%label% %time%";
            options.LocalZoneId = "";
            options.TargetZoneId = "China Standard Time";
            options.TestModule = new UIntPtr(modBase);
            options.TestTimeReturn = new UIntPtr(tRet);
            options.TestDateReturn = new UIntPtr(dRet);
            options.TestLocalReturn = new UIntPtr(lRet);

            uint st = InvokeRemote(process, install, ToBytes(options));
            if (st != 0) throw new Exception("remote install failed: " + st);
            WaitFrame(fixture, "FRAME 1 1 0 1");

            guardian.Kill();
            guardian.WaitForExit(5000);
            guardian.Dispose();
            guardian = null;
            WaitFrame(fixture, "FRAME 0 0 0 0");

            options.ControllerPid = (uint)Process.GetCurrentProcess().Id;
            st = InvokeRemote(process, install, ToBytes(options));
            if (st != 0) throw new Exception("remote reinstall failed: " + st);
            WaitFrame(fixture, "FRAME 1 1 0 1");

            st = InvokeRemote(process, uninstall, null);
            if (st != 0) throw new Exception("remote uninstall failed: " + st);
            WaitFrame(fixture, "FRAME 0 0 0 0");
            Console.WriteLine("PASS: remote injection into fixture, controller-death cleanup, reapply and restoration");
        } finally {
            if (localHook != IntPtr.Zero) FreeLibrary(localHook);
            if (guardian != null) { try { guardian.Kill(); guardian.WaitForExit(5000); } catch { } guardian.Dispose(); }
            if (process != IntPtr.Zero) CloseHandle(process);
            try { fixture.Kill(); fixture.WaitForExit(5000); } catch { }
            fixture.Dispose();
        }

        // 2. Verify production DLL loads cleanly into a fresh child process.
        Process prodFixture = Process.Start(psi);
        IntPtr prodProcess = IntPtr.Zero;
        try {
            string readyLine = prodFixture.StandardOutput.ReadLine();
            string[] ready = readyLine == null ? new string[0] : readyLine.Trim().Split(' ');
            if (ready.Length < 2 || ready[0] != "READY") throw new Exception("prod fixture did not start");
            uint pid = uint.Parse(ready[1]);
            prodProcess = OpenProcess(Access, false, pid);
            if (prodProcess == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            InvokeRemote(prodProcess, RemoteLoader(pid), Encoding.Unicode.GetBytes(prodDll + "\0"));
            if (FindModule(pid, Path.GetFileName(prodDll)) == IntPtr.Zero)
                throw new Exception("production module did not load into child process");
            Console.WriteLine("PASS: production module loads into a child process");
        } finally {
            if (prodProcess != IntPtr.Zero) CloseHandle(prodProcess);
            try { prodFixture.Kill(); prodFixture.WaitForExit(5000); } catch { }
            prodFixture.Dispose();
        }
    }
}
