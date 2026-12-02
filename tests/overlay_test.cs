using System;
using System.Drawing;
using System.Runtime.InteropServices;
using NativeTaskbarClock;

internal static class OverlayTests
{
    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    [MTAThread]
    private static void Main(string[] args)
    {
        try { SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch (EntryPointNotFoundException) { }
        Check(TaskbarLocator.IsClock("SystemTrayIcon", "SystemTray.OmniButton", "时钟 3:45 2026/11/12"), "current Windows clock recognized");
        Check(TaskbarLocator.IsClock("SystemTrayIcon", "SystemTray.OmniButton", "Clock 15:45 12/11/2026"), "localized clock recognized");
        Check(!TaskbarLocator.IsClock("SystemTrayIcon", "SystemTray.NormalButton", "网络 15:45"), "unrelated tray button rejected");
        Check(!TaskbarLocator.IsClock("SystemTrayIcon", "SystemTray.OmniButton", "Notification center"), "ambiguous button rejected");
        Check(TaskbarLocator.IsClock("", "TrayClockWClass", ""), "classic clock recognized");
        Rectangle bar = new Rectangle(0, 1032, 1920, 48), screen = new Rectangle(0, 0, 1920, 1080);
        Check(TaskbarLocator.IsUsable(new Rectangle(1800, 1032, 110, 48), bar, screen), "visible clock accepted");
        Check(!TaskbarLocator.IsUsable(new Rectangle(1800, 1072, 110, 48), bar, screen), "hidden clock rejected");
        Check(!TaskbarLocator.IsUsable(new Rectangle(-20, 1032, 100, 48), bar, screen), "partially off-screen clock rejected");
        Check(!TaskbarLocator.IsUsable(new Rectangle(1800, 1032, 4, 48), bar, screen), "invalid size rejected");
        if (args.Length > 0 && args[0] == "--live") {
            var anchors = TaskbarLocator.Find();
            Check(anchors.Count > 0, "live taskbar clock located");
            foreach (var anchor in anchors) Console.WriteLine("Live taskbar clock: " + anchor.Bounds);
        }
        Console.WriteLine("PASS: conservative clock matching and geometry");
    }
}
