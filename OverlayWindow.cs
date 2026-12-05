using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace DeskStats;

public sealed class OverlayWindow : NativeWindow, IDisposable
{
    private const int HOTKEY_ID = 0x4453; // "DS"
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_NOREPEAT = 0x4000;

    private const int GWL_EXSTYLE = -20;
    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_VISIBLE = 0x10000000;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    private const int WM_SHOWWINDOW = 0x0018;
    private const int WM_MOUSEACTIVATE = 0x0021;
    private const int WM_WINDOWPOSCHANGING = 0x0046;
    private const int WM_DISPLAYCHANGE = 0x007E;
    private const int WM_SYSCOMMAND = 0x0112;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_DPICHANGED = 0x02E0;
    private const int WM_HOTKEY = 0x0312;

    private const int MA_NOACTIVATE = 3;
    private const int SC_MINIMIZE = 0xF020;

    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint SWP_HIDEWINDOW = 0x0080;

    private static readonly IntPtr HWND_BOTTOM = new(1);

    private readonly Renderer _renderer = new();
    private readonly SynchronizationContext _uiContext;
    private AppConfig _config;
    private TelemetrySnapshot _latestSnapshot = new();
    private bool _isUnlocked;
    private bool _isDragging;
    private POINT _dragStartCursor;
    private Rectangle _dragStartRect;
    private Rectangle _currentWindowRect;
    private bool _disposed;

    public bool IsUnlocked => _isUnlocked;
    public event Action<bool>? UnlockStateChanged;

    public OverlayWindow(AppConfig config)
    {
        _config = config;
        _uiContext = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();

        Screen screen = ResolveTargetScreen();
        float dpiScale = GetMonitorDpiScale(screen);
        int width = Math.Max(120, (int)Math.Round(_config.ColumnWidth * dpiScale));
        int x = screen.WorkingArea.Right - width - (int)Math.Round(_config.MarginRight * dpiScale);
        int y = screen.WorkingArea.Top + (int)Math.Round(_config.MarginTop * dpiScale);

        var cp = new CreateParams
        {
            Caption = "DeskStatsOverlay",
            X = x,
            Y = y,
            Width = width,
            Height = 200,
            Style = WS_POPUP | WS_VISIBLE,
            ExStyle = WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE
        };

        CreateHandle(cp);
        _currentWindowRect = new Rectangle(x, y, width, 200);

        SetWindowPos(Handle, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
        RegisterHotKey(Handle, HOTKEY_ID, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, (uint)Keys.D);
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
        SetWindowPos(Handle, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_FRAMECHANGED);

        UnlockStateChanged?.Invoke(_isUnlocked);
        RenderAndPresent();
    }

    public void ToggleUnlock() => SetUnlocked(!_isUnlocked);

    public Screen ResolveTargetScreen()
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

    public void RenderAndPresent()
    {
        if (_disposed || Handle == IntPtr.Zero)
            return;

        Screen screen = ResolveTargetScreen();
        Rectangle workArea = screen.WorkingArea;
        float dpiScale = GetMonitorDpiScale(screen);

        int maxHeight = Math.Max(120, workArea.Height - (int)Math.Round(_config.MarginTop * dpiScale) - 8);
        using Bitmap bitmap = _renderer.Render(_latestSnapshot, _config, dpiScale, _isUnlocked, maxHeight);

        int x = workArea.Right - bitmap.Width - (int)Math.Round(_config.MarginRight * dpiScale);
        int y = workArea.Top + (int)Math.Round(_config.MarginTop * dpiScale);

        x = Math.Clamp(x, workArea.Left, Math.Max(workArea.Left, workArea.Right - bitmap.Width));
        y = Math.Clamp(y, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - bitmap.Height));

        _currentWindowRect = new Rectangle(x, y, bitmap.Width, bitmap.Height);
        PresentLayeredBitmap(bitmap, x, y, _config.GetMasterAlpha());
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
            SetWindowPos(Handle, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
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
            case WM_WINDOWPOSCHANGING:
            {
                var wp = Marshal.PtrToStructure<WINDOWPOS>(m.LParam);
                wp.hwndInsertAfter = HWND_BOTTOM;
                wp.flags &= ~SWP_HIDEWINDOW;
                wp.flags |= SWP_NOACTIVATE;
                Marshal.StructureToPtr(wp, m.LParam, fDeleteOld: false);
                break;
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

            case WM_SHOWWINDOW:
            {
                if (m.WParam == IntPtr.Zero)
                {
                    // Prevent Win+D or desktop shell from hiding the overlay
                    m.Result = IntPtr.Zero;
                    return;
                }
                break;
            }

            case WM_MOUSEACTIVATE:
            {
                m.Result = new IntPtr(MA_NOACTIVATE);
                return;
            }

            case WM_HOTKEY:
            {
                if (m.WParam.ToInt32() == HOTKEY_ID)
                {
                    ToggleUnlock();
                    m.Result = IntPtr.Zero;
                    return;
                }
                break;
            }

            case WM_LBUTTONDOWN:
            {
                if (_isUnlocked)
                {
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
                    int dy = cur.Y - _dragStartCursor.Y;

                    Screen screen = ResolveTargetScreen();
                    Rectangle work = screen.WorkingArea;
                    int newX = Math.Clamp(_dragStartRect.X + dx, work.Left, Math.Max(work.Left, work.Right - _dragStartRect.Width));
                    int newY = Math.Clamp(_dragStartRect.Y + dy, work.Top, Math.Max(work.Top, work.Bottom - _dragStartRect.Height));

                    _currentWindowRect = new Rectangle(newX, newY, _dragStartRect.Width, _dragStartRect.Height);
                    SetWindowPos(Handle, HWND_BOTTOM, newX, newY, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE);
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
                    Rectangle work = screen.WorkingArea;
                    float dpiScale = GetMonitorDpiScale(screen);

                    _config.MarginRight = Math.Max(0, (int)Math.Round((work.Right - _currentWindowRect.Right) / dpiScale));
                    _config.MarginTop = Math.Max(0, (int)Math.Round((_currentWindowRect.Top - work.Top) / dpiScale));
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

        if (Handle != IntPtr.Zero)
        {
            UnregisterHotKey(Handle, HOTKEY_ID);
            DestroyHandle();
        }
        _renderer.Dispose();
    }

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

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct BLENDFUNCTION
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPOS
    {
        public IntPtr hwnd;
        public IntPtr hwndInsertAfter;
        public int x;
        public int y;
        public int cx;
        public int cy;
        public uint flags;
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

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateLayeredWindow(
        IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
        IntPtr hdcSrc, ref POINT pptSrc, uint crKey, ref BLENDFUNCTION pblend, uint dwFlags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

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
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);
}
