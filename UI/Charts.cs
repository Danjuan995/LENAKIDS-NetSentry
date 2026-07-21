using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using NetSentry.Core;

namespace NetSentry.UI;

/// <summary>图表配色（深色主题，上行橙/下行蓝为色盲安全组合）。</summary>
public static class ChartPalette
{
    public static readonly Color Up = Color.FromRgb(0xd9, 0x59, 0x26);     // 上行 橙
    public static readonly Color Down = Color.FromRgb(0x39, 0x87, 0xe5);   // 下行 蓝
    public static readonly Brush UpBrush = Frozen(new SolidColorBrush(Up));
    public static readonly Brush DownBrush = Frozen(new SolidColorBrush(Down));
    public static readonly Brush UpFill = Frozen(new SolidColorBrush(Color.FromArgb(60, 0xd9, 0x59, 0x26)));
    public static readonly Brush DownFill = Frozen(new SolidColorBrush(Color.FromArgb(60, 0x39, 0x87, 0xe5)));
    public static readonly Brush Grid = Frozen(new SolidColorBrush(Color.FromRgb(0x2c, 0x2c, 0x2a)));
    public static readonly Brush Baseline = Frozen(new SolidColorBrush(Color.FromRgb(0x38, 0x38, 0x35)));
    public static readonly Brush Muted = Frozen(new SolidColorBrush(Color.FromRgb(0x89, 0x87, 0x81)));
    public static readonly Brush Ink = Frozen(new SolidColorBrush(Color.FromRgb(0xc3, 0xc2, 0xb7)));
    public static readonly Brush Tooltip = Frozen(new SolidColorBrush(Color.FromArgb(235, 0x1a, 0x1a, 0x19)));
    public static readonly Typeface Font = new("Segoe UI");

    private static Brush Frozen(SolidColorBrush b) { b.Freeze(); return b; }

    /// <summary>把最大值向上取整到 1/2/5×10^n，让轴刻度好读。</summary>
    public static double NiceMax(double v)
    {
        if (v <= 0) return 1;
        double mag = Math.Pow(10, Math.Floor(Math.Log10(v)));
        double n = v / mag;
        double nice = n <= 1 ? 1 : n <= 2 ? 2 : n <= 5 ? 5 : 10;
        return nice * mag;
    }
}

/// <summary>Y 轴数值含义：速率（B/s）或总量（字节）。</summary>
public enum ValueMode { Rate, Bytes }

/// <summary>
/// 画法。连续时间（秒/分/小时）用面积折线，离散的天/月用柱状——
/// 和 GlassWire、任务管理器这类软件的习惯一致。
/// </summary>
public enum ChartStyle { Area, Bars }

/// <summary>
/// 时间序列图：带时间轴、横向网格、右侧刻度、鼠标十字读数。
/// 数据点少时画分组柱状（便于逐格对比），点多时画面积曲线。
/// 单击某一格会抛出 BucketClicked，用于下钻到更细的时间粒度。
/// </summary>
public sealed class LineAreaChart : FrameworkElement
{
    private DateTime[] _times = Array.Empty<DateTime>();
    private double[] _up = Array.Empty<double>();
    private double[] _down = Array.Empty<double>();
    private ValueMode _mode = ValueMode.Rate;
    private ChartStyle _style = ChartStyle.Area;
    private double _bucketSeconds = 1;
    private Point? _mouse;

    /// <summary>单击某个时间格（用于下钻查看更细粒度）。</summary>
    public event Action<DateTime>? BucketClicked;

    public LineAreaChart()
    {
        ClipToBounds = true;
        MouseMove += (_, e) => { _mouse = e.GetPosition(this); InvalidateVisual(); };
        MouseLeave += (_, _) => { _mouse = null; InvalidateVisual(); };
        MouseLeftButtonUp += OnClick;
    }

    /// <param name="bucketSeconds">每格代表多少秒，决定时间显示到秒/分/小时/天。</param>
    public void SetSeries(DateTime[] times, double[] up, double[] down,
        ValueMode mode, ChartStyle style, double bucketSeconds)
    {
        _times = times;
        _up = up;
        _down = down;
        _mode = mode;
        _style = style;
        _bucketSeconds = Math.Max(1, bucketSeconds);
        InvalidateVisual();
    }

