using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace TrayMinimizer;

/// <summary>
/// Fast, cached BitBlt probe of a window's top-right titlebar strip.
/// Measures exact visual background brightness (dark/light), exact titlebar height,
/// exact vertical center of native _ □ × glyphs, and exact horizontal button pitch
/// so our overlay button aligns to the exact pixel even on WinUI3 / Windows Terminal /
/// Electron / custom-chrome windows where DWMWA_CAPTION_BUTTON_BOUNDS reports stale 37px height.
/// </summary>
internal sealed class TitlebarMetricsProbe
{
    public readonly record struct TitlebarMetrics(
        bool IsDark,
        bool HasVisualCaption,
        int CenterYOffset,
        int TitlebarHeight,
        int ButtonPitch,
        int MinLeftFromRight,
        bool IsZoomed,
        int WindowWidth,
        DateTime TimestampUtc);

    private readonly Dictionary<IntPtr, TitlebarMetrics> _cache = new();
    private readonly Dictionary<string, TitlebarMetrics> _procFallback = new(StringComparer.OrdinalIgnoreCase);

    public void Invalidate(IntPtr hwnd) => _cache.Remove(hwnd);
    public void Clear() => _cache.Clear();

    public bool TryGetMetrics(
        IntPtr hwnd,
        string procName,
        Rectangle extRect,
        float scale,
        bool isZoomed,
        bool topRightUnobstructed,
        out TitlebarMetrics metrics)
    {
        DateTime now = DateTime.UtcNow;
        if (_cache.TryGetValue(hwnd, out TitlebarMetrics cached)
            && cached.IsZoomed == isZoomed
            && Math.Abs(cached.WindowWidth - extRect.Width) <= 2
            && (now - cached.TimestampUtc).TotalMilliseconds < 2500)
        {
            metrics = cached;
            return true;
        }

        if (topRightUnobstructed && ProbeScreenStrip(extRect, scale, isZoomed, out TitlebarMetrics fresh))
        {
            _cache[hwnd] = fresh;
            if (!string.IsNullOrEmpty(procName) && fresh.HasVisualCaption)
            {
                _procFallback[$"{procName}|{(isZoomed ? 1 : 0)}"] = fresh;
            }
            metrics = fresh;
            return true;
        }

        // Reuse last known measurement for this window or process if temporarily obstructed.
        if (_cache.TryGetValue(hwnd, out cached) && cached.IsZoomed == isZoomed)
        {
            metrics = cached;
            return true;
        }

        if (!string.IsNullOrEmpty(procName)
            && _procFallback.TryGetValue($"{procName}|{(isZoomed ? 1 : 0)}", out TitlebarMetrics procCached))
        {
            metrics = procCached;
            return true;
        }

        metrics = default;
        return false;
    }

    private static bool ProbeScreenStrip(Rectangle extRect, float scale, bool isZoomed, out TitlebarMetrics result)
    {
        result = default;
        int cellW = Math.Max(32, (int)Math.Round(46 * scale));
        int stripW = Math.Min(extRect.Width - 4, cellW * 3 + (int)Math.Round(24 * scale));
        int stripH = Math.Min(extRect.Height - 4, (int)Math.Round(58 * scale));
        if (stripW < cellW * 2 || stripH < (int)Math.Round(24 * scale)) return false;

        int srcX = extRect.Right - stripW;
        int srcY = extRect.Top;

        using var bmp = new Bitmap(stripW, stripH, PixelFormat.Format32bppRgb);
        IntPtr screenDc = NativeMethods.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) return false;

        try
        {
            using Graphics g = Graphics.FromImage(bmp);
            IntPtr destDc = g.GetHdc();
            try
            {
                if (!NativeMethods.BitBlt(destDc, 0, 0, stripW, stripH, screenDc, srcX, srcY, NativeMethods.SRCCOPY))
                {
                    return false;
                }
            }
            finally
            {
                g.ReleaseHdc(destDc);
            }
        }
        finally
        {
            NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
        }

