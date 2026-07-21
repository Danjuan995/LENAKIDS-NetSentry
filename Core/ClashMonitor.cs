using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace NetSentry.Core;

/// <summary>某进程当日经代理节点（外网）与直连的流量。</summary>
public sealed class ProxySplit
{
    public long ProxyUp, ProxyDown, DirectUp, DirectDown;
    public long ProxyTotal => ProxyUp + ProxyDown;
}

/// <summary>
/// 轮询 mihomo 的 /connections，按进程累计"走节点（外网）"与"直连"两类流量。
///
/// 注意：接口给的是**当前活动连接**的累计字节，所以按连接 id 记住上次的值做增量。
/// 两次轮询之间开完又关掉的短连接会漏掉——对视频、下载这类长连接影响很小，
/// 但外网总量会略低于真实值，属于已知取舍。
/// </summary>
public sealed class ClashMonitor : IDisposable
{
    private readonly object _lock = new();
    private readonly Dictionary<string, ProxySplit> _byProcess = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (long Up, long Down)> _lastConn = new();

    /// <summary>外网（走节点）流量的分钟级历史：进程名 -> (当天第几分钟 -> [上行, 下行])。</summary>
    private Dictionary<string, Dictionary<int, long[]>> _minute = new(StringComparer.OrdinalIgnoreCase);

    private DateTime _day = DateTime.Today;
    private System.Threading.Timer? _timer;
    private int _ticks;

    // ---- 实时速率：由 UI 每秒调用 SampleRates 计算 ----
    private long _lastSampleProxyUp, _lastSampleProxyDown;
    private readonly Dictionary<string, (long Up, long Down)> _lastSampleByProcess =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (double Up, double Down)> _rateByProcess =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RingBuffer> _buffers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>全机外网速率曲线（和主图表同一采样节奏）。</summary>
    public RingBuffer RateBuffer { get; } = new();

    /// <summary>当前全机外网速率（字节/秒）。</summary>
    public double ProxyUpBps { get; private set; }
    public double ProxyDownBps { get; private set; }

    /// <summary>取某进程的外网速率曲线；没有返回 null。</summary>
    public RingBuffer? GetBuffer(string process)
    {
        lock (_lock) return _buffers.GetValueOrDefault(Strip(process));
    }

    /// <summary>某进程当前的外网速率。</summary>
    public (double Up, double Down) RateFor(string process)
    {
        lock (_lock) return _rateByProcess.GetValueOrDefault(Strip(process));
    }

    /// <summary>
    /// 由 UI 定时器每秒调用一次：用累计量的增量算出外网速率，并推进曲线缓冲。
    /// 这样外网曲线和主曲线的采样节奏完全一致，时间轴才能对齐。
    /// </summary>
    public void SampleRates(double dtSeconds)
    {
        if (dtSeconds <= 0) return;
        lock (_lock)
        {
            long pu = 0, pd = 0;
            foreach (var (name, s) in _byProcess)
            {
                pu += s.ProxyUp;
                pd += s.ProxyDown;

                _lastSampleByProcess.TryGetValue(name, out var last);
                double up = Math.Max(0, s.ProxyUp - last.Up) / dtSeconds;
                double down = Math.Max(0, s.ProxyDown - last.Down) / dtSeconds;
                _lastSampleByProcess[name] = (s.ProxyUp, s.ProxyDown);
                _rateByProcess[name] = (up, down);

                if (!_buffers.TryGetValue(name, out var buf))
                {
                    // 只为真正有外网流量的进程分配曲线缓冲，控制内存
                    if (s.ProxyTotal == 0) continue;
                    _buffers[name] = buf = new RingBuffer();
                }
                buf.Push(up, down);
            }

            ProxyUpBps = Math.Max(0, pu - _lastSampleProxyUp) / dtSeconds;
            ProxyDownBps = Math.Max(0, pd - _lastSampleProxyDown) / dtSeconds;
            _lastSampleProxyUp = pu;
            _lastSampleProxyDown = pd;
            RateBuffer.Push(ProxyUpBps, ProxyDownBps);
        }
    }

