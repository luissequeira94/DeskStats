using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace DeskStats;

public sealed class TaskbarOverlayWindow : NativeWindow, IDisposable
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_VISIBLE = 0x10000000;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    private const int WM_SETCURSOR = 0x0020;
    private const int WM_MOUSEACTIVATE = 0x0021;
    private const int IDC_SIZEWE = 32644;
    private const int WM_DISPLAYCHANGE = 0x007E;
    private const int WM_SYSCOMMAND = 0x0112;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_DPICHANGED = 0x02E0;

    private const int MA_NOACTIVATE = 3;
    private const int SC_MINIMIZE = 0xF020;

    private const int SW_HIDE = 0;
    private const int SW_SHOWNOACTIVATE = 4;

    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const uint SWP_SHOWWINDOW = 0x0040;

    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;

    private static readonly IntPtr HWND_TOPMOST = new(-1);

    private readonly Renderer _renderer = new();
    private readonly SynchronizationContext _uiContext;
    private readonly WinEventDelegate _winEventProc;
    private readonly IntPtr _winEventHook;

    private AppConfig _config;
    private TelemetrySnapshot _latestSnapshot = new();
    private bool _isUnlocked;
    private bool _isDragging;
    private POINT _dragStartCursor;
    private Rectangle _dragStartRect;
    private Rectangle _currentWindowRect;
    private Rectangle _currentTaskbarRect;
    private bool _isHiddenForFullscreen;
    private bool _disposed;

    public TaskbarOverlayWindow(AppConfig config, TelemetrySnapshot initialSnapshot, bool isUnlocked)
    {
        _config = config;
        _latestSnapshot = initialSnapshot;
        _isUnlocked = isUnlocked;
        _uiContext = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();

        Screen screen = ResolveTargetScreen();
        float dpiScale = GetMonitorDpiScale(screen);
        (Rectangle taskbarRect, _) = ResolveTaskbarPlacement(screen, dpiScale);
        _currentTaskbarRect = taskbarRect;

        int width = Math.Max(150, (int)Math.Round(196f * dpiScale));
        int height = Math.Clamp(
            taskbarRect.Height - (int)Math.Round(2f * dpiScale),
            (int)Math.Round(38f * dpiScale),
            (int)Math.Round(46f * dpiScale));

        int exStyle = WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST;
        if (!isUnlocked)
            exStyle |= WS_EX_TRANSPARENT;

        var cp = new CreateParams
        {
            Caption = "DeskStatsTaskbarOverlay",
            X = taskbarRect.Left,
            Y = taskbarRect.Top + (taskbarRect.Height - height) / 2,
            Width = width,
            Height = height,
            Style = WS_POPUP | WS_VISIBLE,
            ExStyle = exStyle
        };

        CreateHandle(cp);
        _currentWindowRect = new Rectangle(cp.X, cp.Y, width, height);

        SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);

        _winEventProc = OnForegroundWinEvent;
        _winEventHook = SetWinEventHook(
            EVENT_SYSTEM_FOREGROUND,
            EVENT_SYSTEM_FOREGROUND,
            IntPtr.Zero,
            _winEventProc,
            0,
            0,
            WINEVENT_OUTOFCONTEXT);
    }

    public void OnSnapshotUpdated(TelemetrySnapshot snapshot)
    {
        _latestSnapshot = snapshot;
        if (_disposed || Handle == IntPtr.Zero)
            return;

        _uiContext.Post(_ =>
        {
            if (!_disposed && Handle != IntPtr.Zero)
                RenderAndPresent();
        }, null);
    }

    public void UpdateConfig(AppConfig config)
    {
        _config = config;
        RenderAndPresent();
    }

    public void SetUnlocked(bool unlocked)
    {
        if (_isUnlocked == unlocked || Handle == IntPtr.Zero)
            return;

        _isUnlocked = unlocked;
        _isDragging = false;

        nint exStyle = GetWindowLongPtr(Handle, GWL_EXSTYLE);
        if (unlocked)
            exStyle &= ~WS_EX_TRANSPARENT;
        else
            exStyle |= WS_EX_TRANSPARENT;

        SetWindowLongPtr(Handle, GWL_EXSTYLE, exStyle);
        SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_FRAMECHANGED);

        RenderAndPresent();
    }

    public void NudgeHorizontal(int deltaLeftLogicalPx)
    {
        if (_disposed || Handle == IntPtr.Zero)
            return;

        Screen screen = ResolveTargetScreen();
        float dpiScale = GetMonitorDpiScale(screen);
        (Rectangle taskbarRect, _) = ResolveTaskbarPlacement(screen, dpiScale);
        _currentTaskbarRect = taskbarRect;

        int widgetWidth = _currentWindowRect.Width > 0 ? _currentWindowRect.Width : (int)Math.Round(196f * dpiScale);
        int currentRightOffset = _config.TaskbarOffsetRight
            ?? Math.Max(0, (int)Math.Round((taskbarRect.Right - _currentWindowRect.Right) / dpiScale));

        int maxOffset = Math.Max(0, (int)Math.Floor((taskbarRect.Width - widgetWidth) / dpiScale));
        _config.TaskbarOffsetRight = Math.Clamp(currentRightOffset + deltaLeftLogicalPx, 0, maxOffset);
        _config.Save();
        RenderAndPresent();
    }

    public void SnapToLeftEdge()
    {
        if (_disposed || Handle == IntPtr.Zero)
            return;

        Screen screen = ResolveTargetScreen();
        float dpiScale = GetMonitorDpiScale(screen);
        (Rectangle taskbarRect, _) = ResolveTaskbarPlacement(screen, dpiScale);
        _currentTaskbarRect = taskbarRect;

        int widgetWidth = _currentWindowRect.Width > 0 ? _currentWindowRect.Width : (int)Math.Round(196f * dpiScale);
        int maxOffset = Math.Max(0, (int)Math.Floor((taskbarRect.Width - widgetWidth) / dpiScale));
        _config.TaskbarOffsetRight = Math.Max(0, maxOffset - 12);
        _config.Save();
        RenderAndPresent();
    }

    public void ResetToAutoPosition()
    {
        _config.TaskbarOffsetRight = null;
        _config.Save();
        RenderAndPresent();
    }

    public void RenderAndPresent()
    {
        if (_disposed || Handle == IntPtr.Zero)
            return;

        Screen screen = ResolveTargetScreen();
        if (IsFullscreenWindowOnScreen(screen))
        {
            if (!_isHiddenForFullscreen)
            {
                _isHiddenForFullscreen = true;
                ShowWindow(Handle, SW_HIDE);
            }
            return;
        }

        if (_isHiddenForFullscreen)
        {
            _isHiddenForFullscreen = false;
            ShowWindow(Handle, SW_SHOWNOACTIVATE);
        }

        float dpiScale = GetMonitorDpiScale(screen);
        (Rectangle taskbarRect, Rectangle? notifyRect) = ResolveTaskbarPlacement(screen, dpiScale);
        _currentTaskbarRect = taskbarRect;

        using Bitmap bitmap = _renderer.RenderTaskbar(_latestSnapshot, _config, dpiScale, _isUnlocked, taskbarRect.Height);

        int x;
        if (_isDragging)
        {
            x = _currentWindowRect.X;
        }
        else if (_config.TaskbarOffsetRight is int offsetRight)
        {
            x = taskbarRect.Right - bitmap.Width - (int)Math.Round(offsetRight * dpiScale);
        }
        else if (notifyRect is { } nr && nr.Width > 0 && nr.Left > taskbarRect.Left && nr.Right <= taskbarRect.Right + 2)
        {
            x = nr.Left - bitmap.Width - (int)Math.Round(12f * dpiScale);
        }
        else
        {
            int fallbackOffset = screen.Primary ? 240 : 140;
            x = taskbarRect.Right - bitmap.Width - (int)Math.Round(fallbackOffset * dpiScale);
        }

        x = Math.Clamp(x, taskbarRect.Left, Math.Max(taskbarRect.Left, taskbarRect.Right - bitmap.Width));
        int y = taskbarRect.Top + ((taskbarRect.Height - bitmap.Height) / 2);

        _currentWindowRect = new Rectangle(x, y, bitmap.Width, bitmap.Height);
        PresentLayeredBitmap(bitmap, x, y, _config.GetMasterAlpha());
    }

    private void OnForegroundWinEvent(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (_disposed || Handle == IntPtr.Zero)
            return;

        _uiContext.Post(_ =>
        {
            if (!_disposed && Handle != IntPtr.Zero)
                RenderAndPresent();
        }, null);
    }

    private Screen ResolveTargetScreen()
    {
        Screen[] screens = Screen.AllScreens;
        if (!string.IsNullOrWhiteSpace(_config.MonitorDeviceName))
        {
            foreach (Screen s in screens)
            {
                if (s.DeviceName.Equals(_config.MonitorDeviceName, StringComparison.OrdinalIgnoreCase))
                    return s;
            }
        }

        return Screen.PrimaryScreen ?? screens[0];
    }

    private static (Rectangle TaskbarRect, Rectangle? NotifyRect) ResolveTaskbarPlacement(Screen screen, float dpiScale)
    {
        if (screen.Primary)
        {
            IntPtr tray = FindWindow("Shell_TrayWnd", null);
            if (tray != IntPtr.Zero && GetWindowRect(tray, out RECT trayRectRaw))
            {
                Rectangle trayRect = trayRectRaw.ToRectangle();
                if (trayRect.Width > 0 && trayRect.Height > 0)
                {
                    Rectangle? notifyRect = null;
                    IntPtr notify = FindWindowEx(tray, IntPtr.Zero, "TrayNotifyWnd", null);
                    if (notify != IntPtr.Zero && GetWindowRect(notify, out RECT notifyRectRaw))
                    {
                        Rectangle nr = notifyRectRaw.ToRectangle();
                        if (nr.Width > 0 && nr.Height > 0)
                            notifyRect = nr;
                    }
                    return (trayRect, notifyRect);
                }
            }
        }

        Rectangle b = screen.Bounds;
        Rectangle w = screen.WorkingArea;

        // Bottom taskbar (default Windows 11 position)
        if (b.Bottom > w.Bottom)
            return (new Rectangle(b.Left, w.Bottom, b.Width, b.Bottom - w.Bottom), null);

        // Top taskbar
        if (w.Top > b.Top)
            return (new Rectangle(b.Left, b.Top, b.Width, w.Top - b.Top), null);

        // Left taskbar
        if (w.Left > b.Left)
            return (new Rectangle(b.Left, b.Top, w.Left - b.Left, b.Height), null);

        // Right taskbar
        if (b.Right > w.Right)
            return (new Rectangle(w.Right, b.Top, b.Right - w.Right, b.Height), null);

        // Fallback if taskbar is auto-hidden
        int fallbackH = (int)Math.Round(48f * dpiScale);
        return (new Rectangle(b.Left, b.Bottom - fallbackH, b.Width, fallbackH), null);
    }

    private bool IsFullscreenWindowOnScreen(Screen screen)
    {
        IntPtr fg = GetForegroundWindow();
        if (fg == IntPtr.Zero || fg == Handle || !IsWindowVisible(fg))
            return false;

        string cls = GetWindowClassName(fg);
        if (cls.Equals("Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) ||
            cls.Equals("Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase) ||
            cls.Equals("Progman", StringComparison.OrdinalIgnoreCase) ||
            cls.Equals("WorkerW", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!GetWindowRect(fg, out RECT fgRaw))
            return false;

        Rectangle fgRect = fgRaw.ToRectangle();
        Rectangle bounds = screen.Bounds;
        return fgRect.Left <= bounds.Left &&
               fgRect.Top <= bounds.Top &&
               fgRect.Right >= bounds.Right &&
               fgRect.Bottom >= bounds.Bottom;
    }

    private static string GetWindowClassName(IntPtr hwnd)
    {
        var sb = new StringBuilder(128);
        int len = GetClassName(hwnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString(0, len) : string.Empty;
    }

    private void PresentLayeredBitmap(Bitmap bitmap, int x, int y, byte alpha)
    {
        IntPtr screenDc = GetDC(IntPtr.Zero);
        IntPtr memDc = CreateCompatibleDC(screenDc);
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr oldBitmap = IntPtr.Zero;

        try
        {
            hBitmap = bitmap.GetHbitmap(Color.FromArgb(0));
            oldBitmap = SelectObject(memDc, hBitmap);

            var dstPt = new POINT { X = x, Y = y };
            var size = new SIZE { Width = bitmap.Width, Height = bitmap.Height };
            var srcPt = new POINT { X = 0, Y = 0 };
            var blend = new BLENDFUNCTION
            {
                BlendOp = 0, // AC_SRC_OVER
                BlendFlags = 0,
                SourceConstantAlpha = alpha,
                AlphaFormat = 1 // AC_SRC_ALPHA
            };

            UpdateLayeredWindow(Handle, screenDc, ref dstPt, ref size, memDc, ref srcPt, 0, ref blend, 2); // ULW_ALPHA
            SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
        finally
        {
            if (oldBitmap != IntPtr.Zero)
                SelectObject(memDc, oldBitmap);
            if (hBitmap != IntPtr.Zero)
                DeleteObject(hBitmap);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case WM_SETCURSOR:
            {
                if (_isUnlocked)
                {
                    SetCursor(LoadCursor(IntPtr.Zero, new IntPtr(IDC_SIZEWE)));
                    m.Result = new IntPtr(1);
                    return;
                }
                break;
            }

            case WM_MOUSEACTIVATE:
            {
                m.Result = new IntPtr(MA_NOACTIVATE);
                return;
            }

            case WM_SYSCOMMAND:
            {
                int cmd = (int)(m.WParam.ToInt64() & 0xFFF0);
                if (cmd == SC_MINIMIZE)
                {
                    m.Result = IntPtr.Zero;
                    return;
                }
                break;
            }

            case WM_LBUTTONDOWN:
            {
                if (_isUnlocked)
                {
                    Screen screen = ResolveTargetScreen();
                    float dpiScale = GetMonitorDpiScale(screen);
                    (_currentTaskbarRect, _) = ResolveTaskbarPlacement(screen, dpiScale);

                    _isDragging = true;
                    GetCursorPos(out _dragStartCursor);
                    _dragStartRect = _currentWindowRect;
                    SetCapture(Handle);
                    m.Result = IntPtr.Zero;
                    return;
                }
                break;
            }

            case WM_MOUSEMOVE:
            {
                if (_isUnlocked && _isDragging)
                {
                    GetCursorPos(out POINT cur);
                    int dx = cur.X - _dragStartCursor.X;
                    Rectangle tb = _currentTaskbarRect;

                    int newX = Math.Clamp(_dragStartRect.X + dx, tb.Left, Math.Max(tb.Left, tb.Right - _dragStartRect.Width));
                    int pinnedY = tb.Top + ((tb.Height - _dragStartRect.Height) / 2);

                    _currentWindowRect = new Rectangle(newX, pinnedY, _dragStartRect.Width, _dragStartRect.Height);
                    SetWindowPos(Handle, HWND_TOPMOST, newX, pinnedY, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE);
                    m.Result = IntPtr.Zero;
                    return;
                }
                break;
            }

            case WM_LBUTTONUP:
            {
                if (_isUnlocked && _isDragging)
                {
                    _isDragging = false;
                    ReleaseCapture();

                    Screen screen = ResolveTargetScreen();
                    float dpiScale = GetMonitorDpiScale(screen);
                    Rectangle tb = _currentTaskbarRect;

                    _config.TaskbarOffsetRight = Math.Max(0, (int)Math.Round((tb.Right - _currentWindowRect.Right) / dpiScale));
                    _config.Save();

                    m.Result = IntPtr.Zero;
                    return;
                }
                break;
            }

            case WM_DISPLAYCHANGE:
            case WM_DPICHANGED:
            {
                _uiContext.Post(_ =>
                {
                    if (!_disposed && Handle != IntPtr.Zero)
                        RenderAndPresent();
                }, null);
                break;
            }
        }

        base.WndProc(ref m);
    }

    private static float GetMonitorDpiScale(Screen screen)
    {
        try
        {
            var pt = new POINT
            {
                X = screen.Bounds.Left + (screen.Bounds.Width / 2),
                Y = screen.Bounds.Top + (screen.Bounds.Height / 2)
            };
            IntPtr hMonitor = MonitorFromPoint(pt, 2); // MONITOR_DEFAULTTONEAREST
            if (hMonitor != IntPtr.Zero && GetDpiForMonitor(hMonitor, 0, out uint dpiX, out _) == 0 && dpiX > 0)
            {
                return dpiX / 96.0f;
            }
        }
        catch
        {
            // Fallback to 1.0x
        }
        return 1.0f;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_winEventHook != IntPtr.Zero)
            UnhookWinEvent(_winEventHook);

        if (Handle != IntPtr.Zero)
            DestroyHandle();

        _renderer.Dispose();
    }

    private delegate void WinEventDelegate(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE
    {
        public int Width;
        public int Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public Rectangle ToRectangle() => new(Left, Top, Right - Left, Bottom - Top);
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct BLENDFUNCTION
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    private static nint GetWindowLongPtr(IntPtr hWnd, int nIndex) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, nIndex) : GetWindowLong32(hWnd, nIndex);

    private static nint SetWindowLongPtr(IntPtr hWnd, int nIndex, nint dwNewLong) =>
        IntPtr.Size == 8 ? SetWindowLongPtr64(hWnd, nIndex, dwNewLong) : SetWindowLong32(hWnd, nIndex, (int)dwNewLong);

    [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    private static extern nint GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLong")]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
    private static extern nint SetWindowLongPtr64(IntPtr hWnd, int nIndex, nint dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateLayeredWindow(
        IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
        IntPtr hdcSrc, ref POINT pptSrc, uint crKey, ref BLENDFUNCTION pblend, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr hwndParent, IntPtr hwndChildAfter, string? lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(
        uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventDelegate lpfnWinEventProc,
        uint idProcess, uint idThread, uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCapture(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursor(IntPtr hInstance, IntPtr lpCursorName);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr hCursor);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);
}