    /// <summary>悬停读数的时间：精度跟着每格代表的时长走。</summary>
    private string TooltipTime(DateTime t)
    {
        bool multiDay = _times.Length > 1 && (_times[^1] - _times[0]).TotalDays >= 1;
        if (_bucketSeconds >= 86400) return t.ToString("yyyy年M月d日", CultureInfo.CurrentUICulture);

        string clock = _bucketSeconds < 60 ? t.ToString("HH:mm:ss")
                     : _bucketSeconds < 3600 ? t.ToString("HH:mm")
                     : t.ToString("HH:00");
        return multiDay ? $"{t:M月d日} {clock}" : clock;
    }

    private string AxisLabel(DateTime t, TimeSpan span)
    {
        if (span.TotalDays >= 2) return t.ToString("M-d");
        if (span.TotalDays >= 1) return t.ToString("M-d HH:mm");
        if (_bucketSeconds < 60) return t.ToString("HH:mm:ss");
        return t.ToString("HH:mm");
    }

    private void OnClick(object sender, MouseButtonEventArgs e)
    {
        if (_times.Length == 0) return;
        var plot = PlotRect();
        var p = e.GetPosition(this);
        if (!plot.Contains(p)) return;
        int idx = IndexAt(p.X, plot);
        if (idx >= 0 && idx < _times.Length) BucketClicked?.Invoke(_times[idx]);
    }

    private Rect PlotRect()
    {
        const double right = 66, bottom = 18, top = 6;
        return new Rect(0, top,
            Math.Max(1, ActualWidth - right),
            Math.Max(1, ActualHeight - top - bottom));
    }

    private int IndexAt(double x, Rect plot)
    {
        int n = _times.Length;
        if (n == 0) return -1;
        if (n == 1) return 0;
        double slot = plot.Width / n;
        return Math.Clamp((int)((x - plot.Left) / slot), 0, n - 1);
    }

