using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;

namespace TrayMinimizer;

internal sealed class WindowTracker : IDisposable
{
    private static readonly HashSet<string> IgnoredClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "Progman",
        "WorkerW",
        "NotifyIconOverflowWindow",
        "TaskListThumbnailWnd",
        "Windows.UI.Core.CoreWindow",
        "MultitaskingViewFrame",
        "Xaml_WindowedPopupClass",
        "EdgeUiInputTopWndClass",
        "EdgeUiInputWndClass",
        "Windows.UI.Input.InputSite.WindowClass",
        "Shell_InputSwitchTopLevelWindow",
        "ForegroundStaging",
        "ApplicationManager_DesktopShellWindow",
        "Winit Thread Event Target",
        "IME",
        "MSCTFIME UI",
        "ComboLBox",
        "DropDown",
        "#32768",
        "tooltips_class32"
    };

    private static readonly HashSet<string> NonOccludingClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "EdgeUiInputTopWndClass",
        "EdgeUiInputWndClass",
        "Windows.UI.Input.InputSite.WindowClass",
        "Winit Thread Event Target",
        "ForegroundStaging",
        "ApplicationManager_DesktopShellWindow",
        "tooltips_class32"
    };

    private readonly Dictionary<IntPtr, OverlayButtonForm> _overlays = new();
    private readonly Dictionary<uint, string> _pidNameCache = new();
    private readonly TitlebarMetricsProbe _metricsProbe = new();
    private readonly List<IntPtr> _hooks = new();
    private readonly NativeMethods.WinEventDelegate _hookProc;
    private readonly System.Windows.Forms.Timer _refreshTimer;
    private readonly System.Windows.Forms.Timer _debounceTimer;
    private readonly UiaTitlebarScanner _uiaScanner;
    private readonly SettingsStore _settings;
    private readonly Func<IntPtr, bool> _isHiddenChecker;
    private readonly Action<IntPtr> _onMinimizeRequested;
    private readonly ContextMenuStrip _overlayContextMenu = new();
    private IntPtr _draggingHwnd = IntPtr.Zero;
    private bool _disposed;

    public WindowTracker(
        SettingsStore settings,
        Func<IntPtr, bool> isHiddenChecker,
        Action<IntPtr> onMinimizeRequested)
    {
        _settings = settings;
        _isHiddenChecker = isHiddenChecker;
        _onMinimizeRequested = onMinimizeRequested;
        _hookProc = OnWinEvent;

        SynchronizationContext uiContext = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _uiaScanner = new UiaTitlebarScanner(uiContext, RequestSync);

        _debounceTimer = new System.Windows.Forms.Timer { Interval = 16 };
        _debounceTimer.Tick += (_, _) =>
        {
            _debounceTimer.Stop();
            SyncOverlays();
        };

        _refreshTimer = new System.Windows.Forms.Timer { Interval = 250 };
        _refreshTimer.Tick += (_, _) => SyncOverlays();

        InstallHooks();
        _refreshTimer.Start();
        SyncOverlays();
    }

    public void RequestSync()
    {
        if (_disposed) return;
        if (!_debounceTimer.Enabled)
        {
            _debounceTimer.Start();
        }
    }

    public void ForceFullRefresh()
    {
        if (_disposed) return;
        _metricsProbe.Clear();
        SyncOverlays();
    }

    public string RunDiagnostics()
    {
        SyncOverlays();
        var sb = new StringBuilder();
        int currentPid = Environment.ProcessId;
        var overlayHandles = new HashSet<IntPtr>(_overlays.Values.Where(v => v.IsHandleCreated).Select(v => v.Handle));
        var occluders = new List<Rectangle>();

        NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (overlayHandles.Contains(hwnd)) return true;
            if (!NativeMethods.IsWindowVisible(hwnd) || NativeMethods.IsIconic(hwnd)) return true;
            if (IsCloaked(hwnd)) return true;
            NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == currentPid) return true;
            string cls = GetClassNameSafe(hwnd);
            long st = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_STYLE);
            long ex = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE);
            if ((st & NativeMethods.WS_CHILD) != 0) return true;
            Rectangle ext = GetExtendedBounds(hwnd, out NativeMethods.RECT wr);
            if (ext.Width <= 4 || ext.Height <= 4) return true;
            string proc = GetProcessNameCached(pid);
            bool ignored = IgnoredClasses.Contains(cls);
            Rectangle btn = Rectangle.Empty;
            bool isDark = true;
            float scale = 1f;
            bool ok = !ignored && TryGetTargetButtonRect(hwnd, proc, st, ex, wr, ext, occluders, out btn, out isDark, out scale);
            bool occ = ok && IsOccluded(btn, occluders);
            uint dpi = NativeMethods.GetDpiForWindow(hwnd);
            sb.AppendLine($"proc={proc} cls={cls} dpi={dpi} ext=({ext.Left},{ext.Top}..{ext.Right},{ext.Bottom}) ok={ok} occ={occ} dark={isDark} btn=({btn.Left},{btn.Top} {btn.Width}x{btn.Height} midY={btn.Top + btn.Height / 2.0:F1})");
            if (IsOpaqueOccluder(cls, ex, ext)) occluders.Add(ext);
            return true;
        }, IntPtr.Zero);

        return sb.ToString();
    }

    private void InstallHooks()
    {
        uint flags = NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS;
        AddHook(NativeMethods.EVENT_SYSTEM_FOREGROUND, NativeMethods.EVENT_SYSTEM_FOREGROUND, flags);
        AddHook(NativeMethods.EVENT_SYSTEM_MOVESIZESTART, NativeMethods.EVENT_SYSTEM_MOVESIZEEND, flags);
        AddHook(NativeMethods.EVENT_SYSTEM_MINIMIZESTART, NativeMethods.EVENT_SYSTEM_MINIMIZEEND, flags);
        AddHook(NativeMethods.EVENT_OBJECT_DESTROY, NativeMethods.EVENT_OBJECT_REORDER, flags);
        AddHook(NativeMethods.EVENT_OBJECT_LOCATIONCHANGE, NativeMethods.EVENT_OBJECT_LOCATIONCHANGE, flags);
    }

    private void AddHook(uint minEvent, uint maxEvent, uint flags)
    {
        IntPtr hook = NativeMethods.SetWinEventHook(minEvent, maxEvent, IntPtr.Zero, _hookProc, 0, 0, flags);
        if (hook != IntPtr.Zero)
        {
            _hooks.Add(hook);
        }
    }

    private void OnWinEvent(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (_disposed) return;
        if (idObject != 0 || idChild != 0) return;

        if (eventType == NativeMethods.EVENT_SYSTEM_MOVESIZESTART)
        {
            _draggingHwnd = hwnd;
            RequestSync();
            return;
        }

        if (eventType == NativeMethods.EVENT_SYSTEM_MOVESIZEEND)
        {
            _draggingHwnd = IntPtr.Zero;
            _metricsProbe.Invalidate(hwnd);
            RequestSync();
            return;
        }

        if (eventType == NativeMethods.EVENT_SYSTEM_FOREGROUND)
        {
            if (hwnd != IntPtr.Zero) _metricsProbe.Invalidate(hwnd);
            // Immediate sync on foreground switch eliminates z-order lag when clicking windows.
            SyncOverlays();
            return;
        }

        if (eventType == NativeMethods.EVENT_OBJECT_LOCATIONCHANGE)
        {
            if (hwnd == IntPtr.Zero) return;
            // Fast-path during live window dragging so the button sticks smoothly to the titlebar.
            if (hwnd == _draggingHwnd && _overlays.ContainsKey(hwnd))
            {
                SyncOverlays();
                return;
            }
            // Ignore noisy child-window location changes.
            if (!_overlays.ContainsKey(hwnd) && NativeMethods.GetAncestor(hwnd, NativeMethods.GA_ROOT) != hwnd)
            {
                return;
            }
        }

        RequestSync();
    }

    public void SyncOverlays()
    {
        if (_disposed) return;

        var overlayHandles = new HashSet<IntPtr>(_overlays.Count);
        foreach (OverlayButtonForm form in _overlays.Values)
        {
            if (form.IsHandleCreated)
            {
                overlayHandles.Add(form.Handle);
            }
        }

        var occluders = new List<Rectangle>(16);
        var visibleTargets = new HashSet<IntPtr>();
        int currentPid = Environment.ProcessId;

        NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (overlayHandles.Contains(hwnd)) return true;
            if (!NativeMethods.IsWindowVisible(hwnd) || NativeMethods.IsIconic(hwnd)) return true;
            if (IsCloaked(hwnd)) return true;

            NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == currentPid) return true;

            string className = GetClassNameSafe(hwnd);
            if (string.IsNullOrEmpty(className)) return true;

            long style = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_STYLE);
            long exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE);
            if ((style & NativeMethods.WS_CHILD) != 0) return true;

            // Skip click-through and fully transparent (alpha == 0) layered helper windows.
            if ((exStyle & NativeMethods.WS_EX_LAYERED) != 0)
            {
                if ((exStyle & NativeMethods.WS_EX_TRANSPARENT) != 0) return true;
                if (NativeMethods.GetLayeredWindowAttributes(hwnd, out uint _, out byte alpha, out uint lwaFlags)
                    && (lwaFlags & NativeMethods.LWA_ALPHA) != 0
                    && alpha < 20)
                {
                    return true;
                }
            }

            Rectangle extRect = GetExtendedBounds(hwnd, out NativeMethods.RECT wr);
            if (extRect.Width <= 4 || extRect.Height <= 4) return true;

            bool isIgnoredClass = IgnoredClasses.Contains(className);
            string procName = isIgnoredClass ? string.Empty : GetProcessNameCached(pid);

            if (!isIgnoredClass
                && !_isHiddenChecker(hwnd)
                && !_settings.IsIgnored(procName)
                && TryGetTargetButtonRect(hwnd, procName, style, exStyle, wr, extRect, occluders, out Rectangle btnRect, out bool isDark, out float dpiScale))
            {
                if (!IsOccluded(btnRect, occluders))
                {
                    visibleTargets.Add(hwnd);
                    bool targetTopmost = (exStyle & NativeMethods.WS_EX_TOPMOST) != 0;
                    OverlayButtonForm overlay = GetOrCreateOverlay(hwnd, procName);
                    overlay.ProcessName = procName;

                    bool zOk = IsOverlayDirectlyAbove(hwnd, overlay, targetTopmost, overlayHandles);
                    IntPtr insertAfter = zOk ? IntPtr.Zero : FindInsertAfter(hwnd, targetTopmost, overlayHandles);

                    overlay.Place(btnRect, insertAfter, targetTopmost, isDark, dpiScale, zOk);
                }
            }

            if (IsOpaqueOccluder(className, exStyle, extRect))
            {
                occluders.Add(extRect);
            }

            return true;
        }, IntPtr.Zero);

        var toRemove = new List<IntPtr>();
        foreach (var kvp in _overlays)
        {
            if (!visibleTargets.Contains(kvp.Key))
            {
                if (!NativeMethods.IsWindow(kvp.Key) || _isHiddenChecker(kvp.Key))
                {
                    toRemove.Add(kvp.Key);
                }
                else
                {
                    kvp.Value.HideOverlay();
                }
            }
        }

        foreach (IntPtr deadHwnd in toRemove)
        {
            _uiaScanner.RemoveWindow(deadHwnd);
            _metricsProbe.Invalidate(deadHwnd);
            if (_overlays.TryGetValue(deadHwnd, out OverlayButtonForm? form))
            {
                _overlays.Remove(deadHwnd);
                form.Dispose();
            }
        }
    }

    private OverlayButtonForm GetOrCreateOverlay(IntPtr targetHwnd, string processName)
    {
        if (!_overlays.TryGetValue(targetHwnd, out OverlayButtonForm? overlay))
        {
            overlay = new OverlayButtonForm(targetHwnd, processName);
            overlay.MinimizeRequested += _onMinimizeRequested;
            overlay.ContextMenuRequested += ShowOverlayContextMenu;
            _overlays[targetHwnd] = overlay;
        }
        return overlay;
    }

    private void ShowOverlayContextMenu(IntPtr targetHwnd, string processName, Point screenPos)
    {
        _overlayContextMenu.Items.Clear();

        var minItem = new ToolStripMenuItem("Свернуть окно в трей");
        minItem.Click += (_, _) => _onMinimizeRequested(targetHwnd);
        _overlayContextMenu.Items.Add(minItem);

        if (!string.IsNullOrWhiteSpace(processName))
        {
            _overlayContextMenu.Items.Add(new ToolStripSeparator());

            var shiftLeft = new ToolStripMenuItem($"Сдвинуть кнопку левее ({processName})");
            shiftLeft.Click += (_, _) => { _settings.AdjustOffsetX(processName, -16); SyncOverlays(); };
            _overlayContextMenu.Items.Add(shiftLeft);

            var shiftRight = new ToolStripMenuItem($"Сдвинуть кнопку правее ({processName})");
            shiftRight.Click += (_, _) => { _settings.AdjustOffsetX(processName, 16); SyncOverlays(); };
            _overlayContextMenu.Items.Add(shiftRight);

            if (_settings.GetOffsetX(processName) != 0)
            {
                var resetPos = new ToolStripMenuItem($"Сбросить сдвиг ({processName})");
                resetPos.Click += (_, _) => { _settings.ResetOffsetX(processName); SyncOverlays(); };
                _overlayContextMenu.Items.Add(resetPos);
            }

            _overlayContextMenu.Items.Add(new ToolStripSeparator());

            var hideForApp = new ToolStripMenuItem($"Не показывать кнопку для {processName}");
            hideForApp.Click += (_, _) => { _settings.SetIgnored(processName, true); SyncOverlays(); };
            _overlayContextMenu.Items.Add(hideForApp);
        }

        _overlayContextMenu.Show(screenPos);
    }

    private static bool IsOverlayDirectlyAbove(
        IntPtr targetHwnd,
        OverlayButtonForm overlay,
        bool targetTopmost,
        HashSet<IntPtr> overlayHandles)
    {
        if (!overlay.IsHandleCreated || !overlay.IsCurrentlyShown) return false;
        if (overlay.IsTopmostBand != targetTopmost) return false;

        IntPtr prev = NativeMethods.GetWindow(targetHwnd, NativeMethods.GW_HWNDPREV);
        while (prev != IntPtr.Zero && prev != overlay.Handle && overlayHandles.Contains(prev))
        {
            prev = NativeMethods.GetWindow(prev, NativeMethods.GW_HWNDPREV);
        }

        return prev == overlay.Handle;
    }

    private static IntPtr FindInsertAfter(IntPtr targetHwnd, bool targetTopmost, HashSet<IntPtr> overlayHandles)
    {
        IntPtr prev = NativeMethods.GetWindow(targetHwnd, NativeMethods.GW_HWNDPREV);
        while (prev != IntPtr.Zero && overlayHandles.Contains(prev))
        {
            prev = NativeMethods.GetWindow(prev, NativeMethods.GW_HWNDPREV);
        }

        if (prev == IntPtr.Zero)
        {
            return targetTopmost ? NativeMethods.HWND_TOPMOST : NativeMethods.HWND_TOP;
        }

        long prevEx = NativeMethods.GetWindowLongPtr(prev, NativeMethods.GWL_EXSTYLE);
        bool prevTopmost = (prevEx & NativeMethods.WS_EX_TOPMOST) != 0;

        if (!targetTopmost && prevTopmost)
        {
            return NativeMethods.HWND_TOP;
        }

        if (targetTopmost && !prevTopmost)
        {
            return NativeMethods.HWND_TOPMOST;
        }

        return prev;
    }

    private bool TryGetTargetButtonRect(
        IntPtr hwnd,
        string procName,
        long style,
        long exStyle,
        NativeMethods.RECT wr,
        Rectangle extRect,
        List<Rectangle> occluders,
        out Rectangle btnRect,
        out bool isDark,
        out float scale)
    {
        btnRect = Rectangle.Empty;
        isDark = true;
        scale = 1f;

        if ((exStyle & NativeMethods.WS_EX_TOOLWINDOW) != 0) return false;
        if ((exStyle & NativeMethods.WS_EX_NOACTIVATE) != 0) return false;

        // Treat windows whose owner is invisible (hidden dummy/message owner used by Qt/Electron/WPF) as unowned.
        IntPtr owner = NativeMethods.GetWindow(hwnd, NativeMethods.GW_OWNER);
        bool hasVisibleOwner = owner != IntPtr.Zero && NativeMethods.IsWindowVisible(owner);
        bool hasMinBox = (style & NativeMethods.WS_MINIMIZEBOX) != 0;
        bool hasAppWindow = (exStyle & NativeMethods.WS_EX_APPWINDOW) != 0;
        if (hasVisibleOwner && !hasMinBox && !hasAppWindow) return false;

        uint dpi = NativeMethods.GetDpiForWindow(hwnd);
        scale = dpi > 0 ? dpi / 96f : 1f;

        if (extRect.Width < (int)Math.Round(180 * scale) || extRect.Height < (int)Math.Round(90 * scale))
        {
            return false;
        }

        bool zoomed = NativeMethods.IsZoomed(hwnd);

        // Skip true borderless fullscreen games/videos (never skip normally maximized windows).
        if (!zoomed && IsBorderlessFullscreen(hwnd, style, extRect))
        {
            return false;
        }

        int hrCap = NativeMethods.DwmGetWindowAttribute(
            hwnd,
            NativeMethods.DWMWA_CAPTION_BUTTON_BOUNDS,
            out NativeMethods.RECT cap,
            Marshal.SizeOf<NativeMethods.RECT>());

        bool hasValidDwmCap = false;
        int dwmCapLeft = 0;
        int dwmCapTop = 0;
        int dwmCapH = 0;
        if (hrCap == 0 && cap.Width >= (int)Math.Round(28 * scale) && cap.Width <= (int)Math.Round(235 * scale)
            && cap.Height >= (int)Math.Round(16 * scale))
        {
            int capRightScreen = wr.Left + cap.Right;
            int capLeftScreen = wr.Left + cap.Left;
            int capTopScreen = Math.Max(wr.Top + cap.Top, extRect.Top);
            int capBottomScreen = wr.Top + cap.Bottom;
            if (Math.Abs(capRightScreen - extRect.Right) <= (int)Math.Round(24 * scale)
                && capTopScreen <= extRect.Top + (int)Math.Round(20 * scale)
                && capLeftScreen > extRect.Left + (int)Math.Round(60 * scale))
            {
                hasValidDwmCap = true;
                dwmCapLeft = capLeftScreen;
                dwmCapTop = capTopScreen;
                dwmCapH = Math.Clamp(capBottomScreen - capTopScreen, (int)Math.Round(24 * scale), (int)Math.Round(48 * scale));
            }
        }

        bool hasCaption = (style & NativeMethods.WS_CAPTION) == NativeMethods.WS_CAPTION;
        bool hasTitle = NativeMethods.GetWindowTextLength(hwnd) > 0;
        bool looksLikeAppWindow = hasMinBox
            || hasCaption
            || hasValidDwmCap
            || hasAppWindow
            || (!hasVisibleOwner && hasTitle && extRect.Width >= (int)Math.Round(240 * scale) && extRect.Height >= (int)Math.Round(140 * scale));

        if (!looksLikeAppWindow)
        {
            return false;
        }

        // Check whether the top-right titlebar strip is unobstructed so BitBlt visual probe sees the real titlebar.
        int probeW = Math.Min(extRect.Width, (int)Math.Round(190 * scale));
        int probeH = Math.Min(extRect.Height, (int)Math.Round(56 * scale));
        var probeRect = new Rectangle(extRect.Right - probeW, extRect.Top, probeW, probeH);
        bool topRightUnobstructed = !occluders.Any(o => o.IntersectsWith(probeRect));

        bool hasProbe = _metricsProbe.TryGetMetrics(
            hwnd,
            procName,
            extRect,
            scale,
            zoomed,
            topRightUnobstructed,
            out TitlebarMetricsProbe.TitlebarMetrics metrics);

        if (hasProbe)
        {
            isDark = metrics.IsDark;
        }
        else
        {
            isDark = QueryDwmDarkModeFallback(hwnd);
        }

        // 1. Determine base caption bounds (preferring visual BitBlt measurement of real _ □ × glyphs
        //    so WinUI3/Windows Terminal/Electron taller titlebars align vertically to the exact pixel).
        int btnW = (int)Math.Round(46 * scale);
        int capLeft;
        int capTop;
        int btnH;

        if (hasProbe && metrics.HasVisualCaption)
        {
            btnW = metrics.ButtonPitch;
            capLeft = extRect.Right - metrics.MinLeftFromRight;
            btnH = metrics.TitlebarHeight;
            int targetMidY = extRect.Top + metrics.CenterYOffset;
            capTop = Math.Max(extRect.Top, targetMidY - btnH / 2);
            // Adjust height symmetrically around targetMidY when clamped to extRect.Top so icon stays dead-center!
            if (capTop == extRect.Top)
            {
                btnH = Math.Clamp((targetMidY - extRect.Top) * 2, (int)Math.Round(26 * scale), (int)Math.Round(56 * scale));
            }
        }
        else if (hasValidDwmCap)
        {
            capLeft = dwmCapLeft;
            capTop = dwmCapTop;
            btnH = dwmCapH;
        }
        else
        {
            int btnCount = (style & NativeMethods.WS_MAXIMIZEBOX) != 0
                ? 3
                : (hasMinBox ? 2 : 3);
            capLeft = extRect.Right - (int)Math.Round(btnCount * 46 * scale);
            capTop = extRect.Top + (zoomed ? 0 : (int)Math.Round(1 * scale));
            btnH = (int)Math.Round((zoomed ? 32 : 36) * scale);
        }

        // 2. Always consult UIA cluster scanner so we step left past any adjacent right-side titlebar buttons
        //    (e.g. Firefox alltabs-button, Edge profile/sidebar, VS Code layout buttons) without ever overlapping!
        if (_uiaScanner.TryGetCluster(
                hwnd,
                extRect,
                capLeft,
                capTop,
                capTop + btnH,
                scale,
                zoomed,
                out int uiaLeft,
                out int uiaTop,
                out int uiaH,
                out bool uiaFoundSys))
        {
            if (uiaLeft < capLeft)
            {
                capLeft = uiaLeft;
            }
            else if (uiaFoundSys && !(hasProbe && metrics.HasVisualCaption))
            {
                capLeft = uiaLeft;
            }

            // If BitBlt didn't lock onto uniform-bg caption glyphs (e.g. Firefox themed/gradient titlebar),
            // UIA gives the exact real vertical band of _ □ × and adjacent buttons!
            if (!(hasProbe && metrics.HasVisualCaption) && uiaFoundSys)
            {
                capTop = Math.Max(extRect.Top, uiaTop);
                btnH = Math.Clamp(uiaH, (int)Math.Round(26 * scale), (int)Math.Round(58 * scale));
            }
        }

        int userOffsetPx = (int)Math.Round(_settings.GetOffsetX(procName) * scale);
        int minX = extRect.Left + (int)Math.Round(36 * scale);
        int maxX = extRect.Right - btnW - (int)Math.Round(4 * scale);
        int btnX = Math.Clamp(capLeft - btnW + userOffsetPx, minX, Math.Max(minX, maxX));

        btnRect = new Rectangle(btnX, capTop, btnW, btnH);
        return true;
    }

    private static bool QueryDwmDarkModeFallback(IntPtr hwnd)
    {
        int darkAttr = 0;
        int hr = NativeMethods.DwmGetWindowAttribute(hwnd, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, out darkAttr, sizeof(int));
        if (hr != 0)
        {
            hr = NativeMethods.DwmGetWindowAttribute(hwnd, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1, out darkAttr, sizeof(int));
        }
        return hr != 0 || darkAttr != 0;
    }

    private static bool IsOpaqueOccluder(string className, long exStyle, Rectangle extRect)
    {
        if (NonOccludingClasses.Contains(className)) return false;
        if (extRect.Width < 40 || extRect.Height < 40) return false;
        if ((exStyle & NativeMethods.WS_EX_NOACTIVATE) != 0 && !className.Contains("Popup", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return true;
    }

    private static bool IsOccluded(Rectangle btnRect, List<Rectangle> occluders)
    {
        if (occluders.Count == 0) return false;

        Point center = new(btnRect.Left + btnRect.Width / 2, btnRect.Top + btnRect.Height / 2);
        int btnArea = Math.Max(1, btnRect.Width * btnRect.Height);

        foreach (Rectangle occ in occluders)
        {
            if (occ.Contains(center)) return true;

            Rectangle inter = Rectangle.Intersect(occ, btnRect);
            if (!inter.IsEmpty && (inter.Width * inter.Height) >= btnArea * 0.35)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsBorderlessFullscreen(IntPtr hwnd, long style, Rectangle extRect)
    {
        if ((style & NativeMethods.WS_CAPTION) == NativeMethods.WS_CAPTION) return false;
        IntPtr hMon = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
        if (hMon == IntPtr.Zero) return false;

        var mi = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (!NativeMethods.GetMonitorInfo(hMon, ref mi)) return false;

        return extRect.Left <= mi.rcMonitor.Left
            && extRect.Top <= mi.rcMonitor.Top
            && extRect.Right >= mi.rcMonitor.Right
            && extRect.Bottom >= mi.rcMonitor.Bottom;
    }

    private static Rectangle GetExtendedBounds(IntPtr hwnd, out NativeMethods.RECT wr)
    {
        NativeMethods.GetWindowRect(hwnd, out wr);
        int hr = NativeMethods.DwmGetWindowAttribute(
            hwnd,
            NativeMethods.DWMWA_EXTENDED_FRAME_BOUNDS,
            out NativeMethods.RECT ext,
            Marshal.SizeOf<NativeMethods.RECT>());

        if (hr == 0 && ext.Width > 0 && ext.Height > 0)
        {
            return ext.ToRectangle();
        }
        return wr.ToRectangle();
    }

    private static bool IsCloaked(IntPtr hwnd)
    {
        int hr = NativeMethods.DwmGetWindowAttribute(hwnd, NativeMethods.DWMWA_CLOAKED, out int cloaked, sizeof(int));
        return hr == 0 && cloaked != 0;
    }

    private static string GetClassNameSafe(IntPtr hwnd)
    {
        var sb = new StringBuilder(128);
        int len = NativeMethods.GetClassName(hwnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString() : string.Empty;
    }

    private string GetProcessNameCached(uint pid)
    {
        if (pid == 0) return string.Empty;
        if (_pidNameCache.TryGetValue(pid, out string? cached)) return cached;

        string name = string.Empty;
        try
        {
            using Process proc = Process.GetProcessById((int)pid);
            name = proc.ProcessName;
        }
        catch
        {
            name = string.Empty;
        }

        if (_pidNameCache.Count > 512) _pidNameCache.Clear();
        _pidNameCache[pid] = name;
        return name;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _debounceTimer.Stop();
        _debounceTimer.Dispose();
        _refreshTimer.Stop();
        _refreshTimer.Dispose();
        _uiaScanner.Dispose();
        _overlayContextMenu.Dispose();

        foreach (IntPtr hook in _hooks)
        {
            NativeMethods.UnhookWinEvent(hook);
        }
        _hooks.Clear();

        foreach (OverlayButtonForm form in _overlays.Values)
        {
            form.Dispose();
        }
        _overlays.Clear();
    }
}
