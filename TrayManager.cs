using System.Diagnostics;
using System.Drawing;
using System.Text;
using Microsoft.Win32;

namespace TrayMinimizer;

internal sealed class TrayManager : IDisposable
{
    private sealed class HiddenWindowEntry : IDisposable
    {
        public IntPtr Hwnd { get; init; }
        public string Title { get; init; } = string.Empty;
        public bool WasMaximized { get; init; }
        public DateTime HiddenAtUtc { get; init; }
        public NotifyIcon TrayIcon { get; init; } = null!;
        public Icon OwnedIcon { get; init; } = null!;
        public ContextMenuStrip Menu { get; init; } = null!;

        public void Dispose()
        {
            TrayIcon.Visible = false;
            TrayIcon.Dispose();
            Menu.Dispose();
            OwnedIcon.Dispose();
        }
    }

    private readonly Dictionary<IntPtr, HiddenWindowEntry> _hidden = new();
    private readonly NotifyIcon _mainIcon;
    private readonly Icon _mainOwnedIcon;
    private readonly ContextMenuStrip _mainMenu;
    private readonly System.Windows.Forms.Timer _watchdogTimer;
    private readonly SettingsStore _settings;
    private readonly Action _onExitRequested;
    private WindowTracker? _tracker;
    private bool _disposed;

    public TrayManager(SettingsStore settings, Action onExitRequested)
    {
        _settings = settings;
        _onExitRequested = onExitRequested;
        _mainOwnedIcon = IconRenderer.CreateMonochromeTrayIcon(32);
        _mainMenu = new ContextMenuStrip();
        _mainMenu.Opening += (_, _) => RebuildMainMenu();

        _mainIcon = new NotifyIcon
        {
            Icon = _mainOwnedIcon,
            Text = "Tray Minimizer",
            ContextMenuStrip = _mainMenu,
            Visible = true
        };
        _mainIcon.DoubleClick += (_, _) => RestoreAll();

        _watchdogTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        _watchdogTimer.Tick += (_, _) => PruneStaleEntries();
        _watchdogTimer.Start();

        SystemEvents.SessionEnding += OnSessionEnding;

        RebuildMainMenu();
    }

    public void AttachTracker(WindowTracker tracker)
    {
        _tracker = tracker;
    }

    public bool IsHidden(IntPtr hwnd) => _hidden.ContainsKey(hwnd);

