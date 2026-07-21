using System.ComponentModel;
using System.Windows.Media;
using NetSentry.Core;

namespace NetSentry.UI;

/// <summary>详情列表中的一行（按进程名聚合），支持实时排序刷新。</summary>
public sealed class ProcessRow : INotifyPropertyChanged
{
    public ProcessRow(string name) => Name = name;

    public string Name { get; }

    private string? _friendly;
    /// <summary>自动识别的所属软件（中文备注）。</summary>
    public string? Friendly
    {
        get => _friendly;
        set { if (_friendly != value) { _friendly = value; Notify(nameof(Friendly)); Notify(nameof(NameDisplay)); } }
    }

    /// <summary>列表显示："进程名（软件名）"，识别不出时只显示进程名。</summary>
    public string NameDisplay => string.IsNullOrEmpty(_friendly) ? Name : $"{Name}（{_friendly}）";

    /// <summary>exe 路径（禁网/打开位置用），受保护进程可能为 null。</summary>
    public string? Path { get; set; }

    private ImageSource? _icon;
    public ImageSource? Icon
    {
        get => _icon;
        set { if (!ReferenceEquals(_icon, value)) { _icon = value; Notify(nameof(Icon)); } }
    }

    private double _upBps;
    public double UpBps
    {
        get => _upBps;
        set { if (Math.Abs(_upBps - value) > 0.5) { _upBps = value; Notify(nameof(UpBps)); Notify(nameof(UpRateText)); } }
    }

    private double _downBps;
    public double DownBps
    {
        get => _downBps;
        set { if (Math.Abs(_downBps - value) > 0.5) { _downBps = value; Notify(nameof(DownRateText)); } }
    }

    private long _dayUp;
    public long DayUp
    {
        get => _dayUp;
        set { if (_dayUp != value) { _dayUp = value; Notify(nameof(DayUpText)); } }
    }

    private long _dayDown;
    public long DayDown
    {
        get => _dayDown;
        set { if (_dayDown != value) { _dayDown = value; Notify(nameof(DayDownText)); } }
    }

    private string _flag = "";
    /// <summary>状态标记：🚫已禁网 / 🔥预警中 / ⚠黑名单 / ✅白名单。</summary>
    public string Flag
    {
        get => _flag;
        set { if (_flag != value) { _flag = value; Notify(nameof(Flag)); } }
    }

    // 下面四个状态供底部筛选按钮使用（实时筛选依赖它们的变更通知）

    private bool _isBlocked;
    public bool IsBlocked
    {
        get => _isBlocked;
        set { if (_isBlocked != value) { _isBlocked = value; Notify(nameof(IsBlocked)); } }
    }

    private bool _isAlerting;
    public bool IsAlerting
    {
        get => _isAlerting;
        set { if (_isAlerting != value) { _isAlerting = value; Notify(nameof(IsAlerting)); } }
    }

    private bool _isBlacklisted;
    public bool IsBlacklisted
    {
        get => _isBlacklisted;
        set { if (_isBlacklisted != value) { _isBlacklisted = value; Notify(nameof(IsBlacklisted)); } }
    }

    private bool _isWhitelisted;
    public bool IsWhitelisted
    {
        get => _isWhitelisted;
        set { if (_isWhitelisted != value) { _isWhitelisted = value; Notify(nameof(IsWhitelisted)); } }
    }

    private bool _isRelay;
    /// <summary>代理/转发类进程：流量是其它应用的副本，不计入总量。</summary>
    public bool IsRelay
    {
        get => _isRelay;
        set { if (_isRelay != value) { _isRelay = value; Notify(nameof(IsRelay)); } }
    }

    private double _loopShare;
    /// <summary>走本机回环（连本地代理端口）的流量占比。</summary>
    public double LoopShare
    {
        get => _loopShare;
        set { if (Math.Abs(_loopShare - value) > 0.02) { _loopShare = value; Notify(nameof(PathText)); } }
    }

    /// <summary>该进程流量的走向：经本地代理 / 直连外网。</summary>
    public string PathText => _isRelay ? "转发" : _loopShare > 0.6 ? "经代理" : "";

    private long _proxyUp;
    /// <summary>今日走代理节点（消耗外网/机场流量）的上行。</summary>
    public long ProxyUp
    {
        get => _proxyUp;
        set { if (_proxyUp != value) { _proxyUp = value; Notify(nameof(ProxyUp)); Notify(nameof(ProxyUpText)); } }
    }

    private long _proxyDown;
    public long ProxyDown
    {
        get => _proxyDown;
        set { if (_proxyDown != value) { _proxyDown = value; Notify(nameof(ProxyDown)); Notify(nameof(ProxyDownText)); } }
    }

    public string ProxyUpText => _proxyUp > 0 ? Fmt.Bytes(_proxyUp) : "";
    public string ProxyDownText => _proxyDown > 0 ? Fmt.Bytes(_proxyDown) : "";

    private double _proxyUpBps;
    /// <summary>当前走代理节点的上行速率。</summary>
    public double ProxyUpBps
    {
        get => _proxyUpBps;
        set { if (Math.Abs(_proxyUpBps - value) > 0.5) { _proxyUpBps = value; Notify(nameof(ProxyUpBps)); Notify(nameof(ProxyUpRateText)); } }
    }

    private double _proxyDownBps;
    public double ProxyDownBps
    {
        get => _proxyDownBps;
        set { if (Math.Abs(_proxyDownBps - value) > 0.5) { _proxyDownBps = value; Notify(nameof(ProxyDownBps)); Notify(nameof(ProxyDownRateText)); } }
    }

    public string ProxyUpRateText => _proxyUpBps > 0 ? Fmt.Rate(_proxyUpBps) : "";
    public string ProxyDownRateText => _proxyDownBps > 0 ? Fmt.Rate(_proxyDownBps) : "";

    public string UpRateText => Fmt.Rate(_upBps);
    public string DownRateText => Fmt.Rate(_downBps);
    public string DayUpText => Fmt.Bytes(_dayUp);
    public string DayDownText => Fmt.Bytes(_dayDown);

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Notify(string prop) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
}