        BitmapData bd = bmp.LockBits(new Rectangle(0, 0, stripW, stripH), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            int stride = bd.Stride;
            byte[] buf = new byte[stride * stripH];
            Marshal.Copy(bd.Scan0, buf, 0, buf.Length);

            // 1. Sample clean titlebar background color near the top (row 3..5) across the strip.
            int bgY = Math.Clamp((int)Math.Round(4 * scale), 2, stripH - 2);
            var rs = new List<int>(24);
            var gs = new List<int>(24);
            var bs = new List<int>(24);
            int sampleStep = Math.Max(2, stripW / 24);
            for (int x = 6; x < stripW - 14; x += sampleStep)
            {
                int o = bgY * stride + x * 4;
                bs.Add(buf[o]);
                gs.Add(buf[o + 1]);
                rs.Add(buf[o + 2]);
            }
            if (rs.Count == 0) return false;
            rs.Sort(); gs.Sort(); bs.Sort();
            int bgR = rs[rs.Count / 2];
            int bgG = gs[gs.Count / 2];
            int bgB = bs[bs.Count / 2];
            double bgLum = 0.299 * bgR + 0.587 * bgG + 0.114 * bgB;
            bool isDark = bgLum < 145.0;

            // 2. Detect where titlebar background ends vertically (transition into client area).
            int minBarH = (int)Math.Round(26 * scale);
            int titlebarH = stripH;
            for (int y = minBarH; y < stripH; y++)
            {
                int diffCount = 0;
                int totalChecked = 0;
                for (int x = 4; x < stripW - 8; x += 6)
                {
                    int o = y * stride + x * 4;
                    int d = Math.Abs(buf[o + 2] - bgR) + Math.Abs(buf[o + 1] - bgG) + Math.Abs(buf[o] - bgB);
                    if (d > 28) diffCount++;
                    totalChecked++;
                }
                if (totalChecked > 0 && diffCount >= totalChecked * 0.72)
                {
                    titlebarH = y;
                    break;
                }
            }

            // 3. Locate native × (close), □ (max), — (min) glyphs inside the rightmost 3 cells.
            int yMin = Math.Clamp((int)Math.Round(5 * scale), 2, Math.Max(2, titlebarH - 6));
            int yMax = Math.Clamp(titlebarH - (int)Math.Round(4 * scale), yMin + 4, stripH - 2);
            int padX = Math.Max(4, (int)Math.Round(6 * scale));

            bool hasClose = TryFindGlyph(buf, stride, stripW - cellW + padX, stripW - padX, yMin, yMax, bgR, bgG, bgB, scale, expectSquare: true, out double cxClose, out double cyClose);
            bool hasMax = TryFindGlyph(buf, stride, stripW - 2 * cellW + padX, stripW - cellW - padX, yMin, yMax, bgR, bgG, bgB, scale, expectSquare: true, out double cxMax, out double cyMax);
            bool hasMin = TryFindGlyph(buf, stride, stripW - 3 * cellW + padX, stripW - 2 * cellW - padX, yMin, yMax, bgR, bgG, bgB, scale, expectSquare: false, out double cxMin, out double cyMin);

            bool hasVisual = false;
            int centerYOffset = titlebarH / 2;
            int pitch = cellW;
            int minLeftFromRight = cellW * 3;

            if (hasClose && hasMax && Math.Abs(cyClose - cyMax) <= 3.5 * scale)
            {
                double measuredPitch = cxClose - cxMax;
                if (measuredPitch >= 32 * scale && measuredPitch <= 56 * scale)
                {
                    pitch = (int)Math.Round(measuredPitch);
                    centerYOffset = (int)Math.Round((cyClose + cyMax) / 2.0);
                    hasVisual = true;

                    if (hasMin && Math.Abs((cxMax - cxMin) - measuredPitch) <= 6 * scale)
                    {
                        minLeftFromRight = (int)Math.Round(stripW - (cxMin - measuredPitch / 2.0));
                    }
                    else
                    {
                        // 2-button or 3-button fallback anchored from cxMax
                        minLeftFromRight = (int)Math.Round(stripW - (cxMax - 1.5 * measuredPitch));
                    }
                }
            }
            else if (hasClose && !hasMax && hasMin)
            {
                double measuredPitch = (cxClose - cxMin) / 2.0;
                if (measuredPitch >= 32 * scale && measuredPitch <= 56 * scale)
                {
                    pitch = (int)Math.Round(measuredPitch);
                    centerYOffset = (int)Math.Round(cyClose);
                    minLeftFromRight = (int)Math.Round(stripW - (cxMin - measuredPitch / 2.0));
                    hasVisual = true;
                }
            }

            result = new TitlebarMetrics(
                IsDark: isDark,
                HasVisualCaption: hasVisual,
                CenterYOffset: Math.Clamp(centerYOffset, (int)Math.Round(12 * scale), Math.Max((int)Math.Round(14 * scale), stripH - (int)Math.Round(10 * scale))),
                TitlebarHeight: Math.Clamp(titlebarH, (int)Math.Round(26 * scale), (int)Math.Round(54 * scale)),
                ButtonPitch: Math.Clamp(pitch, (int)Math.Round(34 * scale), (int)Math.Round(54 * scale)),
                MinLeftFromRight: Math.Clamp(minLeftFromRight, (int)Math.Round(70 * scale), (int)Math.Round(210 * scale)),
                IsZoomed: isZoomed,
                WindowWidth: extRect.Width,
                TimestampUtc: DateTime.UtcNow);
            return true;
        }
        finally
        {
            bmp.UnlockBits(bd);
        }
    }

    private static bool TryFindGlyph(
        byte[] buf,
        int stride,
        int x0,
        int x1,
        int y0,
        int y1,
        int bgR,
        int bgG,
        int bgB,
        float scale,
        bool expectSquare,
        out double cx,
        out double cy)
    {
        cx = 0;
        cy = 0;
        if (x1 <= x0 + 4 || y1 <= y0 + 2) return false;

        int minX = int.MaxValue, maxX = int.MinValue;
        int minY = int.MaxValue, maxY = int.MinValue;
        int hits = 0;

        for (int y = y0; y <= y1; y++)
        {
            int rowOff = y * stride;
            for (int x = x0; x <= x1; x++)
            {
                int o = rowOff + x * 4;
                int d = Math.Abs(buf[o + 2] - bgR) + Math.Abs(buf[o + 1] - bgG) + Math.Abs(buf[o] - bgB);
                if (d >= 42)
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                    hits++;
                }
            }
        }

        if (hits < 4) return false;

        int gw = maxX - minX + 1;
        int gh = maxY - minY + 1;
        int minGlyphW = Math.Max(6, (int)Math.Round(7 * scale));
        int maxGlyphW = (int)Math.Round(20 * scale);
        int minGlyphH = expectSquare ? Math.Max(6, (int)Math.Round(7 * scale)) : 1;
        int maxGlyphH = (int)Math.Round(20 * scale);

        if (gw < minGlyphW || gw > maxGlyphW || gh < minGlyphH || gh > maxGlyphH) return false;

        cx = (minX + maxX) / 2.0;
        cy = (minY + maxY) / 2.0;
        return true;
    }
}