    /// <summary>当日外网流量的分钟级数据（供历史统计使用）。</summary>
    public IReadOnlyDictionary<string, Dictionary<int, long[]>> TodayMinute
    {
        get { lock (_lock) return _minute; }
    }

    public bool IsToday(DateTime date) => date.Date == _day;

    /// <summary>Clash 接口是否可用。</summary>
    public bool Available { get; private set; }

    /// <summary>mihomo 自启动以来的全局累计量，用作校准参考。</summary>
    public long GlobalUp { get; private set; }
    public long GlobalDown { get; private set; }

    public void Start()
    {
        Load();
        // 首次立即执行，之后每 2 秒一次
        _timer = new System.Threading.Timer(_ => Poll(), null, 0, 2000);
    }

    public ProxySplit? Get(string processName)
    {
        lock (_lock) return _byProcess.GetValueOrDefault(Strip(processName));
    }

    /// <summary>当日总计。</summary>
    public (long ProxyUp, long ProxyDown, long DirectUp, long DirectDown) Totals()
    {
        lock (_lock)
        {
            long pu = 0, pd = 0, du = 0, dd = 0;
            foreach (var s in _byProcess.Values)
            {
                pu += s.ProxyUp; pd += s.ProxyDown;
                du += s.DirectUp; dd += s.DirectDown;
            }
            return (pu, pd, du, dd);
        }
    }

