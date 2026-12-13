using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace TrayMinimizer;

internal sealed class OverlayButtonForm : Form
{
    private bool _hovered;
    private bool _pressed;
    private bool _shown;
    private bool _isTopmost;
    private bool _isDarkBg = true;
    private float _scale = 1f;
    private Rectangle _currentBounds;
    private Size _renderedSize;
    private bool _renderedHover;
    private bool _renderedPressed;
    private bool _renderedDark = true;
    private float _renderedScale = 1f;

    public IntPtr TargetHwnd { get; }
    public string ProcessName { get; set; }
    public event Action<IntPtr>? MinimizeRequested;
    public event Action<IntPtr, string, Point>? ContextMenuRequested;

    public OverlayButtonForm(IntPtr targetHwnd, string processName)
    {
        TargetHwnd = targetHwnd;
        ProcessName = processName;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TabStop = false;
        SetStyle(ControlStyles.Selectable, false);
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.Style = NativeMethods.WS_POPUP;
            cp.ExStyle |= NativeMethods.WS_EX_LAYERED
                        | NativeMethods.WS_EX_TOOLWINDOW
                        | NativeMethods.WS_EX_NOACTIVATE;
            return cp;
        }
    }

    public bool IsCurrentlyShown => _shown;
    public bool IsTopmostBand => _isTopmost;

    public void Place(
        Rectangle bounds,
        IntPtr insertAfter,
        bool targetTopmost,
        bool isDarkBackground,
        float dpiScale,
        bool zOrderAlreadyCorrect)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0) return;

        if (!IsHandleCreated)
        {
            CreateHandle();
        }

        _isDarkBg = isDarkBackground;
        _scale = dpiScale;

        bool boundsChanged = _currentBounds != bounds;
        bool needRender = !_shown
            || _renderedSize != bounds.Size
            || _renderedHover != _hovered
            || _renderedPressed != _pressed
            || _renderedDark != _isDarkBg
            || Math.Abs(_renderedScale - _scale) > 0.01f;

        _currentBounds = bounds;

        // Always update the layered surface BEFORE showing so DWM never flashes an empty window.
        if (needRender)
        {
            RenderAt(bounds.Location, bounds.Size);
        }

        // Sync topmost band before fine Z-order placement.
        bool bandChanged = false;
        if (targetTopmost && !_isTopmost)
        {
            NativeMethods.SetWindowPos(
                Handle,
                NativeMethods.HWND_TOPMOST,
                bounds.X,
                bounds.Y,
                bounds.Width,
                bounds.Height,
                NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE);
            _isTopmost = true;
            bandChanged = true;
        }
        else if (!targetTopmost && _isTopmost)
        {
            NativeMethods.SetWindowPos(
                Handle,
                NativeMethods.HWND_NOTOPMOST,
                bounds.X,
                bounds.Y,
                bounds.Width,
                bounds.Height,
                NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE);
            _isTopmost = false;
            bandChanged = true;
        }

        if (!_shown || boundsChanged || !zOrderAlreadyCorrect || bandChanged)
        {
            uint flags = NativeMethods.SWP_NOACTIVATE;
            if (!_shown) flags |= NativeMethods.SWP_SHOWWINDOW;
            if (!boundsChanged && _shown) flags |= NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE;

            NativeMethods.SetWindowPos(
                Handle,
                insertAfter,
                bounds.X,
                bounds.Y,
                bounds.Width,
                bounds.Height,
                flags);
            _shown = true;
        }
    }

    public void HideOverlay()
    {
        if (!IsHandleCreated || !_shown) return;

        _hovered = false;
        _pressed = false;
        _shown = false;

        NativeMethods.SetWindowPos(
            Handle,
            IntPtr.Zero,
            0,
            0,
            0,
            0,
            NativeMethods.SWP_NOACTIVATE
            | NativeMethods.SWP_NOZORDER
            | NativeMethods.SWP_NOMOVE
            | NativeMethods.SWP_NOSIZE
            | NativeMethods.SWP_HIDEWINDOW);
    }

    private void RenderCurrent()
    {
        if (!IsHandleCreated || !_shown) return;
        RenderAt(_currentBounds.Location, _currentBounds.Size);
    }

    private void RenderAt(Point location, Size size)
    {
        if (size.Width <= 0 || size.Height <= 0) return;

        using var bmp = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;

            // Alpha = 1 makes the full button rect reliably hit-testable while visually invisible.
            Color hitBg = _isDarkBg
                ? Color.FromArgb(1, 0, 0, 0)
                : Color.FromArgb(1, 255, 255, 255);
            g.Clear(hitBg);

            if (_hovered || _pressed)
            {
                Color activeBg = _isDarkBg
                    ? (_pressed ? Color.FromArgb(58, 255, 255, 255) : Color.FromArgb(32, 255, 255, 255))
                    : (_pressed ? Color.FromArgb(44, 0, 0, 0) : Color.FromArgb(22, 0, 0, 0));

                var bgRect = new RectangleF(2f, 2f, size.Width - 4f, size.Height - 4f);
                using var bgPath = CreateRoundedRect(bgRect, 4f);
                using var bgBrush = new SolidBrush(activeBg);
                g.FillPath(bgBrush, bgPath);
            }

            // Match Windows 11 native caption glyph size (~11-12 logical px) and crisp thin stroke.
            float iconSize = Math.Clamp(11.5f * _scale, 10f, Math.Min(size.Width - 6f, Math.Min(size.Height - 6f, 20f)));
            var iconRect = new RectangleF(
                (size.Width - iconSize) / 2f,
                (size.Height - iconSize) / 2f,
                iconSize,
                iconSize);

            Color iconColor = _isDarkBg
                ? (_pressed
                    ? Color.FromArgb(190, 255, 255, 255)
                    : (_hovered ? Color.FromArgb(255, 255, 255, 255) : Color.FromArgb(215, 255, 255, 255)))
                : (_pressed
                    ? Color.FromArgb(180, 20, 20, 20)
                    : (_hovered ? Color.FromArgb(255, 16, 16, 16) : Color.FromArgb(210, 24, 24, 24)));

            IconRenderer.DrawInterlockingSquares(g, iconRect, iconColor, strokeScale: 0.86f);
        }

        PushLayeredBitmap(bmp, location, size);

        _renderedSize = size;
        _renderedHover = _hovered;
        _renderedPressed = _pressed;
        _renderedDark = _isDarkBg;
        _renderedScale = _scale;
    }

    private void PushLayeredBitmap(Bitmap bmp, Point location, Size size)
    {
        IntPtr screenDc = NativeMethods.GetDC(IntPtr.Zero);
        IntPtr memDc = NativeMethods.CreateCompatibleDC(screenDc);
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr oldBitmap = IntPtr.Zero;

        try
        {
            hBitmap = bmp.GetHbitmap(Color.FromArgb(0));
            oldBitmap = NativeMethods.SelectObject(memDc, hBitmap);

            var topPos = new NativeMethods.POINT { X = location.X, Y = location.Y };
            var winSize = new NativeMethods.SIZE { Width = size.Width, Height = size.Height };
            var srcPos = new NativeMethods.POINT { X = 0, Y = 0 };
            var blend = new NativeMethods.BLENDFUNCTION
            {
                BlendOp = NativeMethods.AC_SRC_OVER,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = NativeMethods.AC_SRC_ALPHA
            };

            NativeMethods.UpdateLayeredWindow(
                Handle,
                screenDc,
                ref topPos,
                ref winSize,
                memDc,
                ref srcPos,
                0,
                ref blend,
                NativeMethods.ULW_ALPHA);
        }
        finally
        {
            if (oldBitmap != IntPtr.Zero) NativeMethods.SelectObject(memDc, oldBitmap);
            if (hBitmap != IntPtr.Zero) NativeMethods.DeleteObject(hBitmap);
            if (memDc != IntPtr.Zero) NativeMethods.DeleteDC(memDc);
            if (screenDc != IntPtr.Zero) NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case NativeMethods.WM_MOUSEACTIVATE:
                m.Result = (IntPtr)NativeMethods.MA_NOACTIVATE;
                return;

            case NativeMethods.WM_NCHITTEST:
                m.Result = (IntPtr)NativeMethods.HTCLIENT;
                return;

            case NativeMethods.WM_MOUSEMOVE:
                if (!_hovered)
                {
                    _hovered = true;
                    var tme = new NativeMethods.TRACKMOUSEEVENT
                    {
                        cbSize = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.TRACKMOUSEEVENT>(),
                        dwFlags = NativeMethods.TME_LEAVE,
                        hwndTrack = Handle
                    };
                    NativeMethods.TrackMouseEvent(ref tme);
                    RenderCurrent();
                }
                return;

            case NativeMethods.WM_MOUSELEAVE:
                if (_hovered || _pressed)
                {
                    _hovered = false;
                    _pressed = false;
                    RenderCurrent();
                }
                return;

            case NativeMethods.WM_LBUTTONDOWN:
                _pressed = true;
                NativeMethods.SetCapture(Handle);
                RenderCurrent();
                return;

            case NativeMethods.WM_LBUTTONUP:
                if (_pressed)
                {
                    bool inside = _currentBounds.Contains(Cursor.Position);
                    _pressed = false;
                    NativeMethods.ReleaseCapture();
                    RenderCurrent();
                    if (inside)
                    {
                        MinimizeRequested?.Invoke(TargetHwnd);
                    }
                }
                return;

            case NativeMethods.WM_RBUTTONUP:
                ContextMenuRequested?.Invoke(TargetHwnd, ProcessName, Cursor.Position);
                return;

            case NativeMethods.WM_CAPTURECHANGED:
                if (_pressed)
                {
                    _pressed = false;
                    RenderCurrent();
                }
                return;
        }

        base.WndProc(ref m);
    }

    private static GraphicsPath CreateRoundedRect(RectangleF rect, float radius)
    {
        var path = new GraphicsPath();
        float d = radius * 2f;
        path.AddArc(rect.Left, rect.Top, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Top, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.Left, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
