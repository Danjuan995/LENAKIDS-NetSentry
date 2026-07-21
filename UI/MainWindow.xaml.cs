using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using NetSentry.Core;

namespace NetSentry.UI;

public partial class MainWindow : Window
{
    private readonly AppConfig _cfg;
    private readonly FirewallManager _fw;
    private readonly TrafficAggregator _agg;
    private readonly ClashMonitor? _clash;

    private readonly ObservableCollection<ProcessRow> _rows = new();
    private readonly Dictionary<string, ProcessRow> _byName = new(StringComparer.OrdinalIgnoreCase);
    private readonly ListCollectionView _view;

    /// <summary>曲线图当前显示的进程；null = 全部进程总计。</summary>
    private string? _chartTarget;

    public MainWindow(AppConfig cfg, FirewallManager fw, TrafficAggregator agg, ClashMonitor? clash = null)
    {
        _cfg = cfg;
        _fw = fw;
        _agg = agg;
        _clash = clash;
        InitializeComponent();

        _view = new ListCollectionView(_rows) { IsLiveSorting = true, IsLiveFiltering = true };
        foreach (var p in new[]
                 {
                     nameof(ProcessRow.IsBlocked), nameof(ProcessRow.IsAlerting),
                     nameof(ProcessRow.IsBlacklisted), nameof(ProcessRow.IsWhitelisted),
                 })
            _view.LiveFilteringProperties.Add(p);
        _view.Filter = FilterRow;
        ApplySort();
        List.ItemsSource = _view;

        // 历史排行的视图（排序+状态筛选，跨刷新保持）
        _histView = new ListCollectionView(_histRows) { Filter = HistFilterRow };
        ApplyHistSort();
        HistList.ItemsSource = _histView;

        // 表头排序箭头要等可视化树建好才能刷
        Loaded += (_, _) => Dispatcher.BeginInvoke(new Action(() =>
        {
            UpdateHeaderArrows();
            UpdateHistHeaderArrows();
        }), DispatcherPriority.Loaded);

        HistChart.BucketClicked += HistChart_BucketClicked;

        // WPF 右键默认不选中行，这里补上，右键菜单才能作用于目标进程
        List.PreviewMouseRightButtonDown += (_, e) =>
        {
            var d = e.OriginalSource as DependencyObject;
            while (d != null && d is not ListViewItem)
                d = System.Windows.Media.VisualTreeHelper.GetParent(d);
            if (d is ListViewItem item) item.IsSelected = true;
        };
    }

    // ================= 实时监控 =================

    public void UpdateData(List<ProcessStat> stats, double totalUp, double totalDown,
        long dayUp, long dayDown, HashSet<string> activeAlerts)
    {
        if (!IsVisible) return;

        TotalText.Text =
            $"今日累计  ↑ {Fmt.Bytes(dayUp)}   ↓ {Fmt.Bytes(dayDown)}      活动进程 {stats.Count}      " +
            $"已禁网 {_fw.Blocked.Count} 个";

        UpdateProxyBanner(stats);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in stats)
        {
            seen.Add(s.Name);
            if (!_byName.TryGetValue(s.Name, out var row))
            {
                row = new ProcessRow(s.Name);
                _byName[s.Name] = row;
                _rows.Add(row);
            }
            if (row.Path == null && s.Path != null)
            {
                row.Path = s.Path;
                row.Icon = IconCache.Get(s.Path);
            }
            row.Friendly = s.Friendly;
            row.UpBps = s.UpBps;
            row.DownBps = s.DownBps;
            row.DayUp = s.DayUp;
            row.DayDown = s.DayDown;
            row.LoopShare = s.LoopShare;
            if (_clash?.Get(s.Name) is { } split)
            {
                row.ProxyUp = split.ProxyUp;
                row.ProxyDown = split.ProxyDown;
                var (pUp, pDown) = _clash.RateFor(s.Name);
                row.ProxyUpBps = pUp;
                row.ProxyDownBps = pDown;
            }
            row.IsAlerting = activeAlerts.Contains(s.Name);
            RefreshRowState(row);
        }

        foreach (var name in _byName.Keys.Where(n => !seen.Contains(n)).ToList())
        {
            _rows.Remove(_byName[name]);
            _byName.Remove(name);
        }

        // 图例始终显示"此刻"的速率，并跟随全部/仅外网的切换
        string tag = _liveProxyOnly ? "外网" : "";
        if (_liveProxyOnly)
        {
            var (u, d) = _chartTarget == null
                ? (_clash?.ProxyUpBps ?? 0, _clash?.ProxyDownBps ?? 0)
                : (_clash?.RateFor(_chartTarget) ?? default);
            LegendUp.Text = $" {tag}上行 {Fmt.Rate(u)}";
            LegendDown.Text = $" {tag}下行 {Fmt.Rate(d)}";
        }
        else if (_chartTarget == null)
        {
            LegendUp.Text = $" 上行 {Fmt.Rate(totalUp)}";
            LegendDown.Text = $" 下行 {Fmt.Rate(totalDown)}";
        }
        else if (_byName.TryGetValue(_chartTarget, out var target))
        {
            LegendUp.Text = $" 上行 {Fmt.Rate(target.UpBps)}";
            LegendDown.Text = $" 下行 {Fmt.Rate(target.DownBps)}";
        }

