using System.Collections.Concurrent;
using System.Drawing;
using System.Runtime.InteropServices;

namespace TrayMinimizer;

/// <summary>
/// Fast, bounded UI Automation titlebar button scanner.
/// Finds real top-right caption buttons (ignoring Windows' fake 28x20 synthetic TitleBar proxy)
/// AND walks left across immediately adjacent right-side titlebar action buttons (such as
/// Firefox's alltabs-button, Chrome/Edge profile icons, VS Code layout icons) so our button
/// never overlaps existing titlebar icons. Never suppresses the button.
/// </summary>
internal sealed class UiaTitlebarScanner : IDisposable
{
    private const int TreeScopeDescendants = 4;
    private const int AutomationElementModeNone = 0;

    private const int UIA_BoundingRectanglePropertyId = 30001;
    private const int UIA_ControlTypePropertyId = 30003;
    private const int UIA_NamePropertyId = 30005;
    private const int UIA_AutomationIdPropertyId = 30011;
    private const int UIA_IsOffscreenPropertyId = 30022;

    private const int UIA_ButtonControlTypeId = 50000;
    private const int UIA_MenuItemControlTypeId = 50011;
    private const int UIA_SplitButtonControlTypeId = 50031;

    private static readonly TimeSpan FoundTtl = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan RetryTtl = TimeSpan.FromSeconds(3);

    public readonly record struct CachedCluster(
        bool Found,
        bool FoundSystemCaptions,
        int OffsetFromRight,
        int OffsetFromTop,
        int Height,
        int WindowWidth,
        bool IsZoomed,
        DateTime TimestampUtc,
        TimeSpan Ttl);

    private readonly record struct ScanRequest(
        IntPtr Hwnd,
        Rectangle ExtRect,
        int BaseCapLeft,
        int BaseCapTop,
        int BaseCapBottom,
        float Scale,
        bool IsZoomed);

    private readonly ConcurrentDictionary<IntPtr, CachedCluster> _cache = new();
    private readonly ConcurrentDictionary<IntPtr, ScanRequest> _pending = new();
    private readonly AutoResetEvent _signal = new(false);
    private readonly SynchronizationContext _uiContext;
    private readonly Action _onUpdated;
    private readonly Thread _worker;
    private volatile bool _disposed;

