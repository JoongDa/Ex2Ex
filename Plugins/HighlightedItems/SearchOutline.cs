namespace HighlightedItems;

using System;
using System.Runtime.InteropServices;

// Sample the game's thin gold search outline, independently of localized item text.
internal static class SearchOutline
{
    internal static bool Matches(Func<int,int,int> pixel, float x, float y, float width, float height)
    {
        if (!(width >= 12 && height >= 12)) return false;
        int Edge(bool vertical, float edge, int direction)
        {
            int start = (int)Math.Round(edge);
            for (int d = -3; d <= 3; d++)
            {
                int at = start + direction * d;
                int hits = 0;
                for (int n = 1; n <= 7; n++)
                {
                    int p = (int)(vertical ? y + height * n / 8 : x + width * n / 8);
                    int rgb = vertical ? pixel(at, p) : pixel(p, at);
                    if (Math.Abs((rgb >> 16 & 255) - 231) <= 12 &&
                        Math.Abs((rgb >> 8 & 255) - 180) <= 12 &&
                        Math.Abs((rgb & 255) - 119) <= 12) hits++;
                    if (n - hits > 1) break;
                }
                if (hits >= 6) return at;
            }
            return int.MinValue;
        }
        bool Pair(bool vertical, float pos, float length)
        {
            int a = Edge(vertical, pos, -1), b = Edge(vertical, pos + length - 1, 1);
            // Reject outlines formed only by the outside edges of four neighbouring matches.
            return a != int.MinValue && b != int.MinValue && b - a >= length - 4 && b - a < length + 0.1f;
        }
        return Pair(true, x, width) && Pair(false, y, height);
    }

    // Capture once on demand, never inside the render loop while idle.
    internal static int[] Capture(int x, int y, int width, int height)
    {
        if (width <= 0 || height <= 0 || (long)width * height > 16000000) return null;
        var screen = GetDC(0);
        if (screen == 0) return null;
        nint dc = 0, bitmap = 0, old = 0;
        try
        {
            dc = CreateCompatibleDC(screen);
            if (dc == 0) return null;
            var info = new int[] { 40, width, -height, (32 << 16) | 1, 0, 0, 0, 0, 0, 0 };
            bitmap = CreateDIBSection(screen, info, 0, out var pixels, 0, 0);
            if (bitmap == 0 || pixels == 0) return null;
            old = SelectObject(dc, bitmap);
            if (old == 0 || !BitBlt(dc, 0, 0, width, height, screen, x, y, 0x00CC0020)) return null;
            GdiFlush();
            var data = new int[width * height];
            Marshal.Copy(pixels, data, 0, data.Length);
            return data;
        }
        finally
        {
            if (old != 0) SelectObject(dc, old);
            if (bitmap != 0) DeleteObject(bitmap);
            if (dc != 0) DeleteDC(dc);
            ReleaseDC(0, screen);
        }
    }

    [DllImport("user32")] private static extern nint GetDC(nint window);
    [DllImport("user32")] private static extern int ReleaseDC(nint window, nint dc);
    [DllImport("gdi32")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32")] private static extern nint CreateDIBSection(nint dc, int[] info, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32")] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32")] private static extern bool BitBlt(nint dc, int x, int y, int w, int h, nint src, int sx, int sy, uint op);
    [DllImport("gdi32")] private static extern bool GdiFlush();
    [DllImport("gdi32")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32")] private static extern bool DeleteDC(nint dc);
}