        if (Tabs.SelectedIndex == 0) UpdateLiveChart(force: false);
    }

    // ================= 代理模式提示 =================

    private ProxyState? _proxyState;
    private DateTime _proxyStamp = DateTime.MinValue;

    /// <summary>显示当前代理工作方式，并说明总量为何排除了代理进程。</summary>
    private void UpdateProxyBanner(List<ProcessStat> stats)
    {
        // 代理模式不常变，30 秒探测一次即可
        if (_proxyState == null || DateTime.Now - _proxyStamp > TimeSpan.FromSeconds(30))
        {
            _proxyState = ProxyDetector.Detect();
            _proxyStamp = DateTime.Now;
        }

        // 当前有流量的代理进程
        var relays = stats
            .Where(s => _cfg.IsRelay(s.Name) && (s.DayUp > 0 || s.DayDown > 0))
            .OrderByDescending(s => s.DayUp + s.DayDown)
            .ToList();

        var text = $"网络方式：{_proxyState.Summary}";

        // 走节点（外网）/ 直连 的当日拆分——这是判断机场流量消耗的关键
        if (_clash is { Available: true })
        {
            var (pu, pd, du, dd) = _clash.Totals();
            text += $"　·　今日外网 ↑{Fmt.Bytes(pu)} ↓{Fmt.Bytes(pd)}" +
                    $"　直连 ↑{Fmt.Bytes(du)} ↓{Fmt.Bytes(dd)}";
        }
        else if (_cfg.EnableClashSplit)
        {
            text += "　·　" + ClashSetup.Status;
        }

        if (relays.Count > 0)
        {
            long ru = relays.Sum(r => r.DayUp), rd = relays.Sum(r => r.DayDown);
            text += $"　·　代理进程转发 ↑{Fmt.Bytes(ru)} ↓{Fmt.Bytes(rd)}（已从总量中排除）";
        }
        ProxyText.Text = text;
        ProxyText.ToolTip = _proxyState.Detail + "\n\n" + ClashSetup.Status;
    }

    // ================= 实时曲线（周期可调） =================

    /// <summary>当前曲线周期（分钟）。≤30 分钟走内存里的每秒采样，更长的走历史库。</summary>
    private int _livePeriodMinutes = 10;
    private DateTime _liveChartStamp = DateTime.MinValue;

    /// <summary>曲线是看全部流量还是只看外网（走代理节点）。</summary>
    private bool _liveProxyOnly;

    private void LiveScope_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        // 两个按钮互斥，点谁谁生效
        _liveProxyOnly = ReferenceEquals(sender, LiveScopeProxy);
        LiveScopeAll.IsChecked = !_liveProxyOnly;
        LiveScopeProxy.IsChecked = _liveProxyOnly;
        UpdateLiveChart(force: true);
    }

    private void LivePeriod_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        if (sender is RadioButton { Tag: string tag } && int.TryParse(tag, out var minutes))
        {
            _livePeriodMinutes = minutes;
            UpdateLiveChart(force: true);
        }
    }

    private void UpdateLiveChart(bool force)
    {
        if (_livePeriodMinutes <= 30)
        {
            // 秒级：直接用内存环形缓冲，每秒都能刷
            RingBuffer? buf = _liveProxyOnly
                ? (_chartTarget == null ? _clash?.RateBuffer : _clash?.GetBuffer(_chartTarget))
                : (_chartTarget == null ? _agg.TotalBuffer : _agg.GetBuffer(_chartTarget));
            if (buf == null)
            {
                LiveChart.SetSeries([], [], [], ValueMode.Rate, ChartStyle.Area, 1);
                LiveChartHint.Text = "每格 1 秒";
                return;
            }

            var (up, down) = buf.Snapshot();
            int want = _livePeriodMinutes * 60;

            // 始终按选定周期铺满时间轴：数据靠右对齐，还没采集到的左侧留白（补 0）。
            // 这样 10 分钟和 30 分钟的时间轴宽度必然不同——和任务管理器的实时网络图一致。
            var upFull = new double[want];
            var downFull = new double[want];
            int copy = Math.Min(up.Length, want);
            Array.Copy(up, up.Length - copy, upFull, want - copy, copy);
            Array.Copy(down, down.Length - copy, downFull, want - copy, copy);

            var now = DateTime.Now;
            var times = new DateTime[want];
            for (int i = 0; i < want; i++)
                times[i] = now.AddSeconds(-(want - 1 - i));

            LiveChart.SetSeries(times, upFull, downFull, ValueMode.Rate, ChartStyle.Area, 1);
            LiveChartHint.Text = "每格 1 秒";
            return;
        }

        // 长周期要读历史库，别每秒都读盘，15 秒刷一次足够
        if (!force && DateTime.Now - _liveChartStamp < TimeSpan.FromSeconds(15)) return;
        _liveChartStamp = DateTime.Now;

        var to = DateTime.Now;
        var from = to.AddMinutes(-_livePeriodMinutes);
        var gran = _livePeriodMinutes <= 1440 ? Gran.Minute : Gran.Hour;

        var raw = _liveProxyOnly
            ? HistoryQuery.GetProxy(_clash, _chartTarget, from, to, gran)
            : HistoryQuery.Get(_agg, _chartTarget, from, to, gran);
        var series = HistoryQuery.Resample(raw, 600);
        var t = series.Buckets.Select(b => b.Time).ToArray();
        // 每格总字节 ÷ 每格秒数 = 该格平均速率，和秒级视图的单位保持一致
        var u = series.Buckets.Select(b => b.Up / series.BucketSeconds).ToArray();
        var d = series.Buckets.Select(b => b.Down / series.BucketSeconds).ToArray();

        // 实时页最长也就 7 天（按小时），始终是连续时间，用面积折线
        LiveChart.SetSeries(t, u, d, ValueMode.Rate, ChartStyle.Area, series.BucketSeconds);
        LiveChartHint.Text = $"每格 {DescribeBucket(series.BucketSeconds)}（平均速率）";
    }

    private static string DescribeBucket(double seconds) => seconds switch
    {
        < 60 => $"{seconds:0} 秒",
        < 3600 => $"{seconds / 60:0} 分钟",
        < 86400 => $"{seconds / 3600:0} 小时",
        _ => $"{seconds / 86400:0} 天",
    };

    /// <summary>按当前禁网/黑白名单状态刷新一行的标记（预警状态由调用方先设好）。</summary>
    private void RefreshRowState(ProcessRow row)
    {
        row.IsBlocked = _fw.IsBlocked(row.Name);
        row.IsBlacklisted = _cfg.IsBlacklisted(row.Name);
        row.IsWhitelisted = _cfg.IsWhitelisted(row.Name);
        row.IsRelay = _cfg.IsRelay(row.Name);
        row.Flag = row.IsBlocked ? "🚫"
                 : row.IsAlerting ? "🔥"
                 : row.IsRelay ? "🔀"
                 : row.IsBlacklisted ? "⚠"
                 : row.IsWhitelisted ? "✅" : "";
    }

    // ================= 排序 =================

    private static readonly Dictionary<string, string> HeaderText = new()
    {
        [nameof(ProcessRow.NameDisplay)] = "进程（所属软件）",
        [nameof(ProcessRow.Flag)] = "状态",
        [nameof(ProcessRow.PathText)] = "走向",
        [nameof(ProcessRow.UpBps)] = "上行速率",
        [nameof(ProcessRow.DownBps)] = "下行速率",
        [nameof(ProcessRow.DayUp)] = "今日上行",
        [nameof(ProcessRow.DayDown)] = "今日下行",
        [nameof(ProcessRow.ProxyUp)] = "外网上行",
        [nameof(ProcessRow.ProxyDown)] = "外网下行",
        [nameof(ProcessRow.ProxyUpBps)] = "外网上行速率",
        [nameof(ProcessRow.ProxyDownBps)] = "外网下行速率",
    };

    private string _sortProp = nameof(ProcessRow.UpBps);
    private ListSortDirection _sortDir = ListSortDirection.Descending;

    private void ListHeader_Click(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not GridViewColumnHeader h || h.Tag is not string prop) return;

        if (_sortProp == prop)
            _sortDir = _sortDir == ListSortDirection.Descending
                ? ListSortDirection.Ascending : ListSortDirection.Descending;
        else
        {
            _sortProp = prop;
            // 文本列默认升序，数值列默认降序（先看流量最大的）
            _sortDir = prop is nameof(ProcessRow.NameDisplay) or nameof(ProcessRow.Flag)
                             or nameof(ProcessRow.PathText)
                ? ListSortDirection.Ascending : ListSortDirection.Descending;
        }
        ApplySort();
    }

    private void ApplySort()
    {
        _view.SortDescriptions.Clear();
        _view.SortDescriptions.Add(new SortDescription(_sortProp, _sortDir));
        _view.LiveSortingProperties.Clear();
        _view.LiveSortingProperties.Add(_sortProp);
        UpdateHeaderArrows();
    }

    private void UpdateHeaderArrows()
    {
        foreach (var h in FindVisualChildren<GridViewColumnHeader>(List))
        {
            if (h.Tag is not string prop || !HeaderText.TryGetValue(prop, out var text)) continue;
            h.Content = prop == _sortProp
                ? text + (_sortDir == ListSortDirection.Ascending ? "  ▲" : "  ▼")
                : text;
        }
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var deep in FindVisualChildren<T>(child)) yield return deep;
        }
    }

    // ================= 筛选 =================

    private bool FilterRow(object o)
    {
        if (o is not ProcessRow r) return false;
        bool fBlocked = FilterBlocked.IsChecked == true;
        bool fAlert = FilterAlerting.IsChecked == true;
        bool fBlack = FilterBlack.IsChecked == true;
        bool fWhite = FilterWhite.IsChecked == true;

        if (!fBlocked && !fAlert && !fBlack && !fWhite) return true;   // 一个都没选=全部显示
        return (fBlocked && r.IsBlocked)
            || (fAlert && r.IsAlerting)
            || (fBlack && r.IsBlacklisted)
            || (fWhite && r.IsWhitelisted);
    }

    private void Filter_Changed(object sender, RoutedEventArgs e)
    {
        _view.Refresh();
        bool any = FilterBlocked.IsChecked == true || FilterAlerting.IsChecked == true
                || FilterBlack.IsChecked == true || FilterWhite.IsChecked == true;
        FilterHint.Text = any
            ? $"（已筛选，显示 {_view.Count} 个进程）   再点一次取消"
            : "（不选=显示全部）   单击表头排序，拖表头分隔线调列宽";
    }

    private void List_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (List.SelectedItem is ProcessRow row)
        {
            _chartTarget = row.Name;
            ChartTitle.Text = row.NameDisplay;
            BackToTotalBtn.Visibility = Visibility.Visible;
            UpdateLiveChart(force: true);
        }
    }

    private void BackToTotal_Click(object sender, RoutedEventArgs e)
    {
        _chartTarget = null;
        ChartTitle.Text = "全部进程";
        BackToTotalBtn.Visibility = Visibility.Collapsed;
        List.SelectedItem = null;
        UpdateLiveChart(force: true);
    }

    // ================= 右键操作 =================

    /// <summary>禁网/结束会造成系统故障的关键进程。</summary>
    private static readonly HashSet<string> ProtectedProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "svchost", "csrss", "wininit", "winlogon",
        "services", "lsass", "smss", "dwm", "explorer",
    };

    private ProcessRow? SelectedRow => List.SelectedItem as ProcessRow;

    private void RowMenu_Opened(object sender, RoutedEventArgs e)
    {
        var row = SelectedRow;
        bool has = row != null;
        bool prot = has && ProtectedProcesses.Contains(row!.Name);
        bool blocked = has && _fw.IsBlocked(row!.Name);
        MenuBlock.IsEnabled = has && !prot && !blocked && row!.Path != null;
        MenuBlock.Header = prot ? "🚫 禁止联网（系统进程不可禁）"
                         : has && row!.Path == null ? "🚫 禁止联网（无法获取路径）" : "🚫 禁止联网";
        MenuUnblock.IsEnabled = blocked;
        bool black = has && _cfg.IsBlacklisted(row!.Name);
        MenuAddBlack.Visibility = black ? Visibility.Collapsed : Visibility.Visible;
        MenuRemoveBlack.Visibility = black ? Visibility.Visible : Visibility.Collapsed;
        MenuAddBlack.IsEnabled = has;
        MenuRemoveBlack.IsEnabled = has;
        bool white = has && _cfg.IsWhitelisted(row!.Name);
        MenuAddWhite.Visibility = white ? Visibility.Collapsed : Visibility.Visible;
        MenuRemoveWhite.Visibility = white ? Visibility.Visible : Visibility.Collapsed;
        MenuAddWhite.IsEnabled = has;
        MenuRemoveWhite.IsEnabled = has;
        MenuOpenDir.IsEnabled = has && row!.Path != null;
        MenuKill.IsEnabled = has && !prot;
    }

    private void MenuAddBlack_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedRow is not { } row) return;
        _cfg.AddBlacklist(row.Name);
        RefreshRowState(row);
    }

    private void MenuRemoveBlack_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedRow is not { } row) return;
        _cfg.RemoveBlacklist(row.Name);
        RefreshRowState(row);
    }

    private void MenuAddWhite_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedRow is not { } row) return;
        _cfg.AddWhitelist(row.Name);
        RefreshRowState(row);
    }

    private void MenuRemoveWhite_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedRow is not { } row) return;
        _cfg.RemoveWhitelist(row.Name);
        RefreshRowState(row);
    }

    private void MenuBlock_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedRow is not { Path: not null } row) return;
        string who = string.IsNullOrEmpty(row.Friendly) ? row.Name : $"{row.Name}（{row.Friendly}）";
        bool ok = ConfirmDialog.Ask(
            "禁止联网 · 二级确认",
            $"即将通过 Windows 防火墙封禁下面这个程序的联网（出站+入站）：\n\n{who}\n{row.Path}\n\n" +
            "封禁后该程序将完全无法联网，重启电脑仍然生效。可随时在「管控名单」里解除。",
            "我确认要禁止该程序联网",
            this);
        if (!ok) return;

        var err = _fw.Block(row.Name, row.Path);
        if (err != null)
            MessageBox.Show(err, "禁止联网失败", MessageBoxButton.OK, MessageBoxImage.Error);
        RefreshRowState(row);
    }

    private void MenuUnblock_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedRow is not { } row) return;
        var err = _fw.Unblock(row.Name);
        if (err != null)
            MessageBox.Show(err, "解除禁网失败", MessageBoxButton.OK, MessageBoxImage.Error);
        RefreshRowState(row);
    }

    private void MenuOpenDir_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedRow is not { Path: not null } row) return;
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{row.Path}\"") { UseShellExecute = true }); }
        catch { /* 忽略 */ }
    }

    private void MenuKill_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedRow is not { } row) return;
        var result = MessageBox.Show(
            $"结束进程 {row.Name} 的所有实例？未保存的数据可能丢失。",
            "结束进程", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (result != MessageBoxResult.Yes) return;

        int killed = 0;
        foreach (var p in Process.GetProcessesByName(row.Name))
        {
            try { p.Kill(entireProcessTree: true); killed++; }
            catch { /* 个别实例结束失败 */ }
        }
        if (killed == 0)
            MessageBox.Show("没有可结束的实例（进程可能已退出或受保护）。",
                "结束进程", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // ================= 历史统计 =================

    private sealed record HistRow(
        string Name, string Display, long Up, long Down, double SharePct,
        string UpText, string DownText, string UpShare,
        bool IsBlocked, bool IsBlacklisted, bool IsWhitelisted,
        long ProxyUp, long ProxyDown, string ProxyUpText, string ProxyDownText);

    /// <summary>历史图表/排行是看全部还是只看外网。</summary>
    private bool _histProxyOnly;

    private void HistScope_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        _histProxyOnly = ReferenceEquals(sender, HistScopeProxy);
        HistScopeAll.IsChecked = !_histProxyOnly;
        HistScopeProxy.IsChecked = _histProxyOnly;
        RefreshHistory();
    }

    private readonly ObservableCollection<HistRow> _histRows = new();
    private ListCollectionView _histView = null!;
    private string _histSortProp = nameof(HistRow.Up);
    private ListSortDirection _histSortDir = ListSortDirection.Descending;

    private static readonly Dictionary<string, string> HistHeaderText = new()
    {
        [nameof(HistRow.Display)] = "进程（所属软件）",
        [nameof(HistRow.Up)] = "区间上行",
        [nameof(HistRow.Down)] = "区间下行",
        [nameof(HistRow.SharePct)] = "占总上行",
        [nameof(HistRow.ProxyUp)] = "外网上行",
        [nameof(HistRow.ProxyDown)] = "外网下行",
    };

    private int _histRangeDays = 1;
    private Gran _histGran = Gran.Hour;
    private string? _histTarget;
    private DateTime _histFrom = DateTime.Today;
    private DateTime _histTo = DateTime.Now;
    private bool _histRelative = true;      // true=跟随"最近N天"，false=下钻后的固定区间
    private bool _histSuppress;             // 防止程序改单选框时反复触发刷新

    private void HistRange_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _histSuppress) return;
        if (sender is RadioButton { Tag: string tag } && int.TryParse(tag, out var days))
        {
            _histRangeDays = days;
            _histRelative = true;
            RefreshHistory();
        }
    }

    private void DateBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter) DateQuery_Click(sender, e);
    }

    private TextBox? _calTarget;
    private bool _calSuppress;

    private void PickFrom_Click(object sender, RoutedEventArgs e) => OpenCalendar(DateFrom);
    private void PickTo_Click(object sender, RoutedEventArgs e) => OpenCalendar(DateTo);

    private void OpenCalendar(TextBox target)
    {
        _calTarget = target;
        CalPopup.PlacementTarget = target;
        _calSuppress = true;   // 预置初始日期不应触发"用户选择"
        CalPicker.SelectedDate = TryParseDate(target.Text, out var d) ? d : DateTime.Today;
        CalPicker.DisplayDate = CalPicker.SelectedDate ?? DateTime.Today;
        _calSuppress = false;
        CalPopup.IsOpen = true;
    }

    private void Cal_SelectedDatesChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_calSuppress || _calTarget == null || CalPicker.SelectedDate is not { } d) return;
        _calTarget.Text = d.ToString("yyyy-MM-dd");
        CalPopup.IsOpen = false;
        // 起止都填了才自动查询，避免只点一个就跳
        if (TryParseDate(DateFrom.Text, out _) && TryParseDate(DateTo.Text, out _))
            DateQuery_Click(sender, e);
    }

    private void DateQuery_Click(object sender, RoutedEventArgs e)
    {
        if (!TryParseDate(DateFrom.Text, out var from))
        {
            MessageBox.Show("起始日期看不懂，请按 2026-07-01 或 7-1 这样填。",
                "日期筛选", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!TryParseDate(DateTo.Text, out var to))
        {
            MessageBox.Show("结束日期看不懂，请按 2026-07-15 或 7-15 这样填。",
                "日期筛选", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (to < from) (from, to) = (to, from);

        _histFrom = from.Date;
        _histTo = to.Date.AddDays(1);            // 结束日期含当天
        if (_histTo > DateTime.Now) _histTo = DateTime.Now;
        _histRelative = false;

        // 自定义区间生效后，快捷范围按钮不该再显示为选中
        _histSuppress = true;
        R1d.IsChecked = R2d.IsChecked = R7d.IsChecked = R30d.IsChecked = R90d.IsChecked = false;
        _histSuppress = false;

        RefreshHistory();
    }

    /// <summary>接受 2026-07-01 / 2026.7.1 / 7-1 / 7月1日 等写法，只写月日按当年算。</summary>
    private static bool TryParseDate(string? text, out DateTime date)
    {
        date = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = text.Trim().Replace('.', '-').Replace('/', '-')
                    .Replace("年", "-").Replace("月", "-").Replace("日", "");
        s = s.TrimEnd('-');

        if (DateTime.TryParse(s, CultureInfo.CurrentCulture, DateTimeStyles.None, out date)) return true;

        var parts = s.Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2 && int.TryParse(parts[0], out var m) && int.TryParse(parts[1], out var d))
        {
            try
            {
                date = new DateTime(DateTime.Today.Year, m, d);
                return true;
            }
            catch { return false; }
        }
        return false;
    }

    private void HistGran_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _histSuppress) return;
        if (sender is RadioButton { Tag: string tag } && Enum.TryParse<Gran>(tag, out var g))
        {
            _histGran = g;
            RefreshHistory();
        }
    }

    private void HistList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (HistList.SelectedItem is not HistRow row) return;
        _histTarget = row.Name;
        RefreshHistory();
    }

    private void HistClearTarget_Click(object sender, RoutedEventArgs e)
    {
        _histTarget = null;
        HistList.SelectedItem = null;
        RefreshHistory();
    }

    /// <summary>单击图表某一格：按天→下钻到那一天(按小时)，按小时→下钻到那一小时(按分钟)。</summary>
    private void HistChart_BucketClicked(DateTime time)
    {
        switch (_histGran)
        {
            case Gran.Day:
                _histFrom = time.Date;
                _histTo = time.Date.AddDays(1);
                _histGran = Gran.Hour;
                break;
            case Gran.Hour:
                _histFrom = new DateTime(time.Year, time.Month, time.Day, time.Hour, 0, 0);
                _histTo = _histFrom.AddHours(1);
                _histGran = Gran.Minute;
                break;
            default:
                return;   // 已经是最细粒度
        }
        _histRelative = false;
        SyncGranRadio();
        RefreshHistory();
    }

    private void SyncGranRadio()
    {
        _histSuppress = true;
        GMin.IsChecked = _histGran == Gran.Minute;
        GHour.IsChecked = _histGran == Gran.Hour;
        GDay.IsChecked = _histGran == Gran.Day;
        _histSuppress = false;
    }

    private void RefreshHistory()
    {
        _agg.SaveDay();   // 先把当天数据落盘，历史视图才是最新的

        if (_histRelative)
        {
            _histFrom = DateTime.Today.AddDays(-(_histRangeDays - 1));
            _histTo = DateTime.Now;
        }

        // 自定义日期框留空时给个当前区间做样例，用户改哪个填哪个
        if (string.IsNullOrWhiteSpace(DateFrom.Text)) DateFrom.Text = _histFrom.ToString("yyyy-MM-dd");
        if (string.IsNullOrWhiteSpace(DateTo.Text)) DateTo.Text = _histTo.ToString("yyyy-MM-dd");

        var span = _histTo - _histFrom;
        var gran = _histGran;
        string extraHint = "";

        // 范围太大时分钟级点数爆炸且多半已过保留期，自动退回小时
        if (gran == Gran.Minute && span > TimeSpan.FromDays(7))
        {
            gran = Gran.Hour;
            _histGran = gran;
            SyncGranRadio();
            extraHint = "（范围过大，已改按小时）";
        }
        else if (gran == Gran.Minute && _histFrom < DateTime.Today.AddDays(-_cfg.MinuteRetentionDays))
        {
            extraHint = $"（分钟级只保留 {_cfg.MinuteRetentionDays} 天，更早请按小时看）";
        }

        // 主图表：区间内的流量分布，Y 轴是每格的总流量
        var rawSeries = _histProxyOnly
            ? HistoryQuery.GetProxy(_clash, _histTarget, _histFrom, _histTo, gran)
            : HistoryQuery.Get(_agg, _histTarget, _histFrom, _histTo, gran);
        var series = HistoryQuery.Resample(rawSeries, 600);

        // 天及以上用柱状（离散），小时以内用面积折线（连续）
        var style = series.BucketSeconds >= 86400 ? ChartStyle.Bars : ChartStyle.Area;
        HistChart.SetSeries(
            series.Buckets.Select(b => b.Time).ToArray(),
            series.Buckets.Select(b => (double)b.Up).ToArray(),
            series.Buckets.Select(b => (double)b.Down).ToArray(),
            ValueMode.Bytes, style, series.BucketSeconds);

        string who = _histTarget == null ? "全部进程" : _histTarget;
        string scope = _histProxyOnly ? "【仅外网】" : "";
        HistChartTitle.Text =
            $"{scope}{who} · {_histFrom:M-d HH:mm} ~ {_histTo:M-d HH:mm} · 每格 {DescribeBucket(series.BucketSeconds)}{extraHint}";

        HistTargetText.Text = _histTarget == null ? "当前：全部进程" : $"当前：{_histTarget}";
        HistClearTarget.Visibility = _histTarget == null ? Visibility.Collapsed : Visibility.Visible;
        HistChartHint.Text = gran == Gran.Minute
            ? "橙=上行  蓝=下行   已是最细粒度"
            : "橙=上行  蓝=下行   单击图表某一格可下钻";

        // 排行榜：区间内各进程的总流量
        var totals = HistoryQuery.TopProcesses(_agg, _histFrom, _histTo);
        long sumUp = totals.Sum(p => p.Up);
        var selected = _histTarget;

        var proxyTotals = HistoryQuery.ProxyTotals(_clash, _histFrom, _histTo);

        HistList.SelectionChanged -= HistList_SelectionChanged;
        _histRows.Clear();
        foreach (var p in totals)
        {
            var friendly = FriendlyName.Resolve(p.Name, 0, null);
            proxyTotals.TryGetValue(p.Name, out var pa);
            long pUp = pa?[0] ?? 0, pDown = pa?[1] ?? 0;
            _histRows.Add(new HistRow(
                p.Name,
                string.IsNullOrEmpty(friendly) ? p.Name : $"{p.Name}（{friendly}）",
                p.Up, p.Down,
                sumUp > 0 ? p.Up * 100.0 / sumUp : 0,
                Fmt.Bytes(p.Up),
                Fmt.Bytes(p.Down),
                sumUp > 0 ? $"{p.Up * 100.0 / sumUp:0.#}%" : "-",
                _fw.IsBlocked(p.Name), _cfg.IsBlacklisted(p.Name), _cfg.IsWhitelisted(p.Name),
                pUp, pDown,
                pUp > 0 ? Fmt.Bytes(pUp) : "",
                pDown > 0 ? Fmt.Bytes(pDown) : ""));
        }
        _histView.Refresh();
        if (selected != null)
            HistList.SelectedItem = _histRows
                .FirstOrDefault(r => r.Name.Equals(selected, StringComparison.OrdinalIgnoreCase));
        HistList.SelectionChanged += HistList_SelectionChanged;
        UpdateHistFilterHint();
    }

    // —— 历史排行：排序 ——

    private void HistHeader_Click(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not GridViewColumnHeader h || h.Tag is not string prop) return;
        if (_histSortProp == prop)
            _histSortDir = _histSortDir == ListSortDirection.Descending
                ? ListSortDirection.Ascending : ListSortDirection.Descending;
        else
        {
            _histSortProp = prop;
            _histSortDir = prop == nameof(HistRow.Display)
                ? ListSortDirection.Ascending : ListSortDirection.Descending;
        }
        ApplyHistSort();
    }

    private void ApplyHistSort()
    {
        _histView.SortDescriptions.Clear();
        _histView.SortDescriptions.Add(new SortDescription(_histSortProp, _histSortDir));
        UpdateHistHeaderArrows();
    }

    private void UpdateHistHeaderArrows()
    {
        foreach (var h in FindVisualChildren<GridViewColumnHeader>(HistList))
        {
            if (h.Tag is not string prop || !HistHeaderText.TryGetValue(prop, out var text)) continue;
            h.Content = prop == _histSortProp
                ? text + (_histSortDir == ListSortDirection.Ascending ? "  ▲" : "  ▼")
                : text;
        }
    }

    // —— 历史排行：状态筛选 ——

    private bool HistFilterRow(object o)
    {
        if (o is not HistRow r) return false;
        bool fBlocked = HFilterBlocked.IsChecked == true;
        bool fBlack = HFilterBlack.IsChecked == true;
        bool fWhite = HFilterWhite.IsChecked == true;
        if (!fBlocked && !fBlack && !fWhite) return true;
        return (fBlocked && r.IsBlocked) || (fBlack && r.IsBlacklisted) || (fWhite && r.IsWhitelisted);
    }

    private void HistFilter_Changed(object sender, RoutedEventArgs e)
    {
        _histView.Refresh();
        UpdateHistFilterHint();
    }

    private void UpdateHistFilterHint()
    {
        bool any = HFilterBlocked.IsChecked == true || HFilterBlack.IsChecked == true || HFilterWhite.IsChecked == true;
        HistFilterHint.Text = any
            ? $"（已筛选，显示 {_histView.Count} 个进程）   再点一次取消"
            : "（不选=显示全部）   单击表头排序，单击某行只看该软件历史";
    }

    private void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, Tabs)) return;
        switch (Tabs.SelectedIndex)
        {
            case 1: RefreshHistory(); break;
            case 2: RefreshManagement(); break;
            case 3: LoadAlerts(); break;
        }
    }

    // ================= 管控名单 =================

    private sealed record ManagedItem(string Name, string Display);

    private static ManagedItem MakeItem(string name, string? path)
    {
        var friendly = FriendlyName.Resolve(name, 0, path);
        return new ManagedItem(name, string.IsNullOrEmpty(friendly) ? name : $"{name}（{friendly}）");
    }

    private void RefreshManagement()
    {
        BlockedList.DisplayMemberPath = "Display";
        BlockedList.ItemsSource = _fw.Blocked
            .Select(kv => MakeItem(kv.Key, kv.Value))
            .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        BlacklistBox.DisplayMemberPath = "Display";
        BlacklistBox.ItemsSource = _cfg.BlacklistProcesses
            .Select(n => MakeItem(n, null))
            .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        WhitelistBox.DisplayMemberPath = "Display";
        WhitelistBox.ItemsSource = _cfg.WhitelistProcesses
            .Select(n => MakeItem(n, null))
            .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private void UnblockSelected_Click(object sender, RoutedEventArgs e)
    {
        if (BlockedList.SelectedItem is not ManagedItem item) return;
        var err = _fw.Unblock(item.Name);
        if (err != null)
            MessageBox.Show(err, "解除禁网失败", MessageBoxButton.OK, MessageBoxImage.Error);
        if (_byName.TryGetValue(item.Name, out var row)) row.Flag = "";
        RefreshManagement();
    }

    private void UnblockAll_Click(object sender, RoutedEventArgs e)
    {
        if (_fw.Blocked.Count == 0) return;
        if (MessageBox.Show($"解除全部 {_fw.Blocked.Count} 个禁网程序？",
                "全部解除", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        foreach (var name in _fw.Blocked.Keys.ToList())
        {
            _fw.Unblock(name);
            if (_byName.TryGetValue(name, out var row)) row.Flag = "";
        }
        RefreshManagement();
    }

    private void AddBlacklist_Click(object sender, RoutedEventArgs e)
    {
        var name = BlacklistInput.Text.Trim();
        if (string.IsNullOrEmpty(name)) return;
        _cfg.AddBlacklist(name);
        BlacklistInput.Clear();
        RefreshManagement();
    }

    private void RemoveBlacklist_Click(object sender, RoutedEventArgs e)
    {
        if (BlacklistBox.SelectedItem is not ManagedItem item) return;
        _cfg.RemoveBlacklist(item.Name);
        RefreshManagement();
    }

    private void AddWhitelist_Click(object sender, RoutedEventArgs e)
    {
        var name = WhitelistInput.Text.Trim();
        if (string.IsNullOrEmpty(name)) return;
        _cfg.AddWhitelist(name);
        WhitelistInput.Clear();
        RefreshManagement();
    }

    private void RemoveWhitelist_Click(object sender, RoutedEventArgs e)
    {
        if (WhitelistBox.SelectedItem is not ManagedItem item) return;
        _cfg.RemoveWhitelist(item.Name);
        RefreshManagement();
    }

    // ================= 预警记录 =================

    private static string AlertLogPath => Path.Combine(AppConfig.DataDir, "alerts.log");

    private void LoadAlerts()
    {
        try
        {
            if (File.Exists(AlertLogPath))
            {
                var lines = File.ReadAllLines(AlertLogPath);
                AlertList.ItemsSource = lines.Reverse().Take(500).ToList();
                return;
            }
        }
        catch { /* 读取失败按无记录处理 */ }
        AlertList.ItemsSource = new List<string> { "（暂无预警记录）" };
    }

    private void AlertRefresh_Click(object sender, RoutedEventArgs e) => LoadAlerts();

    private void AlertOpen_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(AlertLogPath) { UseShellExecute = true }); }
        catch { /* 无文件或无关联程序 */ }
    }

    private void AlertClear_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("清空全部预警记录？", "清空", MessageBoxButton.YesNo, MessageBoxImage.Question)
            != MessageBoxResult.Yes) return;
        try { File.WriteAllText(AlertLogPath, ""); } catch { /* 忽略 */ }
        LoadAlerts();
    }

    // ================= 窗口行为 =================

    /// <summary>关闭窗口只隐藏到托盘，程序继续监控。</summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        e.Cancel = true;
        Hide();
        // 窗口隐藏后，界面渲染占用的内存可以还给系统
        Dispatcher.BeginInvoke(new Action(() => Core.MemoryTrim.Trim()), DispatcherPriority.Background);
    }

    /// <summary>深色标题栏（Windows 10 1809+）。</summary>
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        int on = 1;
        _ = DwmSetWindowAttribute(handle, 20, ref on, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
}