    public UiaTitlebarScanner(SynchronizationContext uiContext, Action onUpdated)
    {
        _uiContext = uiContext;
        _onUpdated = onUpdated;
        _worker = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "TrayMinimizer.UiaScanner"
        };
        _worker.SetApartmentState(ApartmentState.MTA);
        _worker.Start();
    }

    public bool TryGetCluster(
        IntPtr hwnd,
        Rectangle extRect,
        int baseCapLeft,
        int baseCapTop,
        int baseCapBottom,
        float scale,
        bool isZoomed,
        out int clusterLeft,
        out int clusterTop,
        out int clusterHeight,
        out bool foundSystemCaptions)
    {
        clusterLeft = baseCapLeft;
        clusterTop = baseCapTop;
        clusterHeight = Math.Max(1, baseCapBottom - baseCapTop);
        foundSystemCaptions = false;

        if (_disposed) return false;

        bool hasCached = _cache.TryGetValue(hwnd, out CachedCluster cached);
        bool sizeChanged = hasCached && (cached.WindowWidth != extRect.Width || cached.IsZoomed != isZoomed);
        bool expired = !hasCached || sizeChanged || (DateTime.UtcNow - cached.TimestampUtc) > cached.Ttl;

        if (expired && !_pending.ContainsKey(hwnd))
        {
            _pending[hwnd] = new ScanRequest(hwnd, extRect, baseCapLeft, baseCapTop, baseCapBottom, scale, isZoomed);
            _signal.Set();
        }

        if (hasCached && !sizeChanged && cached.Found)
        {
            clusterLeft = extRect.Right - cached.OffsetFromRight;
            clusterTop = extRect.Top + cached.OffsetFromTop;
            clusterHeight = cached.Height;
            foundSystemCaptions = cached.FoundSystemCaptions;
            return true;
        }

        return false;
    }

    public void RemoveWindow(IntPtr hwnd)
    {
        _cache.TryRemove(hwnd, out _);
        _pending.TryRemove(hwnd, out _);
    }

    private void WorkerLoop()
    {
        IUIAutomation? uia;
        IUIAutomationCondition? cond;
        IUIAutomationCacheRequest? cacheReq;

        try
        {
            uia = (IUIAutomation)new CUIAutomation();
            cond = uia.CreateOrConditionFromArray(
            [
                uia.CreatePropertyCondition(UIA_ControlTypePropertyId, UIA_ButtonControlTypeId),
                uia.CreatePropertyCondition(UIA_ControlTypePropertyId, UIA_MenuItemControlTypeId),
                uia.CreatePropertyCondition(UIA_ControlTypePropertyId, UIA_SplitButtonControlTypeId)
            ]);
            cacheReq = uia.CreateCacheRequest();
            cacheReq.AddProperty(UIA_BoundingRectanglePropertyId);
            cacheReq.AddProperty(UIA_IsOffscreenPropertyId);
            cacheReq.AddProperty(UIA_NamePropertyId);
            cacheReq.AddProperty(UIA_AutomationIdPropertyId);
            cacheReq.AutomationElementMode = AutomationElementModeNone;
        }
        catch
        {
            return;
        }

        while (!_disposed)
        {
            _signal.WaitOne(350);
            if (_disposed) break;

            foreach (IntPtr hwnd in _pending.Keys.ToArray())
            {
                if (_disposed) break;
                if (!_pending.TryRemove(hwnd, out ScanRequest req)) continue;
                if (!NativeMethods.IsWindow(hwnd) || NativeMethods.IsHungAppWindow(hwnd)) continue;

                try
                {
                    CachedCluster next = ScanWindow(uia, cond, cacheReq, req);
                    bool changed = !_cache.TryGetValue(hwnd, out CachedCluster prev)
                        || prev.Found != next.Found
                        || prev.OffsetFromRight != next.OffsetFromRight
                        || prev.OffsetFromTop != next.OffsetFromTop
                        || prev.Height != next.Height;

                    _cache[hwnd] = next;
                    if (changed && next.Found && !_disposed)
                    {
                        _uiContext.Post(_ => _onUpdated(), null);
                    }
                }
                catch
                {
                    _cache[hwnd] = new CachedCluster(false, false, 0, 0, 0, req.ExtRect.Width, req.IsZoomed, DateTime.UtcNow, RetryTtl);
                }
            }
        }
    }

    private static CachedCluster ScanWindow(
        IUIAutomation uia,
        IUIAutomationCondition cond,
        IUIAutomationCacheRequest cacheReq,
        ScanRequest req)
    {
        IUIAutomationElement? root = uia.ElementFromHandle(req.Hwnd);
        if (root == null)
        {
            return new CachedCluster(false, false, 0, 0, 0, req.ExtRect.Width, req.IsZoomed, DateTime.UtcNow, RetryTtl);
        }

        IUIAutomationElementArray? arr = root.FindAllBuildCache(TreeScopeDescendants, cond, cacheReq);
        if (arr == null || arr.Length == 0)
        {
            return new CachedCluster(false, false, 0, 0, 0, req.ExtRect.Width, req.IsZoomed, DateTime.UtcNow, RetryTtl);
        }

        float scale = req.Scale;
        int minBtnW = (int)Math.Round(20 * scale);
        int minBtnH = (int)Math.Round(22 * scale);
        int maxBtnW = (int)Math.Round(70 * scale);
        int maxBtnH = (int)Math.Round(56 * scale);
        int bandTop = req.ExtRect.Top - (int)Math.Round(4 * scale);
        int maxTopOffset = req.ExtRect.Top + (int)Math.Round(16 * scale);
        int bandBottom = req.ExtRect.Top + (int)Math.Round(60 * scale);
        // Never walk further than 360 logical px from right edge (protects against huge toolbars/tab strips).
        int maxTotalSpan = Math.Min((int)Math.Round(360 * scale), Math.Max((int)Math.Round(180 * scale), req.ExtRect.Width / 2));
        int rightZoneLeft = req.ExtRect.Right - maxTotalSpan;

        int count = Math.Min(arr.Length, 420);
        var candidates = new List<(Rectangle Rect, bool IsSystemCaption)>(12);

        for (int i = 0; i < count; i++)
        {
            IUIAutomationElement el = arr.GetElement(i);
            if (el.GetCachedPropertyValue(UIA_IsOffscreenPropertyId) is bool off && off) continue;
            if (el.GetCachedPropertyValue(UIA_BoundingRectanglePropertyId) is not double[] r || r.Length != 4) continue;
            if (double.IsNaN(r[0]) || double.IsNaN(r[1]) || double.IsNaN(r[2]) || double.IsNaN(r[3])) continue;

            int left = (int)Math.Round(r[0]);
            int top = (int)Math.Round(r[1]);
            int width = (int)Math.Round(r[2]);
            int height = (int)Math.Round(r[3]);
            int right = left + width;
            int bottom = top + height;

            if (width < minBtnW || width > maxBtnW || height < minBtnH || height > maxBtnH) continue;
            if (top < bandTop || top > maxTopOffset || bottom > bandBottom) continue;
            if (left < rightZoneLeft || right > req.ExtRect.Right + (int)Math.Round(8 * scale)) continue;

            string name = (el.GetCachedPropertyValue(UIA_NamePropertyId) as string) ?? string.Empty;
            string aid = (el.GetCachedPropertyValue(UIA_AutomationIdPropertyId) as string) ?? string.Empty;

            // Filter out Win32's fake 28x20 synthetic caption proxy buttons.
            bool isSys = IsCaptionControlLabel(name, aid)
                && width >= (int)Math.Round(28 * scale)
                && left >= req.ExtRect.Right - (int)Math.Round(220 * scale);

            candidates.Add((Rectangle.FromLTRB(left, top, right, bottom), isSys));
        }

        if (candidates.Count == 0)
        {
            return new CachedCluster(false, false, 0, 0, 0, req.ExtRect.Width, req.IsZoomed, DateTime.UtcNow, RetryTtl);
        }

        // Deduplicate same-X controls keeping tallest (handles Firefox hidden 20px vs real 45-55px caption buttons).
        var deduped = candidates
            .GroupBy(c => c.Rect.Left / 4)
            .Select(g => g.OrderByDescending(c => c.IsSystemCaption).ThenByDescending(c => c.Rect.Height).First())
            .ToList();

        var sysButtons = deduped.Where(c => c.IsSystemCaption).Select(c => c.Rect).ToList();

        int clusterLeft;
        int clusterTop;
        int clusterBottom;
        bool foundSys = false;

        if (sysButtons.Count >= 2)
        {
            clusterLeft = sysButtons.Min(b => b.Left);
            clusterTop = Math.Max(req.ExtRect.Top, sysButtons.Min(b => b.Top));
            clusterBottom = sysButtons.Max(b => b.Bottom);
            foundSys = true;
        }
        else
        {
            // Start from DWM/base caption anchor so we can still detect adjacent toolbar icons left of _!
            clusterLeft = req.BaseCapLeft;
            clusterTop = req.BaseCapTop;
            clusterBottom = req.BaseCapBottom;

            // Also check if a real rightmost button exists near the top-right edge.
            int rightEdgeThreshold = req.ExtRect.Right - (int)Math.Round(56 * scale);
            Rectangle? rightmost = deduped
                .Select(c => c.Rect)
                .Where(r => r.Right >= rightEdgeThreshold && r.Width >= (int)Math.Round(28 * scale))
                .OrderByDescending(r => r.Right)
                .FirstOrDefault();

            if (rightmost.HasValue && rightmost.Value.Width > 0)
            {
                clusterLeft = Math.Min(clusterLeft, rightmost.Value.Left);
                clusterTop = Math.Max(req.ExtRect.Top, rightmost.Value.Top);
                clusterBottom = rightmost.Value.Bottom;
                foundSys = true;
            }
        }

        // Now walk left over immediately adjacent right-side titlebar action buttons (e.g. Firefox alltabs-button,
        // VS Code layout icons, Edge sidebar/profile icons) so our overlay NEVER draws on top of them!
        int maxAdjacentGap = (int)Math.Round(14 * scale);
        int extraWalked = 0;
        var allRects = deduped.Select(c => c.Rect).OrderByDescending(r => r.Right).ToList();

        bool expanded;
        do
        {
            expanded = false;
            if (extraWalked >= 5) break;
            foreach (Rectangle c in allRects)
            {
                if (!SharesVerticalBand(c, clusterTop, clusterBottom)) continue;
                if (c.Left < clusterLeft && c.Right >= clusterLeft - maxAdjacentGap && c.Left >= rightZoneLeft)
                {
                    clusterLeft = c.Left;
                    expanded = true;
                    extraWalked++;
                    if (extraWalked >= 5) break;
                }
            }
        }
        while (expanded);

        bool shiftedLeft = clusterLeft < req.BaseCapLeft - (int)Math.Round(6 * scale);
        if (!foundSys && !shiftedLeft)
        {
            return new CachedCluster(false, false, 0, 0, 0, req.ExtRect.Width, req.IsZoomed, DateTime.UtcNow, RetryTtl);
        }

        int heightClamped = Math.Clamp(clusterBottom - clusterTop, (int)Math.Round(24 * scale), (int)Math.Round(58 * scale));
        return new CachedCluster(
            Found: true,
            FoundSystemCaptions: foundSys,
            OffsetFromRight: Math.Clamp(req.ExtRect.Right - clusterLeft, (int)Math.Round(36 * scale), maxTotalSpan),
            OffsetFromTop: Math.Max(0, clusterTop - req.ExtRect.Top),
            Height: heightClamped,
            WindowWidth: req.ExtRect.Width,
            IsZoomed: req.IsZoomed,
            TimestampUtc: DateTime.UtcNow,
            Ttl: FoundTtl);
    }

    private static bool IsCaptionControlLabel(string name, string automationId)
    {
        if (string.IsNullOrEmpty(name) && string.IsNullOrEmpty(automationId)) return false;

        // Segoe Fluent / MDL2 caption glyph names (Firefox, WinUI3, UWP).
        if (name.Length == 1 && name[0] is '\uE921' or '\uE922' or '\uE923' or '\uE8BB' or '\uE949')
        {
            return true;
        }

        string id = automationId.ToLowerInvariant();
        if (id is "minimize" or "maximize" or "restore" or "close"
            or "minimizebutton" or "maximizebutton" or "closebutton"
            or "minimize-restore" or "minbutton" or "maxbutton")
        {
            return true;
        }

        string n = name.ToLowerInvariant();
        return n.Contains("minimize") || n.Contains("maximize") || n.Contains("close")
            || n.Contains("свернуть") || n.Contains("развернуть") || n.Contains("восстановить") || n.Contains("закрыть");
    }

    private static bool SharesVerticalBand(Rectangle candidate, int bandTop, int bandBottom)
    {
        int overlapY = Math.Min(candidate.Bottom, bandBottom) - Math.Max(candidate.Top, bandTop);
        int minH = Math.Max(1, Math.Min(candidate.Height, bandBottom - bandTop));
        return overlapY >= Math.Max(8, (int)Math.Round(minH * 0.45f));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _signal.Set();
        _worker.Join(500);
        _signal.Dispose();
    }

    [ComImport, Guid("FF48DBA4-60EF-4201-AA87-54103EEF594E")]
    private class CUIAutomation { }

    [ComImport, Guid("30CBE57D-D9D0-452A-AB13-7AC5AC4825EE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomation
    {
        int CompareElements(IUIAutomationElement el1, IUIAutomationElement el2);
        int CompareRuntimeIds(int[] runtimeId1, int[] runtimeId2);
        IUIAutomationElement GetRootElement();
        IUIAutomationElement ElementFromHandle(IntPtr hwnd);
        IUIAutomationElement ElementFromPoint(NativeMethods.POINT pt);
        IUIAutomationElement GetFocusedElement();
        IUIAutomationElement GetRootElementBuildCache(IUIAutomationCacheRequest cacheRequest);
        IUIAutomationElement ElementFromHandleBuildCache(IntPtr hwnd, IUIAutomationCacheRequest cacheRequest);
        IUIAutomationElement ElementFromPointBuildCache(NativeMethods.POINT pt, IUIAutomationCacheRequest cacheRequest);
        IUIAutomationElement GetFocusedElementBuildCache(IUIAutomationCacheRequest cacheRequest);
        IUIAutomationTreeWalker GetRawViewWalker();
        IUIAutomationTreeWalker GetControlViewWalker();
        IUIAutomationTreeWalker GetContentViewWalker();
        IUIAutomationTreeWalker CreateTreeWalker(IUIAutomationCondition pCondition);
        IUIAutomationCondition GetRawViewCondition();
        IUIAutomationCondition GetControlViewCondition();
        IUIAutomationCondition GetContentViewCondition();
        IUIAutomationCacheRequest CreateCacheRequest();
        IUIAutomationCondition CreateTrueCondition();
        IUIAutomationCondition CreateFalseCondition();
        IUIAutomationCondition CreatePropertyCondition(int propertyId, object value);
        IUIAutomationCondition CreatePropertyConditionEx(int propertyId, object value, int flags);
        IUIAutomationCondition CreateAndCondition(IUIAutomationCondition condition1, IUIAutomationCondition condition2);
        IUIAutomationCondition CreateAndConditionFromArray(IUIAutomationCondition[] conditions);
        IUIAutomationCondition CreateAndConditionFromNativeArray(IntPtr conditions, int conditionCount);
        IUIAutomationCondition CreateOrCondition(IUIAutomationCondition condition1, IUIAutomationCondition condition2);
        IUIAutomationCondition CreateOrConditionFromArray(IUIAutomationCondition[] conditions);
    }

    [ComImport, Guid("D22108AA-8AC5-49A5-837B-37BBB3D7591E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationElement
    {
        void SetFocus();
        int[] GetRuntimeId();
        IUIAutomationElement FindFirst(int scope, IUIAutomationCondition condition);
        IUIAutomationElementArray FindAll(int scope, IUIAutomationCondition condition);
        IUIAutomationElement FindFirstBuildCache(int scope, IUIAutomationCondition condition, IUIAutomationCacheRequest cacheRequest);
        IUIAutomationElementArray FindAllBuildCache(int scope, IUIAutomationCondition condition, IUIAutomationCacheRequest cacheRequest);
        IUIAutomationElement BuildUpdatedCache(IUIAutomationCacheRequest cacheRequest);
        object GetCurrentPropertyValue(int propertyId);
        object GetCurrentPropertyValueEx(int propertyId, int ignoreDefaultValue);
        object GetCachedPropertyValue(int propertyId);
        object GetCachedPropertyValueEx(int propertyId, int ignoreDefaultValue);
    }

    [ComImport, Guid("14314595-B4BC-4055-95F2-58F2E42C9855"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationElementArray
    {
        int Length { get; }
        IUIAutomationElement GetElement(int index);
    }

    [ComImport, Guid("352FFBA8-0973-437C-A61F-F64CAFD81DF9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationCondition { }

    [ComImport, Guid("B32A92B5-BC25-4078-9C08-D7EE95C48E03"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationCacheRequest
    {
        void AddProperty(int propertyId);
        void AddPattern(int patternId);
        IUIAutomationCacheRequest Clone();
        int TreeScope { get; set; }
        IUIAutomationCondition TreeFilter { get; set; }
        int AutomationElementMode { get; set; }
    }

    [ComImport, Guid("4042C624-389C-4AFC-A630-9DF854A541FC"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationTreeWalker { }
}
