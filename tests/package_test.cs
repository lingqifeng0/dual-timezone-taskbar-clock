using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

internal static class PackageTest
{
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    private static extern IntPtr LoadLibraryW(string path);
    [DllImport("kernel32.dll", CharSet=CharSet.Ansi, SetLastError=true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);
    [DllImport("kernel32.dll")] private static extern bool FreeLibrary(IntPtr module);
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }

    private static List<string> ReadImportedDlls(byte[] pe)
    {
        int lf = BitConverter.ToInt32(pe, 0x3c);
        int nsec = BitConverter.ToUInt16(pe, lf + 6);
        int opt = BitConverter.ToUInt16(pe, lf + 20);
        int impRva = BitConverter.ToInt32(pe, lf + 24 + 120);
        int secOff = lf + 24 + opt;
        Func<uint, int> rvaToOff = delegate(uint rva) {
            for (int i = 0; i < nsec; ++i) {
                int o = secOff + i * 40;
                uint vs = BitConverter.ToUInt32(pe, o + 8);
                uint va = BitConverter.ToUInt32(pe, o + 12);
                uint rs = BitConverter.ToUInt32(pe, o + 16);
                uint ro = BitConverter.ToUInt32(pe, o + 20);
                uint span = vs > rs ? vs : rs;
                if (rva >= va && rva < va + span) return (int)(ro + (rva - va));
            }
            return -1;
        };
        List<string> dlls = new List<string>();
        int off = rvaToOff((uint)impRva);
        Check(off >= 0, "valid import table offset");
        while (true) {
            uint nameRva = BitConverter.ToUInt32(pe, off + 12);
            if (nameRva == 0) break;
            int no = rvaToOff(nameRva);
            int end = no;
            while (pe[end] != 0) end++;
            dlls.Add(Encoding.ASCII.GetString(pe, no, end - no));
            off += 20;
        }
        return dlls;
    }

    public static void Main(string[] args)
    {
        if (args.Length != 1) throw new Exception("Supply the single executable path");
        string root = Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string scratch = Path.GetFullPath(Path.Combine(root, "package-check-" + Guid.NewGuid().ToString("N")));
        Check(scratch.StartsWith(root, StringComparison.OrdinalIgnoreCase), "test directory containment");
        try {
            Directory.CreateDirectory(scratch);
            string copied = Path.Combine(scratch, "TimeZoneClock.exe");
            File.Copy(args[0], copied);
            Check(Directory.GetFiles(scratch).Length == 1, "only one executable in copied folder");
            Assembly app = Assembly.Load(File.ReadAllBytes(copied));
            byte[] module;
            using (Stream resource = app.GetManifestResourceStream("ClockNativeV8.dll")) {
                Check(resource != null, "embedded module ClockNativeV8.dll exists");
                using (MemoryStream mem = new MemoryStream()) { resource.CopyTo(mem); module = mem.ToArray(); }
            }
            Check(module.Length > 10000 && module[0] == 'M' && module[1] == 'Z', "embedded module is a PE file");
            List<string> imports = ReadImportedDlls(module);
            foreach (string dll in imports) {
                Check(dll.IndexOf("vcruntime", StringComparison.OrdinalIgnoreCase) < 0 &&
                      dll.IndexOf("msvcp", StringComparison.OrdinalIgnoreCase) < 0,
                      "embedded module must not depend on VC++ redistributable: " + dll);
            }
            Type options = app.GetType("NativeTaskbarClock.ClockOptions", true);
            Check(Marshal.SizeOf(options) == 1296, "controller and native module ABI size");
            Type settingsType = app.GetType("NativeTaskbarClock.ClockSettings", true);
            object settings = Activator.CreateInstance(settingsType, true);
            settingsType.GetField("LocalLabel").SetValue(settings, "");
            settingsType.GetField("ChinaLabel").SetValue(settings, "CN");
            settingsType.GetField("TopTemplate").SetValue(settings, "%label% %time%");
            settingsType.GetField("BottomTemplate").SetValue(settings, "%label% %time%");
            Type controller = app.GetType("NativeTaskbarClock.Controller", true);
            MethodInfo buildOptions = controller.GetMethod("BuildOptions", BindingFlags.Static | BindingFlags.NonPublic);
            object actualOptions = buildOptions.Invoke(null, new[] { settings });
            Check((string)options.GetField("TopTemplate").GetValue(actualOptions) == "%time%" &&
                (string)options.GetField("BottomTemplate").GetValue(actualOptions) == "%label% %time%", "taskbar receives no blank label or implicit space");
            settingsType.GetField("TopIsChina").SetValue(settings, true);
            actualOptions = buildOptions.Invoke(null, new[] { settings });
            Check((string)options.GetField("TopTemplate").GetValue(actualOptions) == "%label% %time%" &&
                (string)options.GetField("BottomTemplate").GetValue(actualOptions) == "%time%", "taskbar normalizes the correct row when zones are reversed");
            Type storage = app.GetType("NativeTaskbarClock.ClockStorage", true);
            MethodInfo extract = storage.GetMethod("ExtractModule", BindingFlags.Static | BindingFlags.NonPublic,
                null, new[] { typeof(string), typeof(byte[]) }, null);
            string modulePath = (string)extract.Invoke(null, new object[] { Path.Combine(scratch, "data"), module });
            using (SHA256 sha = SHA256.Create()) {
                string actual = BitConverter.ToString(sha.ComputeHash(File.ReadAllBytes(modulePath)));
                string expected = BitConverter.ToString(sha.ComputeHash(module));
                Check(actual == expected, "extracted module matches embedded resource");
            }
            IntPtr library = LoadLibraryW(modulePath);
            Check(library != IntPtr.Zero, "load extracted module in test process");
            try { Check(GetProcAddress(library, "InstallClockHook") != IntPtr.Zero && GetProcAddress(library, "UninstallClockHook") != IntPtr.Zero, "module exports"); }
            finally { FreeLibrary(library); }
            using (Icon icon = Icon.ExtractAssociatedIcon(copied)) {
                Check(icon != null, "EXE has an icon");
                using (Bitmap bmp = icon.ToBitmap()) Check(bmp.Width >= 16 && bmp.Height >= 16, "icon renders");
            }
            Console.WriteLine("PASS: copied single EXE, icon, embedded native module (imports: " + string.Join(", ", imports) + ") and ABI");
        } finally { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); }
    }
}
