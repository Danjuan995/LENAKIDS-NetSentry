using System.Collections.Concurrent;
using System.Diagnostics;

namespace NetSentry.Core;

/// <summary>某进程（按进程名聚合）在一次采样中的统计结果。</summary>
/// <param name="LoopShare">本次采样中走本机回环（即连本地代理端口）的流量占比 0~1。</param>
public sealed record ProcessStat(
    string Name, string? Friendly, string? Path,
    double UpBps, double DownBps, long DayUp, long DayDown, int PidCount,
    double LoopShare);

/// <summary>
/// ETW 线程调用 Record 累加原始字节数；UI 定时器每秒调用 Tick 计算：
/// 各进程速率、当日累计、当日分小时累计、10 分钟速率曲线（总计+每进程）。
/// </summary>
public sealed class TrafficAggregator
{
    private sealed class PidCounter
    {
        public long Sent;
        public long Recv;
        public long Loop;          // 其中走本机回环的字节数（收发合计）
        public long LastSent;
        public long LastRecv;
        public long LastLoop;
        public DateTime LastActive = DateTime.Now;
    }

    private readonly ConcurrentDictionary<int, PidCounter> _pids = new();
    private readonly Dictionary<int, string> _names = new();
    private readonly Dictionary<string, string> _paths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _namePid = new(StringComparer.OrdinalIgnoreCase);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _lastTickSec;

    /// <summary>进程名 -> [当日累计上行, 当日累计下行]（字节）。</summary>
    private Dictionary<string, long[]> _day;

    /// <summary>进程名 -> long[48]：24 小时 × (上行, 下行) 交错存放。</summary>
    private Dictionary<string, long[]> _hourly;

    /// <summary>进程名 -> (当天第几分钟 -> [上行, 下行])，稀疏存放。</summary>
    private Dictionary<string, Dictionary<int, long[]>> _minute;

    private DateTime _dayDate;

    /// <summary>全机总速率曲线（10 分钟）。</summary>
    public RingBuffer TotalBuffer { get; } = new();

    private readonly Dictionary<string, RingBuffer> _buffers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _nameLastActive = new(StringComparer.OrdinalIgnoreCase);

    // 每秒复用的临时容器（Tick 只在 UI 线程调用，单线程安全），避免每秒新建
    private readonly Dictionary<string, (long Up, long Down, long Loop, int Pids)> _deltas = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _expiredScratch = new();

    public TrafficAggregator()
    {
        _dayDate = DateTime.Today;
        _day = HistoryStore.Load(_dayDate);
        _hourly = HistoryStore.LoadHourly(_dayDate);
        _minute = MinuteStore.Load(_dayDate);
    }

    /// <summary>该日期是否就是聚合器当前正在累计的那天（是的话要读内存而不是文件）。</summary>
    public bool IsToday(DateTime date) => date.Date == _dayDate;

    public IReadOnlyDictionary<string, long[]> TodayDaily => _day;
    public IReadOnlyDictionary<string, Dictionary<int, long[]>> TodayMinute => _minute;

    /// <summary>ETW 线程回调，必须极轻量。</summary>
    /// <param name="loopback">该事件是否为本机回环通信（应用连本地代理端口）。</param>
    public void Record(int pid, int sentBytes, int recvBytes, bool loopback = false)
    {
        var c = _pids.GetOrAdd(pid, _ => new PidCounter());
        if (sentBytes > 0) Interlocked.Add(ref c.Sent, sentBytes);
        if (recvBytes > 0) Interlocked.Add(ref c.Recv, recvBytes);
        if (loopback) Interlocked.Add(ref c.Loop, sentBytes + recvBytes);
    }

    /// <summary>
    /// 判断某进程是否为代理/转发类（其流量是别的应用的副本）。由 App 注入配置里的名单。
    /// 统计总量时会排除它们，避免翻倍。
    /// </summary>
    public Func<string, bool> IsRelay { get; set; } = _ => false;

