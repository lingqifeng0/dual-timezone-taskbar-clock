using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using System.Windows.Forms;

namespace NativeTaskbarClock
{
    internal sealed class ClockAnchor
    {
        public IntPtr Taskbar;
        public Rectangle Bounds;
    }

    // Read-only discovery: never patches Explorer or assumes a DLL hash/address.
    internal static class TaskbarLocator
    {
        private delegate bool EnumWindowCallback(IntPtr hwnd, IntPtr parameter);
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowCallback callback, IntPtr parameter);
        [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int max);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
        [StructLayout(LayoutKind.Sequential)] internal struct NativeRect { public int Left, Top, Right, Bottom; }

        internal static bool IsClock(string id, string className, string name)
        {
            id = id ?? ""; className = className ?? ""; name = name ?? "";
            if (string.Equals(className, "TrayClockWClass", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(className, "ClockButton", StringComparison.OrdinalIgnoreCase)) return true;
            if (id.IndexOf("DateTimeIcon", StringComparison.OrdinalIgnoreCase) >= 0 ||
                id.IndexOf("ClockButton", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            // Current Windows 11 exposes the clock as an OmniButton. Require a
            // time in its accessible name so other notification buttons cannot match.
            return string.Equals(className, "SystemTray.OmniButton", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(id, "SystemTrayIcon", StringComparison.OrdinalIgnoreCase) &&
                Regex.IsMatch(name, @"\d{1,2}\s*[:：.٫]\s*\d{2}|\d{1,2}\s*[时時]\s*\d{1,2}\s*分", RegexOptions.CultureInvariant);
        }

        internal static bool IsUsable(Rectangle clock, Rectangle taskbar, Rectangle screen)
        {
            if (clock.Width < 24 || clock.Height < 16 || clock.Width > taskbar.Width || clock.Height > taskbar.Height + 4) return false;
            Rectangle inBar = Rectangle.Intersect(clock, taskbar);
            Rectangle onScreen = Rectangle.Intersect(clock, screen);
            // If the taskbar is hidden or partially outside the monitor, do not
            // leave a detached clock floating over unrelated content.
            return inBar.Width >= clock.Width - 4 && inBar.Height >= clock.Height - 4 &&
                onScreen.Width >= clock.Width - 2 && onScreen.Height >= clock.Height - 2;
        }

        internal static List<ClockAnchor> Find()
        {
            List<IntPtr> taskbars = new List<IntPtr>();
            EnumWindows(delegate(IntPtr hwnd, IntPtr ignored) {
                StringBuilder name = new StringBuilder(128);
                GetClassName(hwnd, name, name.Capacity);
                if ((name.ToString() == "Shell_TrayWnd" || name.ToString() == "Shell_SecondaryTrayWnd") && IsWindowVisible(hwnd)) taskbars.Add(hwnd);
                return true;
            }, IntPtr.Zero);
            List<ClockAnchor> result = new List<ClockAnchor>();
            foreach (IntPtr taskbar in taskbars) {
                try {
                    NativeRect rawBar;
                    if (!GetWindowRect(taskbar, out rawBar)) continue;
                    Rectangle bar = Rectangle.FromLTRB(rawBar.Left, rawBar.Top, rawBar.Right, rawBar.Bottom);
                    AutomationElement root = AutomationElement.FromHandle(taskbar);
                    if (root == null) continue;
                    AutomationElementCollection buttons = root.FindAll(TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
                    List<Rectangle> matches = new List<Rectangle>();
                    foreach (AutomationElement button in buttons) {
                        AutomationElement.AutomationElementInformation p = button.Current;
                        if (p.IsOffscreen || !IsClock(p.AutomationId, p.ClassName, p.Name)) continue;
                        System.Windows.Rect r = p.BoundingRectangle;
                        if (r.IsEmpty || double.IsNaN(r.X) || double.IsNaN(r.Y)) continue;
                        Rectangle rect = Rectangle.FromLTRB((int)Math.Round(r.Left), (int)Math.Round(r.Top),
                            (int)Math.Round(r.Right), (int)Math.Round(r.Bottom));
                        if (IsUsable(rect, bar, Screen.FromRectangle(rect).Bounds)) matches.Add(rect);
                    }
                    // Fail closed if the provider reports ambiguous candidates.
                    if (matches.Count == 1) result.Add(new ClockAnchor { Taskbar = taskbar, Bounds = matches[0] });
                } catch (ElementNotAvailableException) { }
                  catch (InvalidOperationException) { }
                  catch (System.Runtime.InteropServices.COMException) { }
            }
            return result;
        }

        internal static bool IsStillUsable(ClockAnchor anchor)
        {
            NativeRect raw;
            if (!IsWindowVisible(anchor.Taskbar) || !GetWindowRect(anchor.Taskbar, out raw)) return false;
            Rectangle taskbar = Rectangle.FromLTRB(raw.Left, raw.Top, raw.Right, raw.Bottom);
            return IsUsable(anchor.Bounds, taskbar, Screen.FromRectangle(anchor.Bounds).Bounds);
        }
    }

    internal static class ClockTextLayout
    {
        internal const TextFormatFlags MeasureFlags = TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;

        internal static float FitFontSize(Graphics graphics, string[] text, int width, float preferred, float minimum)
        {
            if (width <= 0) return minimum;
            for (float size = preferred; size >= minimum; size -= 1.0f) {
                using (Font font = new Font("Segoe UI", size, FontStyle.Regular, GraphicsUnit.Pixel)) {
                    bool fits = true;
                    foreach (string line in text) {
                        // Reserve for the widest decimal digit so seconds do not
                        // make the font change size as the clock ticks.
                        string sample = Regex.Replace(line ?? "", @"[0-9]", "8");
                        int measured = TextRenderer.MeasureText(graphics, sample, font,
                            new Size(int.MaxValue, int.MaxValue), MeasureFlags).Width;
                        if (measured + 1 > width) { fits = false; break; }
                    }
                    if (fits) return size;
                }
            }
            return minimum;
        }
    }

    internal sealed class TaskbarOverlay : Form
    {
        private const int WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_LAYERED = 0x80000, WS_EX_NOACTIVATE = 0x8000000;
        private const uint SWP_NOACTIVATE = 0x10, SWP_SHOWWINDOW = 0x40;
        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
        [DllImport("user32.dll", SetLastError=true)] private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint colorKey, byte alpha, uint flags);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out TaskbarLocator.NativeRect rect);
        [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int max);
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
        [DllImport("gdi32.dll")] private static extern uint GetPixel(IntPtr dc, int x, int y);
        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);

        private string[] lines = { "", "" };
        private Color background = Color.FromArgb(32, 32, 32), foreground = Color.White;
        private float pixelSize = 12;
        private Rectangle lastBounds;

        internal TaskbarOverlay()
        {
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
#if CLOCK_VISUAL_TEST
            ShowInTaskbar = true;
            Text = "双时区时钟显示检查";
#else
            ShowInTaskbar = false;
#endif
            StartPosition = FormStartPosition.Manual;
            DoubleBuffered = true;
        }
        protected override bool ShowWithoutActivation { get { return true; } }
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            // WS_EX_LAYERED windows need an explicit alpha before they can paint.
            if (!SetLayeredWindowAttributes(Handle, 0, 255, 2))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "无法显示任务栏时钟覆盖层");
        }
        protected override CreateParams CreateParams {
            get {
                CreateParams p = base.CreateParams;
                p.ExStyle |= WS_EX_TRANSPARENT | WS_EX_LAYERED | WS_EX_NOACTIVATE;
#if !CLOCK_VISUAL_TEST
                p.ExStyle |= WS_EX_TOOLWINDOW;
#endif
                return p;
            }
        }
        protected override void WndProc(ref Message m)
        {
            const int WM_NCHITTEST = 0x84, HTTRANSPARENT = -1;
            if (m.Msg == WM_NCHITTEST) { m.Result = new IntPtr(HTTRANSPARENT); return; }
            base.WndProc(ref m);
        }
        internal void UpdateClock(ClockAnchor anchor, string[] newLines)
        {
            if (!TaskbarLocator.IsStillUsable(anchor) || IsFullscreenOver(anchor.Bounds)) { if (Visible) Hide(); return; }
            lines = newLines;
            lastBounds = anchor.Bounds;
            Color sampled;
            if (TryBackground(anchor.Bounds, out sampled)) background = sampled;
            double brightness = (background.R * 0.299 + background.G * 0.587 + background.B * 0.114) / 255.0;
            foreground = brightness > 0.57 ? Color.Black : Color.White;
            uint dpi = 96;
            try { dpi = GetDpiForWindow(anchor.Taskbar); } catch (EntryPointNotFoundException) { }
            if (dpi < 72 || dpi > 480) dpi = 96;
            pixelSize = 12.0f * dpi / 96.0f;
            if (!Visible) Show();
            SetWindowPos(Handle, HWND_TOPMOST, lastBounds.X, lastBounds.Y, lastBounds.Width, lastBounds.Height, SWP_NOACTIVATE | SWP_SHOWWINDOW);
            Invalidate();
        }
        private static bool TryBackground(Rectangle rect, out Color color)
        {
            color = Color.Empty;
            Rectangle screen = Screen.FromRectangle(rect).Bounds;
            int x = Math.Max(screen.Left, rect.Left - 4);
            int y = Math.Min(screen.Bottom - 1, rect.Top + 3);
            IntPtr dc = GetDC(IntPtr.Zero);
            if (dc == IntPtr.Zero) return false;
            try {
                uint value = GetPixel(dc, x, y);
                if (value == 0xffffffff) return false;
                color = Color.FromArgb((int)(value & 255), (int)((value >> 8) & 255), (int)((value >> 16) & 255));
                return true;
            } finally { ReleaseDC(IntPtr.Zero, dc); }
        }
        internal static bool IsFullscreenOver(Rectangle clock)
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero || IsIconic(hwnd)) return false;
            StringBuilder name = new StringBuilder(128);
            GetClassName(hwnd, name, name.Capacity);
            string cls = name.ToString();
            if (cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd" || cls == "Progman" || cls == "WorkerW") return false;
            TaskbarLocator.NativeRect rect;
            if (!GetWindowRect(hwnd, out rect)) return false;
            Rectangle screen = Screen.FromRectangle(clock).Bounds;
            return rect.Left <= screen.Left && rect.Top <= screen.Top && rect.Right >= screen.Right && rect.Bottom >= screen.Bottom;
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(background);
            int textWidth = Math.Max(0, ClientSize.Width - 4);
            float fittedSize = ClockTextLayout.FitFontSize(e.Graphics, lines, textWidth, pixelSize, pixelSize * 2.0f / 3.0f);
            using (Font font = new Font("Segoe UI", fittedSize, FontStyle.Regular, GraphicsUnit.Pixel)) {
                int lineHeight = Math.Min(ClientSize.Height / 2, (int)Math.Ceiling(font.GetHeight(e.Graphics) + fittedSize * 0.25f));
                int firstY = Math.Max(0, (ClientSize.Height - 2 * lineHeight) / 2);
                TextFormatFlags flags = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                    TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
                TextRenderer.DrawText(e.Graphics, lines[0], font, new Rectangle(2, firstY, textWidth, lineHeight), foreground, flags);
                TextRenderer.DrawText(e.Graphics, lines[1], font, new Rectangle(2, firstY + lineHeight, textWidth, lineHeight), foreground, flags);
            }
        }
    }
}