    private string FormatValue(double v) =>
        _mode == ValueMode.Rate ? Fmt.Rate(v) : Fmt.Bytes(v);

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 60 || h < 40) return;

        var plot = PlotRect();
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));   // 保证能收到鼠标事件

        int n = _times.Length;
        if (n == 0)
        {
            DrawText(dc, "暂无数据", plot.Left + 8, plot.Top + plot.Height / 2 - 8, ChartPalette.Muted, 12);
            return;
        }

        // Y 轴上限：速率模式给个 10KB/s 的地板，免得没流量时曲线贴顶
        double max = _mode == ValueMode.Rate ? 10 * 1024 : 1;
        foreach (var v in _up) max = Math.Max(max, v);
        foreach (var v in _down) max = Math.Max(max, v);
        max = ChartPalette.NiceMax(max * 1.05);

        // 网格 + 右侧刻度
        var gridPen = new Pen(ChartPalette.Grid, 1);
        var basePen = new Pen(ChartPalette.Baseline, 1);
        for (int i = 0; i <= 4; i++)
        {
            double y = plot.Top + plot.Height * i / 4;
            dc.DrawLine(i == 4 ? basePen : gridPen, new Point(plot.Left, y), new Point(plot.Right, y));
            DrawText(dc, FormatValue(max * (4 - i) / 4), plot.Right + 6, y - 7, ChartPalette.Muted, 10);
        }

        DrawTimeAxis(dc, plot, n);

        if (_style == ChartStyle.Bars) DrawBars(dc, plot, max, n);
        else DrawArea(dc, plot, max, n);

        DrawCrosshair(dc, plot, n);
    }

    private void DrawTimeAxis(DrawingContext dc, Rect plot, int n)
    {
        var span = _times[^1] - _times[0];

        int ticks = Math.Min(6, n);
        for (int i = 0; i < ticks; i++)
        {
            int idx = ticks == 1 ? 0 : (int)Math.Round(i * (n - 1.0) / (ticks - 1));
            double x = plot.Left + plot.Width * (idx + 0.5) / n;
            var ft = Format(AxisLabel(_times[idx], span), ChartPalette.Muted, 10);
            double lx = Math.Clamp(x - ft.Width / 2, plot.Left, plot.Right - ft.Width);
            dc.DrawText(ft, new Point(lx, plot.Bottom + 3));
        }
    }

    private void DrawBars(DrawingContext dc, Rect plot, double max, int n)
    {
        double slot = plot.Width / n;
        double barW = Math.Max(2, Math.Min(14, (slot - 4) / 2 - 1));
        for (int i = 0; i < n; i++)
        {
            double cx = plot.Left + slot * (i + 0.5);
            DrawBar(dc, cx - barW - 1, _up[i], plot, max, barW, ChartPalette.UpBrush);
            DrawBar(dc, cx + 1, _down[i], plot, max, barW, ChartPalette.DownBrush);
        }
    }

    private static void DrawBar(DrawingContext dc, double x, double v, Rect plot, double max, double barW, Brush brush)
    {
        if (v <= 0) return;
        double bh = Math.Max(0.5, Math.Min(1, v / max) * plot.Height);   // 有值就至少画出一线
        dc.DrawRoundedRectangle(brush, null, new Rect(x, plot.Bottom - bh, barW, bh), 2, 2);
    }

    private void DrawArea(DrawingContext dc, Rect plot, double max, int n)
    {
        DrawSeries(dc, _down, plot, max, n, ChartPalette.DownFill, ChartPalette.DownBrush);
        DrawSeries(dc, _up, plot, max, n, ChartPalette.UpFill, ChartPalette.UpBrush);
    }

    private void DrawSeries(DrawingContext dc, double[] data, Rect plot, double max, int n, Brush fill, Brush stroke)
    {
        double X(int i) => plot.Left + plot.Width * (i + 0.5) / n;
        double Y(double v) => plot.Bottom - Math.Min(1, v / max) * plot.Height;

        var area = new StreamGeometry();
        using (var ctx = area.Open())
        {
            ctx.BeginFigure(new Point(X(0), plot.Bottom), true, true);
            for (int i = 0; i < n; i++) ctx.LineTo(new Point(X(i), Y(data[i])), true, false);
            ctx.LineTo(new Point(X(n - 1), plot.Bottom), true, false);
        }
        area.Freeze();
        dc.DrawGeometry(fill, null, area);

        var line = new StreamGeometry();
        using (var ctx = line.Open())
        {
            ctx.BeginFigure(new Point(X(0), Y(data[0])), false, false);
            for (int i = 1; i < n; i++) ctx.LineTo(new Point(X(i), Y(data[i])), true, true);
        }
        line.Freeze();
        dc.DrawGeometry(null, new Pen(stroke, 1.6) { LineJoin = PenLineJoin.Round }, line);
    }

    private void DrawCrosshair(DrawingContext dc, Rect plot, int n)
    {
        if (_mouse is not { } m || !plot.Contains(m)) return;
        int idx = IndexAt(m.X, plot);
        if (idx < 0) return;

        double x = plot.Left + plot.Width * (idx + 0.5) / n;
        dc.DrawLine(new Pen(ChartPalette.Muted, 1), new Point(x, plot.Top), new Point(x, plot.Bottom));

        string text = $"{TooltipTime(_times[idx])}   " +
                      $"↑ {FormatValue(_up[idx])}   ↓ {FormatValue(_down[idx])}";

        var ft = Format(text, ChartPalette.Ink, 11);
        double bx = Math.Clamp(x + 8, plot.Left + 4, Math.Max(plot.Left + 4, plot.Right - ft.Width - 4));
        dc.DrawRoundedRectangle(ChartPalette.Tooltip, null,
            new Rect(bx - 5, plot.Top + 2, ft.Width + 10, ft.Height + 4), 3, 3);
        dc.DrawText(ft, new Point(bx, plot.Top + 4));
    }

    private void DrawText(DrawingContext dc, string s, double x, double y, Brush brush, double size) =>
        dc.DrawText(Format(s, brush, size), new Point(x, y));

    private FormattedText Format(string s, Brush brush, double size) =>
        new(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            ChartPalette.Font, size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
}
