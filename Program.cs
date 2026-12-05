using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Win32;

namespace DeskStats;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        using var singleInstance = new Mutex(initiallyOwned: true, "DeskStats_SingleInstance_Mutex", out bool createdNew);
        if (!createdNew)
            return;

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        using var context = new DeskStatsAppContext();
        Application.Run(context);
    }
}

internal sealed class DeskStatsAppContext : ApplicationContext
{
    private const string RunRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppRunName = "DeskStats";

    private AppConfig _config;
    private readonly OverlayWindow _overlay;
    private TaskbarOverlayWindow? _taskbarOverlay;
    private readonly HardwareMonitor _monitor;
    private readonly NotifyIcon _trayIcon;
    private readonly Icon _customIcon;
    private readonly ContextMenuStrip _menu;

    private readonly ToolStripMenuItem _monitorMenuItem;
    private readonly ToolStripMenuItem _taskbarMenuItem;
    private readonly ToolStripMenuItem _taskbarPositionMenuItem;
    private readonly ToolStripMenuItem _unlockMenuItem;
    private readonly ToolStripMenuItem _refreshMenuItem;
    private readonly ToolStripMenuItem _startupMenuItem;

    public DeskStatsAppContext()
    {
        _config = AppConfig.Load();
        _overlay = new OverlayWindow(_config);
        _monitor = new HardwareMonitor(_config);

        _monitor.SnapshotUpdated += OnMonitorSnapshotUpdated;

        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

        _customIcon = CreateTrayIcon(_config.GetAccentColor());

        _menu = new ContextMenuStrip
        {
            Renderer = new DarkMenuRenderer(),
            ShowImageMargin = true,
            ShowCheckMargin = true
        };

        _monitorMenuItem = new ToolStripMenuItem("Monitor");
        _monitorMenuItem.DropDownOpening += (_, _) => PopulateMonitorMenu();

        _taskbarMenuItem = new ToolStripMenuItem("Taskbar Overlay");
        _taskbarMenuItem.Click += (_, _) => ToggleTaskbarOverlay();

        _taskbarPositionMenuItem = new ToolStripMenuItem("Taskbar Position");
        _taskbarPositionMenuItem.DropDownItems.Add("Move Left (← 20px)", null, (_, _) => _taskbarOverlay?.NudgeHorizontal(20));
        _taskbarPositionMenuItem.DropDownItems.Add("Move Right (→ 20px)", null, (_, _) => _taskbarOverlay?.NudgeHorizontal(-20));
        _taskbarPositionMenuItem.DropDownItems.Add("Move Left Fast (← 100px)", null, (_, _) => _taskbarOverlay?.NudgeHorizontal(100));
        _taskbarPositionMenuItem.DropDownItems.Add("Move Right Fast (→ 100px)", null, (_, _) => _taskbarOverlay?.NudgeHorizontal(-100));
        _taskbarPositionMenuItem.DropDownItems.Add(new ToolStripSeparator());
        _taskbarPositionMenuItem.DropDownItems.Add("Snap to Left Edge", null, (_, _) => _taskbarOverlay?.SnapToLeftEdge());
        _taskbarPositionMenuItem.DropDownItems.Add("Auto (Left of System Tray)", null, (_, _) => _taskbarOverlay?.ResetToAutoPosition());

        _unlockMenuItem = new ToolStripMenuItem("Unlock / Adjust Position (Ctrl+Alt+D)");
        _unlockMenuItem.Click += (_, _) => _overlay.ToggleUnlock();
        _overlay.UnlockStateChanged += unlocked =>
        {
            _unlockMenuItem.Checked = unlocked;
            _taskbarOverlay?.SetUnlocked(unlocked);
        };

        _refreshMenuItem = new ToolStripMenuItem("Refresh Rate");
        AddRefreshOption("1s", 1000);
        AddRefreshOption("2s", 2000);
        AddRefreshOption("5s", 5000);

        _startupMenuItem = new ToolStripMenuItem("Start with Windows");
        _startupMenuItem.Click += (_, _) => ToggleStartup();

        var openConfigItem = new ToolStripMenuItem("Open config.json");
        openConfigItem.Click += (_, _) => OpenConfigFile();

        var reloadConfigItem = new ToolStripMenuItem("Reload Config");
        reloadConfigItem.Click += (_, _) => ReloadConfig();

        var exitItem = new ToolStripMenuItem("Exit");
        exitItem.Click += (_, _) => ExitThread();

        _menu.Items.Add(_monitorMenuItem);
        _menu.Items.Add(_taskbarMenuItem);
        _menu.Items.Add(_taskbarPositionMenuItem);
        _menu.Items.Add(_unlockMenuItem);
        _menu.Items.Add(_refreshMenuItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_startupMenuItem);
        _menu.Items.Add(openConfigItem);
        _menu.Items.Add(reloadConfigItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(exitItem);

        _menu.Opening += (_, _) =>
        {
            _taskbarMenuItem.Checked = _config.TaskbarOverlayEnabled;
            _taskbarPositionMenuItem.Enabled = _config.TaskbarOverlayEnabled;
            _unlockMenuItem.Checked = _overlay.IsUnlocked;
            _startupMenuItem.Checked = IsStartupEnabled();
            UpdateRefreshChecks();
        };

        _trayIcon = new NotifyIcon
        {
            Icon = _customIcon,
            Text = "DeskStats",
            ContextMenuStrip = _menu,
            Visible = true
        };

        SyncTaskbarOverlayState();
        _overlay.RenderAndPresent();
    }

    private void PopulateMonitorMenu()
    {
        _monitorMenuItem.DropDownItems.Clear();
        Screen active = _overlay.ResolveTargetScreen();
        Screen[] screens = Screen.AllScreens;

        for (int i = 0; i < screens.Length; i++)
        {
            Screen s = screens[i];
            string primaryTag = s.Primary ? " (Primary)" : string.Empty;
            string label = $"Display {i + 1}: {s.Bounds.Width}×{s.Bounds.Height}{primaryTag}";
            var item = new ToolStripMenuItem(label)
            {
                Checked = s.DeviceName.Equals(active.DeviceName, StringComparison.OrdinalIgnoreCase)
            };
            string targetDevice = s.DeviceName;
            item.Click += (_, _) =>
            {
                _config.MonitorDeviceName = targetDevice;
                _config.Save();
                _overlay.UpdateConfig(_config);
                _taskbarOverlay?.UpdateConfig(_config);
            };
            _monitorMenuItem.DropDownItems.Add(item);
        }
    }

    private void AddRefreshOption(string label, int intervalMs)
    {
        var item = new ToolStripMenuItem(label) { Tag = intervalMs };
        item.Click += (_, _) =>
        {
            _config.PollingIntervalMs = intervalMs;
            _config.Save();
            _monitor.UpdateConfig(_config);
            UpdateRefreshChecks();
        };
        _refreshMenuItem.DropDownItems.Add(item);
    }

    private void UpdateRefreshChecks()
    {
        foreach (ToolStripItem item in _refreshMenuItem.DropDownItems)
        {
            if (item is ToolStripMenuItem mi && mi.Tag is int ms)
                mi.Checked = _config.PollingIntervalMs == ms;
        }
    }

    private static bool IsStartupEnabled()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunRegistryKey, writable: false);
        return key?.GetValue(AppRunName) is string val && !string.IsNullOrWhiteSpace(val);
    }

    private static void ToggleStartup()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunRegistryKey, writable: true);
        if (key is null) return;

        if (IsStartupEnabled())
        {
            key.DeleteValue(AppRunName, throwOnMissingValue: false);
        }
        else
        {
            string? exePath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exePath))
                key.SetValue(AppRunName, $"\"{exePath}\"");
        }
    }

    private void OpenConfigFile()
    {
        if (!File.Exists(AppConfig.ConfigPath))
            _config.Save();

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = AppConfig.ConfigPath,
                UseShellExecute = true
            });
        }
        catch
        {
            // Ignore shell launch failure
        }
    }

    private void OnMonitorSnapshotUpdated(TelemetrySnapshot snapshot)
    {
        _overlay.OnSnapshotUpdated(snapshot);
        _taskbarOverlay?.OnSnapshotUpdated(snapshot);
    }

    private void ToggleTaskbarOverlay()
    {
        _config.TaskbarOverlayEnabled = !_config.TaskbarOverlayEnabled;
        _config.Save();
        SyncTaskbarOverlayState();
    }

    private void SyncTaskbarOverlayState()
    {
        if (_config.TaskbarOverlayEnabled)
        {
            if (_taskbarOverlay is null)
            {
                _taskbarOverlay = new TaskbarOverlayWindow(_config, _monitor.LatestSnapshot, _overlay.IsUnlocked);
                _taskbarOverlay.RenderAndPresent();
            }
            else
            {
                _taskbarOverlay.UpdateConfig(_config);
                _taskbarOverlay.SetUnlocked(_overlay.IsUnlocked);
            }
        }
        else if (_taskbarOverlay is not null)
        {
            _taskbarOverlay.Dispose();
            _taskbarOverlay = null;
        }
    }

    private void ReloadConfig()
    {
        _config = AppConfig.Load();
        _monitor.UpdateConfig(_config);
        _overlay.UpdateConfig(_config);
        SyncTaskbarOverlayState();
        _monitor.TriggerImmediatePoll();
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        OnMonitorSnapshotUpdated(_monitor.LatestSnapshot);
    }

    protected override void ExitThreadCore()
    {
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        _monitor.SnapshotUpdated -= OnMonitorSnapshotUpdated;

        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        _menu.Dispose();
        _customIcon.Dispose();
        _monitor.Dispose();
        _taskbarOverlay?.Dispose();
        _taskbarOverlay = null;
        _overlay.Dispose();

        base.ExitThreadCore();
    }

    private static Icon CreateTrayIcon(Color accent)
    {
        using var bmp = new Bitmap(32, 32);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            using var bgBrush = new SolidBrush(Color.FromArgb(240, 28, 32, 38));
            g.FillEllipse(bgBrush, 1, 1, 30, 30);

            using var borderPen = new Pen(Color.FromArgb(140, accent), 1.5f);
            g.DrawEllipse(borderPen, 1.5f, 1.5f, 29, 29);

            using var barBrush = new SolidBrush(accent);
            using var barMuted = new SolidBrush(Color.FromArgb(200, 230, 238, 245));
            g.FillRectangle(barMuted, 8, 17, 4, 7);
            g.FillRectangle(barBrush, 14, 11, 4, 13);
            g.FillRectangle(barMuted, 20, 14, 4, 10);
        }

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using Icon temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
    {
        public DarkMenuRenderer() : base(new DarkColorTable())
        {
            RoundedEdges = false;
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? Color.FromArgb(235, 238, 242) : Color.FromArgb(120, 125, 132);
            base.OnRenderItemText(e);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = Color.FromArgb(190, 200, 210);
            base.OnRenderArrow(e);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            Rectangle rect = e.ImageRectangle;
            rect.Inflate(1, 1);

            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var bgBrush = new SolidBrush(Color.FromArgb(75, 100, 181, 246));
            using var borderPen = new Pen(Color.FromArgb(140, 100, 181, 246), 1f);
            e.Graphics.FillRectangle(bgBrush, rect);
            e.Graphics.DrawRectangle(borderPen, rect);

            using var checkPen = new Pen(Color.FromArgb(235, 240, 245), 1.8f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };

            Point p1 = new(rect.Left + rect.Width / 4, rect.Top + rect.Height / 2);
            Point p2 = new(rect.Left + (rect.Width * 5) / 11, rect.Bottom - rect.Height / 3);
            Point p3 = new(rect.Right - rect.Width / 4, rect.Top + rect.Height / 3);
            e.Graphics.DrawLines(checkPen, new[] { p1, p2, p3 });
        }
    }

    private sealed class DarkColorTable : ProfessionalColorTable
    {
        private static readonly Color Bg = Color.FromArgb(30, 32, 36);
        private static readonly Color Hover = Color.FromArgb(52, 56, 64);
        private static readonly Color Border = Color.FromArgb(62, 66, 74);

        public override Color ToolStripDropDownBackground => Bg;
        public override Color ImageMarginGradientBegin => Bg;
        public override Color ImageMarginGradientMiddle => Bg;
        public override Color ImageMarginGradientEnd => Bg;
        public override Color MenuBorder => Border;
        public override Color MenuItemBorder => Hover;
        public override Color MenuItemSelected => Hover;
        public override Color MenuItemSelectedGradientBegin => Hover;
        public override Color MenuItemSelectedGradientEnd => Hover;
        public override Color SeparatorDark => Border;
        public override Color SeparatorLight => Border;
        public override Color CheckBackground => Color.FromArgb(60, 100, 181, 246);
        public override Color CheckSelectedBackground => Color.FromArgb(90, 100, 181, 246);
    }
}
