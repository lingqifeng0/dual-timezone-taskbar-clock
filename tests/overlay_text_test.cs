using System;
using System.Drawing;
using System.Windows.Forms;
using NativeTaskbarClock;

internal static class OverlayTextTests
{
    private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
    private static int Width(Graphics graphics, string text, float size)
    {
        using (Font font = new Font("Segoe UI", size, FontStyle.Regular, GraphicsUnit.Pixel))
            return TextRenderer.MeasureText(graphics, text, font, new Size(int.MaxValue, int.MaxValue), ClockTextLayout.MeasureFlags).Width;
    }
    [STAThread] private static void Main()
    {
        using (Bitmap bitmap = new Bitmap(400, 150)) {
            bitmap.SetResolution(168, 168);
            using (Graphics graphics = Graphics.FromImage(bitmap)) {
                string[] full = { "2026/11/12", "20:53:09" };
                float preferred = 21f, minimum = 14f;
                for (char digit = '0'; digit <= '9'; ++digit) {
                    Check(Width(graphics, new string(digit, 8), preferred) <= Width(graphics, "88888888", preferred),
                        "digit reservation covers " + digit);
                }
                int width = Math.Max(Width(graphics, "8888/88/88", preferred), Width(graphics, "88:88:88", preferred)) - 8;
                float fitted = ClockTextLayout.FitFontSize(graphics, full, width, preferred, minimum);
                Check(fitted < preferred && fitted >= minimum, "narrow clock reduces font within readable bounds");
                Check(Width(graphics, full[0], fitted) + 1 <= width && Width(graphics, full[1], fitted) + 1 <= width,
                    "date and seconds both fit without ellipsis");
                float nextSecond = ClockTextLayout.FitFontSize(graphics, new[] { "2026/11/19", "20:53:58" }, width, preferred, minimum);
                Check(fitted == nextSecond, "size remains stable as digits change");
                Check(ClockTextLayout.FitFontSize(graphics, new[] { "12", "34" }, 300, preferred, minimum) == preferred,
                    "short content retains the original size");
                Check(ClockTextLayout.FitFontSize(graphics, new[] { new string('W', 100), "" }, 30, preferred, minimum) == minimum,
                    "very long text does not shrink below the minimum");
                Check(ClockTextLayout.FitFontSize(graphics, full, 0, preferred, minimum) == minimum,
                    "zero width is handled safely");
                Console.WriteLine("PASS: date and seconds fit; preferred size {0}, fitted {1}, available width {2}", preferred, fitted, width);
            }
        }
    }
}