    public void MinimizeToTray(IntPtr hwnd)
    {
        if (_disposed) return;
        if (!NativeMethods.IsWindow(hwnd) || _hidden.ContainsKey(hwnd)) return;

        string title = GetWindowTitleSafe(hwnd);
        Icon icon = ExtractWindowIcon(hwnd);
        bool wasMaximized = NativeMethods.IsZoomed(hwnd);

        var menu = new ContextMenuStrip();
        var restoreItem = new ToolStripMenuItem("Восстановить");
        restoreItem.Click += (_, _) => RestoreWindow(hwnd);
        var closeItem = new ToolStripMenuItem("Закрыть окно");
        closeItem.Click += (_, _) => CloseHiddenWindow(hwnd);
        menu.Items.Add(restoreItem);
        menu.Items.Add(closeItem);

        var trayIcon = new NotifyIcon
        {
            Icon = icon,
            Text = TruncateForTray(title),
            ContextMenuStrip = menu,
            Visible = true
        };
        trayIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                RestoreWindow(hwnd);
            }
        };

        _hidden[hwnd] = new HiddenWindowEntry
        {
            Hwnd = hwnd,
            Title = title,
            WasMaximized = wasMaximized,
            HiddenAtUtc = DateTime.UtcNow,
            TrayIcon = trayIcon,
            OwnedIcon = icon,
            Menu = menu
        };

        NativeMethods.ShowWindowAsync(hwnd, NativeMethods.SW_HIDE);
        _tracker?.SyncOverlays();
    }

    public void RestoreWindow(IntPtr hwnd)
    {
        if (!_hidden.TryGetValue(hwnd, out HiddenWindowEntry? entry)) return;

        _hidden.Remove(hwnd);
        bool wasMax = entry.WasMaximized;
        entry.Dispose();

        if (NativeMethods.IsWindow(hwnd))
        {
            int cmd = wasMax
                ? NativeMethods.SW_SHOWMAXIMIZED
                : (NativeMethods.IsIconic(hwnd) ? NativeMethods.SW_RESTORE : NativeMethods.SW_SHOW);
            NativeMethods.ShowWindowAsync(hwnd, cmd);
            ForceForeground(hwnd);
        }

        _tracker?.RequestSync();
    }

    public void RestoreAll()
    {
        foreach (IntPtr hwnd in _hidden.Keys.ToList())
        {
            RestoreWindow(hwnd);
        }
    }

    private void CloseHiddenWindow(IntPtr hwnd)
    {
        if (_hidden.TryGetValue(hwnd, out HiddenWindowEntry? entry))
        {
            _hidden.Remove(hwnd);
            entry.Dispose();
        }

        if (NativeMethods.IsWindow(hwnd))
        {
            NativeMethods.ShowWindowAsync(hwnd, NativeMethods.SW_SHOW);
            NativeMethods.PostMessage(hwnd, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        }

        _tracker?.RequestSync();
    }

    private void PruneStaleEntries()
    {
        if (_disposed || _hidden.Count == 0) return;

        DateTime now = DateTime.UtcNow;
        foreach (IntPtr hwnd in _hidden.Keys.ToList())
        {
            if (!_hidden.TryGetValue(hwnd, out HiddenWindowEntry? entry)) continue;

            if (!NativeMethods.IsWindow(hwnd))
            {
                _hidden.Remove(hwnd);
                entry.Dispose();
                continue;
            }

            // 2-second grace period so ShowWindowAsync(SW_HIDE) finishes on busy apps before pruning.
            if ((now - entry.HiddenAtUtc).TotalMilliseconds >= 2000 && NativeMethods.IsWindowVisible(hwnd))
            {
                _hidden.Remove(hwnd);
                entry.Dispose();
            }
        }
    }

    private void OnSessionEnding(object? sender, SessionEndingEventArgs e)
    {
        RestoreAll();
    }

    private void RebuildMainMenu()
    {
        _mainMenu.Items.Clear();

        var header = new ToolStripMenuItem("Tray Minimizer") { Enabled = false };
        _mainMenu.Items.Add(header);
        _mainMenu.Items.Add(new ToolStripSeparator());

        if (_hidden.Count > 0)
        {
            foreach (HiddenWindowEntry entry in _hidden.Values)
            {
                IntPtr targetHwnd = entry.Hwnd;
                var item = new ToolStripMenuItem(TruncateMenuTitle(entry.Title));
                item.Click += (_, _) => RestoreWindow(targetHwnd);
                _mainMenu.Items.Add(item);
            }

            _mainMenu.Items.Add(new ToolStripSeparator());
        }

        var restoreAllItem = new ToolStripMenuItem("Восстановить все окна")
        {
            Enabled = _hidden.Count > 0
        };
        restoreAllItem.Click += (_, _) => RestoreAll();
        _mainMenu.Items.Add(restoreAllItem);

        var refreshItem = new ToolStripMenuItem("Обновить кнопки на окнах");
        refreshItem.Click += (_, _) => _tracker?.ForceFullRefresh();
        _mainMenu.Items.Add(refreshItem);

        IReadOnlyList<string> ignored = _settings.GetIgnoredProcesses();
        if (ignored.Count > 0)
        {
            var ignoredMenu = new ToolStripMenuItem($"Исключения ({ignored.Count})");
            foreach (string procName in ignored)
            {
                string captured = procName;
                var unignore = new ToolStripMenuItem($"Вернуть кнопку для {captured}");
                unignore.Click += (_, _) =>
                {
                    _settings.SetIgnored(captured, false);
                    _tracker?.ForceFullRefresh();
                };
                ignoredMenu.DropDownItems.Add(unignore);
            }
            _mainMenu.Items.Add(ignoredMenu);
        }

        var autostartItem = new ToolStripMenuItem("Запускать вместе с Windows")
        {
            Checked = IsAutostartEnabled(),
            CheckOnClick = false
        };
        autostartItem.Click += (_, _) => ToggleAutostart();
        _mainMenu.Items.Add(autostartItem);

        _mainMenu.Items.Add(new ToolStripSeparator());

        var exitItem = new ToolStripMenuItem("Выход");
        exitItem.Click += (_, _) => _onExitRequested();
        _mainMenu.Items.Add(exitItem);
    }

    private static void ForceForeground(IntPtr hwnd)
    {
        NativeMethods.BringWindowToTop(hwnd);
        if (NativeMethods.SetForegroundWindow(hwnd)) return;

        IntPtr fg = NativeMethods.GetForegroundWindow();
        uint fgThread = fg != IntPtr.Zero ? NativeMethods.GetWindowThreadProcessId(fg, out _) : 0;
        uint curThread = NativeMethods.GetCurrentThreadId();
        uint targetThread = NativeMethods.GetWindowThreadProcessId(hwnd, out _);

        bool attachedFg = fgThread != 0 && fgThread != curThread && NativeMethods.AttachThreadInput(curThread, fgThread, true);
        bool attachedTarget = targetThread != 0 && targetThread != curThread && NativeMethods.AttachThreadInput(curThread, targetThread, true);
        try
        {
            NativeMethods.BringWindowToTop(hwnd);
            NativeMethods.SetForegroundWindow(hwnd);
        }
        finally
        {
            if (attachedTarget) NativeMethods.AttachThreadInput(curThread, targetThread, false);
            if (attachedFg) NativeMethods.AttachThreadInput(curThread, fgThread, false);
        }
    }

    public static bool IsAutostartEnabled() => AutostartHelper.IsEnabled();

    public static void EnableAutostart()
    {
        string? exePath = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(exePath))
        {
            AutostartHelper.Enable(exePath);
        }
    }

    public static void DisableAutostart() => AutostartHelper.Disable();

    private static void ToggleAutostart()
    {
        if (IsAutostartEnabled())
        {
            DisableAutostart();
        }
        else
        {
            EnableAutostart();
        }
    }

    private static string GetWindowTitleSafe(IntPtr hwnd)
    {
        var sb = new StringBuilder(256);
        int len = NativeMethods.GetWindowText(hwnd, sb, sb.Capacity);
        if (len > 0) return sb.ToString();

        try
        {
            NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid != 0)
            {
                using Process proc = Process.GetProcessById((int)pid);
                return proc.ProcessName;
            }
        }
        catch
        {
            // Fallback below.
        }

        return "Окно";
    }

    private static Icon ExtractWindowIcon(IntPtr hwnd)
    {
        IntPtr hIcon = QueryWindowIconHandle(hwnd);
        if (hIcon != IntPtr.Zero)
        {
            IntPtr copy = NativeMethods.CopyIcon(hIcon);
            if (copy != IntPtr.Zero)
            {
                try
                {
                    using var temp = Icon.FromHandle(copy);
                    return (Icon)temp.Clone();
                }
                finally
                {
                    NativeMethods.DestroyIcon(copy);
                }
            }
        }

        try
        {
            uint pid = ResolveRealProcessId(hwnd);
            if (pid != 0)
            {
                using Process proc = Process.GetProcessById((int)pid);
                string? exePath = proc.MainModule?.FileName;
                if (!string.IsNullOrEmpty(exePath))
                {
                    Icon? associated = Icon.ExtractAssociatedIcon(exePath);
                    if (associated != null) return associated;
                }
            }
        }
        catch
        {
            // Fallback below.
        }

        return IconRenderer.CreateMonochromeTrayIcon(16);
    }

    private static uint ResolveRealProcessId(IntPtr hwnd)
    {
        NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0) return 0;

        try
        {
            using Process proc = Process.GetProcessById((int)pid);
            if (!proc.ProcessName.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
            {
                return pid;
            }
        }
        catch
        {
            return pid;
        }

        // For UWP ApplicationFrameWindow, find the hosted child CoreWindow process.
        uint childPid = pid;
        NativeMethods.EnumChildWindows(hwnd, (child, _) =>
        {
            NativeMethods.GetWindowThreadProcessId(child, out uint cpid);
            if (cpid != 0 && cpid != pid)
            {
                childPid = cpid;
                return false;
            }
            return true;
        }, IntPtr.Zero);

        return childPid;
    }

    private static IntPtr QueryWindowIconHandle(IntPtr hwnd)
    {
        int[] iconTypes = [NativeMethods.ICON_SMALL2, NativeMethods.ICON_SMALL, NativeMethods.ICON_BIG];
        foreach (int iconType in iconTypes)
        {
            IntPtr result = IntPtr.Zero;
            NativeMethods.SendMessageTimeout(
                hwnd,
                NativeMethods.WM_GETICON,
                (IntPtr)iconType,
                IntPtr.Zero,
                NativeMethods.SMTO_ABORTIFHUNG,
                80,
                out result);

            if (result != IntPtr.Zero) return result;
        }

        IntPtr classIcon = NativeMethods.GetClassLongPtr(hwnd, NativeMethods.GCLP_HICONSM);
        if (classIcon != IntPtr.Zero) return classIcon;

        return NativeMethods.GetClassLongPtr(hwnd, NativeMethods.GCLP_HICON);
    }

    private static string TruncateForTray(string text)
    {
        const int maxLen = 63;
        return text.Length <= maxLen ? text : text[..(maxLen - 3)] + "...";
    }

    private static string TruncateMenuTitle(string text)
    {
        const int maxLen = 48;
        return text.Length <= maxLen ? text : text[..(maxLen - 3)] + "...";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        SystemEvents.SessionEnding -= OnSessionEnding;

        _watchdogTimer.Stop();
        _watchdogTimer.Dispose();

        RestoreAll();

        _mainIcon.Visible = false;
        _mainIcon.Dispose();
        _mainMenu.Dispose();
        _mainOwnedIcon.Dispose();
    }
}