    public (List<ProcessStat> Rows, double TotalUpBps, double TotalDownBps, long DayUp, long DayDown) Tick()
    {
        double now = _clock.Elapsed.TotalSeconds;
        double dt = Math.Max(0.2, now - _lastTickSec);
        _lastTickSec = now;

        // 跨天：归档昨日数据并清零
        if (DateTime.Today != _dayDate)
        {
            SaveDay();
            _dayDate = DateTime.Today;
            _day = new Dictionary<string, long[]>(StringComparer.OrdinalIgnoreCase);
            _hourly = new Dictionary<string, long[]>(StringComparer.OrdinalIgnoreCase);
            _minute = new Dictionary<string, Dictionary<int, long[]>>(StringComparer.OrdinalIgnoreCase);
            MinuteStore.Cleanup(MinuteRetentionDays);
        }

        var deltas = _deltas;
        deltas.Clear();

        foreach (var (pid, c) in _pids)
        {
            long sent = Interlocked.Read(ref c.Sent);
            long recv = Interlocked.Read(ref c.Recv);
            long loop = Interlocked.Read(ref c.Loop);
            long dUp = Math.Max(0, sent - c.LastSent);
            long dDown = Math.Max(0, recv - c.LastRecv);
            long dLoop = Math.Max(0, loop - c.LastLoop);
            c.LastSent = sent;
            c.LastRecv = recv;
            c.LastLoop = loop;

            if (dUp > 0 || dDown > 0)
            {
                c.LastActive = DateTime.Now;
            }
            else if (DateTime.Now - c.LastActive > TimeSpan.FromMinutes(10) && !IsAlive(pid))
            {
                _pids.TryRemove(pid, out _);
                _names.Remove(pid);
                continue;
            }

            string name = ResolveName(pid);
            _namePid[name] = pid;
            deltas.TryGetValue(name, out var v);
            deltas[name] = (v.Up + dUp, v.Down + dDown, v.Loop + dLoop, v.Pids + 1);
        }

        // 累入当日 / 分小时 / 分钟三级统计
        var stamp = DateTime.Now;
        int hour = stamp.Hour;
        int minuteIdx = stamp.Hour * 60 + stamp.Minute;
        foreach (var (name, v) in deltas)
        {
            if (v.Up == 0 && v.Down == 0) continue;

            if (!_day.TryGetValue(name, out var acc)) _day[name] = acc = new long[2];
            acc[0] += v.Up;
            acc[1] += v.Down;

            if (!_hourly.TryGetValue(name, out var h)) _hourly[name] = h = new long[48];
            h[hour * 2] += v.Up;
            h[hour * 2 + 1] += v.Down;

            if (!_minute.TryGetValue(name, out var byMinute))
                _minute[name] = byMinute = new Dictionary<int, long[]>();
            if (!byMinute.TryGetValue(minuteIdx, out var mb)) byMinute[minuteIdx] = mb = new long[2];
            mb[0] += v.Up;
            mb[1] += v.Down;
        }

        // 输出行 + 曲线采样
        var rows = new List<ProcessStat>(_day.Count);
        double totalUp = 0, totalDown = 0;
        long dayUp = 0, dayDown = 0;
        foreach (var (name, acc) in _day)
        {
            deltas.TryGetValue(name, out var v);
            double up = v.Up / dt, down = v.Down / dt;

            // 代理/转发进程的流量是其它应用流量的副本，计入总量会翻倍，故排除
            if (!IsRelay(name))
            {
                totalUp += up;
                totalDown += down;
                dayUp += acc[0];
                dayDown += acc[1];
            }

            long moved = v.Up + v.Down;
            double loopShare = moved > 0 ? Math.Min(1.0, v.Loop / (double)moved) : 0;

            _paths.TryGetValue(name, out var path);
            string? friendly = FriendlyName.Resolve(name, _namePid.GetValueOrDefault(name), path);
            rows.Add(new ProcessStat(name, friendly, path, up, down, acc[0], acc[1], v.Pids, loopShare));

            if (up > 0 || down > 0) _nameLastActive[name] = DateTime.Now;
            if (!_buffers.TryGetValue(name, out var buf)) _buffers[name] = buf = new RingBuffer();
            buf.Push(up, down);
        }
        TotalBuffer.Push(totalUp, totalDown);

        // 长期无流量的进程曲线缓冲释放，控制内存
        var cutoff = DateTime.Now - TimeSpan.FromMinutes(15);
        _expiredScratch.Clear();
        foreach (var (name, last) in _nameLastActive)
            if (last < cutoff) _expiredScratch.Add(name);
        foreach (var name in _expiredScratch)
        {
            _buffers.Remove(name);
            _nameLastActive.Remove(name);
        }

        return (rows, totalUp, totalDown, dayUp, dayDown);
    }

    /// <summary>取某进程的 10 分钟速率曲线；无数据返回 null。</summary>
    public RingBuffer? GetBuffer(string name) => _buffers.GetValueOrDefault(name);

    /// <summary>当日分小时数据（进程名 -> long[48]）。</summary>
    public IReadOnlyDictionary<string, long[]> TodayHourly => _hourly;

    /// <summary>分钟级数据保留天数，由 App 启动时从配置注入。</summary>
    public int MinuteRetentionDays { get; set; } = 30;

    /// <summary>定期落盘当日数据（供 App 定时调用及退出时调用）。</summary>
    public void SaveDay()
    {
        HistoryStore.Save(_dayDate, _day);
        HistoryStore.SaveHourly(_dayDate, _hourly);
        MinuteStore.Save(_dayDate, _minute);
    }

    private string ResolveName(int pid)
    {
        if (_names.TryGetValue(pid, out var cached)) return cached;

        string name;
        if (pid == 0) name = "Idle";
        else if (pid == 4) name = "System";
        else
        {
            try
            {
                using var p = Process.GetProcessById(pid);   // 用完即释放句柄，避免堆积到终结器队列
                name = p.ProcessName;
                if (!_paths.ContainsKey(name))
                {
                    try
                    {
                        var path = p.MainModule?.FileName;
                        if (!string.IsNullOrEmpty(path)) _paths[name] = path;
                    }
                    catch { /* 受保护进程拿不到路径，禁网等操作将不可用 */ }
                }
            }
            catch { name = $"PID {pid}"; }
        }
        _names[pid] = name;
        return name;
    }

    private static bool IsAlive(int pid)
    {
        if (pid == 0 || pid == 4) return true;
        try
        {
            using var p = Process.GetProcessById(pid);   // 同样及时释放句柄
            return !p.HasExited;
        }
        catch { return false; }
    }
}
