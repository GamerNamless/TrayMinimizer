using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace TrayMinimizer;

internal static class IconRenderer
{
    public static void DrawInterlockingSquares(
        Graphics g,
        RectangleF bounds,
        Color strokeColor,
        float strokeScale = 1f)
    {
        float size = Math.Min(bounds.Width, bounds.Height);
        if (size <= 2f) return;

        int pxSize = Math.Max(8, (int)Math.Ceiling(size));
        using var iconBmp = new Bitmap(pxSize, pxSize, PixelFormat.Format32bppPArgb);
        using (var ig = Graphics.FromImage(iconBmp))
        {
            ig.Clear(Color.Transparent);
            ig.SmoothingMode = SmoothingMode.AntiAlias;

            float squareSize = size * 0.54f;
            float offset = size * 0.17f;
            float cornerRadius = squareSize * 0.22f;
            float strokeWidth = Math.Max(1.4f, size * 0.115f * strokeScale);
            float gapWidth = strokeWidth + Math.Max(1.8f, size * 0.10f);

            float cx = pxSize / 2f;
            float cy = pxSize / 2f;

            var backRect = new RectangleF(
                cx + offset - squareSize / 2f,
                cy - offset - squareSize / 2f,
                squareSize,
                squareSize);

            var frontRect = new RectangleF(
                cx - offset - squareSize / 2f,
                cy + offset - squareSize / 2f,
                squareSize,
                squareSize);

            using var backPath = CreateRoundedRectPath(backRect, cornerRadius);
            using var frontPath = CreateRoundedRectPath(frontRect, cornerRadius);
            using var mainPen = new Pen(strokeColor, strokeWidth) { LineJoin = LineJoin.Round };
            using var gapPen = new Pen(Color.Transparent, gapWidth) { LineJoin = LineJoin.Round };

            ig.CompositingMode = CompositingMode.SourceOver;
            ig.DrawPath(mainPen, backPath);

            ig.CompositingMode = CompositingMode.SourceCopy;
            ig.DrawPath(gapPen, frontPath);

            ig.CompositingMode = CompositingMode.SourceOver;
            ig.DrawPath(mainPen, frontPath);
        }

        var prevCompositing = g.CompositingMode;
        g.CompositingMode = CompositingMode.SourceOver;
        g.DrawImage(iconBmp, bounds);
        g.CompositingMode = prevCompositing;
    }

    public static Icon CreateMonochromeTrayIcon(int size = 32)
    {
        using var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            float pad = size * 0.08f;
            var rect = new RectangleF(pad, pad, size - pad * 2f, size - pad * 2f);
            DrawInterlockingSquares(
                g,
                rect,
                Color.FromArgb(245, 255, 255, 255));
        }

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            NativeMethods.DestroyIcon(hIcon);
        }
    }

    public static void SaveMultiSizeIco(string path)
    {
        int[] sizes = [16, 24, 32, 48, 64];
        var pngFrames = new List<byte[]>(sizes.Length);

        foreach (int size in sizes)
        {
            using var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                float pad = size * 0.08f;
                var rect = new RectangleF(pad, pad, size - pad * 2f, size - pad * 2f);
                DrawInterlockingSquares(
                    g,
                    rect,
                    Color.FromArgb(245, 255, 255, 255));
            }

            using var ms = new MemoryStream();
            bmp.Save(ms, ImageFormat.Png);
            pngFrames.Add(ms.ToArray());
        }

        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var bw = new BinaryWriter(fs);

        // ICONDIR header
        bw.Write((ushort)0);
        bw.Write((ushort)1);
        bw.Write((ushort)sizes.Length);

        int offset = 6 + sizes.Length * 16;
        for (int i = 0; i < sizes.Length; i++)
        {
            byte dim = (byte)(sizes[i] >= 256 ? 0 : sizes[i]);
            bw.Write(dim);
            bw.Write(dim);
            bw.Write((byte)0);
            bw.Write((byte)0);
            bw.Write((ushort)1);
            bw.Write((ushort)32);
            bw.Write(pngFrames[i].Length);
            bw.Write(offset);
            offset += pngFrames[i].Length;
        }

        foreach (byte[] frame in pngFrames)
        {
            bw.Write(frame);
        }
    }

    private static GraphicsPath CreateRoundedRectPath(RectangleF rect, float radius)
    {
        var path = new GraphicsPath();
        float d = Math.Min(radius * 2f, Math.Min(rect.Width, rect.Height));
        if (d <= 0.5f)
        {
            path.AddRectangle(rect);
            return path;
        }

        path.AddArc(rect.Left, rect.Top, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Top, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.Left, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
