using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows;
using System.Windows.Threading;
using NetSentry.Core;
using NetSentry.UI;
using WinForms = System.Windows.Forms;

namespace NetSentry;

public partial class App : Application
{
    private AppConfig _cfg = null!;
    private TrafficAggregator _agg = null!;
    private EtwMonitor _monitor = null!;
    private AlertEngine _alerts = null!;
    private FirewallManager _firewall = null!;
    private ClashMonitor _clash = null!;
    private WinForms.NotifyIcon _tray = null!;
    private MainWindow? _window;
    private DispatcherTimer _timer = null!;

    private WinForms.ToolStripMenuItem _autoStartItem = null!;
    private Icon _iconIdle = null!;
    private Icon _iconActive = null!;
    private Icon _iconAlert = null!;
    private DateTime _alertFlashUntil = DateTime.MinValue;
    private int _ticks;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _cfg = AppConfig.Load();
        FriendlyName.Init(_cfg);
        _agg = new TrafficAggregator
        {
            MinuteRetentionDays = _cfg.MinuteRetentionDays,
            IsRelay = _cfg.IsRelay,          // 代理进程不计入总量，避免与被转发的应用重复
        };
        MinuteStore.Cleanup(_cfg.MinuteRetentionDays);   // 启动时清掉过期的分钟级数据
        _alerts = new AlertEngine(_cfg);
        _firewall = new FirewallManager();
        _monitor = new EtwMonitor(_agg);

        // 让 Clash 报告连接所属进程（热生效 + 写入配置，重启后保持），再开始采集走节点/直连
        if (_cfg.EnableClashSplit)
        {
            ClashSetup.Ensure();
            _clash = new ClashMonitor();
            _clash.Start();
        }

        _iconIdle = MakeIcon(Color.Gray, Color.Gray);
        _iconActive = MakeIcon(Color.LimeGreen, Color.DodgerBlue);
        _iconAlert = MakeIcon(Color.Red, Color.OrangeRed);

        _tray = new WinForms.NotifyIcon
        {
            Icon = _iconIdle,
            Visible = true,
            Text = "LENAKIDS-NetSentry",
        };
        _tray.DoubleClick += (_, _) => ShowDetails();

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add("打开详情", null, (_, _) => ShowDetails());
        menu.Items.Add("打开配置文件", null, (_, _) => OpenPath(AppConfig.ConfigPath));
        menu.Items.Add("打开数据目录", null, (_, _) => OpenPath(AppConfig.DataDir));
        menu.Items.Add(new WinForms.ToolStripSeparator());

        _autoStartItem = new WinForms.ToolStripMenuItem("开机自启动（静默）");
        _autoStartItem.Click += (_, _) => ToggleAutoStart();
        menu.Items.Add(_autoStartItem);
        // 每次弹出菜单时按真实状态刷新勾选
        menu.Opening += (_, _) => _autoStartItem.Checked = StartupManager.IsEnabled();

        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add("退出", null, (_, _) => ExitApp());
        _tray.ContextMenuStrip = menu;

        _alerts.Alert += (title, msg) =>
        {
            _alertFlashUntil = DateTime.Now.AddSeconds(15);
            _tray.ShowBalloonTip(5000, title, msg, WinForms.ToolTipIcon.Warning);
        };

        _monitor.Start();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => OnTick();
        _timer.Start();
    }

    private void OnTick()
    {
        if (_monitor.FatalError is { } err)
        {
            _monitor.FatalError = null;
            _timer.Stop();
            MessageBox.Show(
                "网络监控启动失败：" + err.Message +
                "\n\n请确认以管理员身份运行本程序（ETW 内核会话需要管理员权限）。",
                "NetSentry", MessageBoxButton.OK, MessageBoxImage.Error);
            ExitApp();
            return;
        }

        var (rows, totalUp, totalDown, dayUp, dayDown) = _agg.Tick();
        _alerts.Evaluate(rows, _timer.Interval.TotalSeconds);

        // 外网速率与主曲线同节奏采样，两条时间轴才能对齐
        _clash?.SampleRates(_timer.Interval.TotalSeconds);

        // 托盘图标与悬浮提示
        bool active = totalUp + totalDown > 10 * 1024;   // >10KB/s 视为活跃
        _tray.Icon = DateTime.Now < _alertFlashUntil ? _iconAlert
                   : active ? _iconActive : _iconIdle;
        _tray.Text = Truncate($"LENAKIDS-NetSentry  ↑{Fmt.Rate(totalUp)}  ↓{Fmt.Rate(totalDown)}", 127);

        _window?.UpdateData(rows, totalUp, totalDown, dayUp, dayDown, _alerts.ActiveAlerts);

        _ticks++;

        // 每分钟落盘一次当日统计
        if (_ticks % 60 == 0) _agg.SaveDay();

        // 启动约 8 秒后（JIT/初始化尘埃落定）修剪一次；之后窗口隐藏时每 5 分钟修剪
        bool hidden = _window is not { IsVisible: true };
        if (_ticks == 8 || (_ticks % 300 == 0 && hidden))
            MemoryTrim.Trim();
    }

    private void ToggleAutoStart()
    {
        bool enabled = StartupManager.IsEnabled();
        string? err = enabled ? StartupManager.Disable() : StartupManager.Enable();
        if (err != null)
        {
            _tray.ShowBalloonTip(4000, "开机自启动", err, WinForms.ToolTipIcon.Error);
            return;
        }
        _autoStartItem.Checked = !enabled;
        _tray.ShowBalloonTip(3000, "开机自启动",
            enabled ? "已取消开机自启动。"
                    : "已开启：下次开机将自动静默运行，无需手动打开、也不弹授权。",
            WinForms.ToolTipIcon.Info);
    }

    private void ShowDetails()
    {
        _window ??= new MainWindow(_cfg, _firewall, _agg, _clash);
        _window.Show();
        if (_window.WindowState == WindowState.Minimized)
            _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    private void ExitApp()
    {
        _timer?.Stop();
        _agg?.SaveDay();
        _clash?.Dispose();
        _monitor?.Dispose();
        if (_tray != null)
        {
            _tray.Visible = false;
            _tray.Dispose();
        }
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _monitor?.Dispose();
        base.OnExit(e);
    }

    private static void OpenPath(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch { /* 资源管理器打不开就算了 */ }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    /// <summary>画一个 16x16 的上/下箭头托盘图标。</summary>
    private static Icon MakeIcon(Color up, Color down)
    {
        using var bmp = new Bitmap(16, 16);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var upBrush = new SolidBrush(up);
        using var downBrush = new SolidBrush(down);
        g.FillPolygon(upBrush, new[] { new PointF(8, 0), new PointF(1, 7), new PointF(15, 7) });
        g.FillPolygon(downBrush, new[] { new PointF(1, 9), new PointF(15, 9), new PointF(8, 16) });
        return Icon.FromHandle(bmp.GetHicon());
    }
}