    private void Poll()
    {
        try
        {
            var json = ClashApi.Request("GET", "/connections");
            Available = json != null;
            if (json == null) return;

            RollDayIfNeeded();

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("uploadTotal", out var ut)) GlobalUp = ut.GetInt64();
            if (root.TryGetProperty("downloadTotal", out var dt)) GlobalDown = dt.GetInt64();

            if (!root.TryGetProperty("connections", out var conns) ||
                conns.ValueKind != JsonValueKind.Array)
                return;

            var seen = new HashSet<string>();

            lock (_lock)
            {
                foreach (var c in conns.EnumerateArray())
                {
                    if (!c.TryGetProperty("id", out var idEl)) continue;
                    var id = idEl.GetString();
                    if (id == null) continue;
                    seen.Add(id);

                    long up = c.TryGetProperty("upload", out var u) ? u.GetInt64() : 0;
                    long down = c.TryGetProperty("download", out var d) ? d.GetInt64() : 0;

                    // 增量：接口给的是该连接自建立以来的累计值
                    _lastConn.TryGetValue(id, out var last);
                    long dUp = Math.Max(0, up - last.Up);
                    long dDown = Math.Max(0, down - last.Down);
                    _lastConn[id] = (up, down);
                    if (dUp == 0 && dDown == 0) continue;

                    string proc = ReadProcess(c);
                    if (proc.Length == 0) continue;   // 进程识别还没覆盖到这条连接

                    var kind = Classify(c);
                    if (kind == Kind.Reject) continue;

                    if (!_byProcess.TryGetValue(proc, out var split))
                        _byProcess[proc] = split = new ProxySplit();

                    if (kind == Kind.Proxy)
                    {
                        split.ProxyUp += dUp;
                        split.ProxyDown += dDown;

                        // 同时记进分钟桶，供历史统计按时间查询
                        var now = DateTime.Now;
                        int minuteIdx = now.Hour * 60 + now.Minute;
                        if (!_minute.TryGetValue(proc, out var byMinute))
                            _minute[proc] = byMinute = new Dictionary<int, long[]>();
                        if (!byMinute.TryGetValue(minuteIdx, out var mb))
                            byMinute[minuteIdx] = mb = new long[2];
                        mb[0] += dUp;
                        mb[1] += dDown;
                    }
                    else { split.DirectUp += dUp; split.DirectDown += dDown; }
                }

                // 已关闭的连接从增量表里清掉，避免无限增长
                if (_lastConn.Count > seen.Count * 2 + 64)
                    foreach (var stale in _lastConn.Keys.Where(k => !seen.Contains(k)).ToList())
                        _lastConn.Remove(stale);
            }

            if (++_ticks % 30 == 0) Save();   // 每分钟落盘一次
        }
        catch { /* 单次轮询失败无所谓，下次再来 */ }
    }

    private enum Kind { Proxy, Direct, Reject }

    /// <summary>chains[0] 是本次实际使用的出口：DIRECT=直连，REJECT=被拒，其余=走节点。</summary>
    private static Kind Classify(JsonElement conn)
    {
        if (!conn.TryGetProperty("chains", out var chains) ||
            chains.ValueKind != JsonValueKind.Array || chains.GetArrayLength() == 0)
            return Kind.Direct;

        var first = chains[0].GetString() ?? "";
        if (first.StartsWith("REJECT", StringComparison.OrdinalIgnoreCase)) return Kind.Reject;
        if (first.Equals("DIRECT", StringComparison.OrdinalIgnoreCase)) return Kind.Direct;
        return Kind.Proxy;
    }

    private static string ReadProcess(JsonElement conn)
    {
        if (!conn.TryGetProperty("metadata", out var m)) return "";
        if (m.TryGetProperty("process", out var p) && p.GetString() is { Length: > 0 } s)
            return Strip(s);
        if (m.TryGetProperty("processPath", out var pp) && pp.GetString() is { Length: > 0 } path)
            return Strip(Path.GetFileName(path));
        return "";
    }

    private static string Strip(string name) =>
        name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;

    // ---------- 按天持久化，重启 NetSentry 后当天数据不丢 ----------

    private static string PathFor(DateTime d) =>
        Path.Combine(AppConfig.DataDir, "history", $"proxy-{d:yyyy-MM-dd}.json");

    private void RollDayIfNeeded()
    {
        if (DateTime.Today == _day) return;
        Save();
        lock (_lock)
        {
            _day = DateTime.Today;
            _byProcess.Clear();
            _lastConn.Clear();
            _minute = new Dictionary<string, Dictionary<int, long[]>>(StringComparer.OrdinalIgnoreCase);
            _lastSampleByProcess.Clear();
            _rateByProcess.Clear();
            _buffers.Clear();
            _lastSampleProxyUp = _lastSampleProxyDown = 0;
        }
    }

    public void Save()
    {
        try
        {
            Dictionary<string, long[]> snap;
            Dictionary<string, Dictionary<int, long[]>> minuteSnap;
            lock (_lock)
            {
                snap = _byProcess.ToDictionary(
                    kv => kv.Key,
                    kv => new[] { kv.Value.ProxyUp, kv.Value.ProxyDown, kv.Value.DirectUp, kv.Value.DirectDown });
                minuteSnap = _minute.ToDictionary(
                    kv => kv.Key,
                    kv => new Dictionary<int, long[]>(kv.Value));
            }

            Directory.CreateDirectory(Path.Combine(AppConfig.DataDir, "history"));
            File.WriteAllText(PathFor(_day), JsonSerializer.Serialize(snap,
                new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            MinuteStore.Save(_day, minuteSnap, MinuteStore.ProxyPrefix);
        }
        catch { /* 落盘失败不影响监控 */ }
    }

    private void Load()
    {
        try
        {
            lock (_lock) _minute = MinuteStore.Load(_day, MinuteStore.ProxyPrefix);

            var f = PathFor(_day);
            if (!File.Exists(f)) return;
            var data = JsonSerializer.Deserialize<Dictionary<string, long[]>>(File.ReadAllText(f));
            if (data == null) return;
            lock (_lock)
                foreach (var (k, v) in data)
                    if (v.Length >= 4)
                    {
                        _byProcess[k] = new ProxySplit
                        { ProxyUp = v[0], ProxyDown = v[1], DirectUp = v[2], DirectDown = v[3] };
                        // 重启后不要把历史累计当成一秒内的增量
                        _lastSampleByProcess[k] = (v[0], v[1]);
                        _lastSampleProxyUp += v[0];
                        _lastSampleProxyDown += v[1];
                    }
        }
        catch { /* 文件损坏就从零开始 */ }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        Save();
    }
}
