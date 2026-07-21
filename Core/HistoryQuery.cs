namespace NetSentry.Core;

/// <summary>时间颗粒度。</summary>
public enum Gran { Minute, Hour, Day }

/// <summary>一个时间格子的流量合计。</summary>
public sealed record Bucket(DateTime Time, long Up, long Down);

/// <summary>一段时间序列，BucketSeconds 是每格代表的秒数（换算平均速率用）。</summary>
public sealed record Series(List<Bucket> Buckets, double BucketSeconds);

/// <summary>某进程在一段时间内的总流量。</summary>
public sealed record ProcTotal(string Name, long Up, long Down);

/// <summary>
/// 统一的历史查询：按需从"分钟/小时/天"三级数据里取序列。
/// 今天的数据直接读聚合器内存（最新），过去的读磁盘文件。
/// </summary>
public static class HistoryQuery
{
    /// <summary>
    /// 只查"外网（走代理节点）"的流量序列。外网数据只有分钟级，
    /// 更粗的颗粒度由分钟数据聚合而来。
    /// </summary>
    public static Series GetProxy(ClashMonitor? clash, string? process,
        DateTime from, DateTime to, Gran gran)
    {
        // 先按分钟取出，再按需要合并成小时/天
        var buckets = new List<Bucket>();
        for (var d = from.Date; d <= to.Date; d = d.AddDays(1))
        {
            var data = clash != null && clash.IsToday(d)
                ? clash.TodayMinute
                : MinuteStore.Load(d, MinuteStore.ProxyPrefix);

            var up = new long[1440];
            var down = new long[1440];
            foreach (var (name, byMinute) in data)
            {
                if (!Match(name, process)) continue;
                foreach (var (m, v) in byMinute)
                {
                    if ((uint)m >= 1440) continue;
                    up[m] += v[0];
                    down[m] += v[1];
                }
            }
            for (int m = 0; m < 1440; m++)
            {
                var t = d.AddMinutes(m);
                if (t >= from && t < to) buckets.Add(new Bucket(t, up[m], down[m]));
            }
        }

        var series = new Series(buckets, 60);
        return gran switch
        {
            Gran.Hour => Merge(series, 60),
            Gran.Day => Merge(series, 1440),
            _ => series,
        };
    }

    /// <summary>把分钟序列按固定倍数合并（60=小时，1440=天）。</summary>
    private static Series Merge(Series s, int factor)
    {
        if (factor <= 1 || s.Buckets.Count == 0) return s;
        var merged = new List<Bucket>(s.Buckets.Count / factor + 1);
        for (int i = 0; i < s.Buckets.Count; i += factor)
        {
            long up = 0, down = 0;
            int n = Math.Min(factor, s.Buckets.Count - i);
            for (int j = 0; j < n; j++)
            {
                up += s.Buckets[i + j].Up;
                down += s.Buckets[i + j].Down;
            }
            merged.Add(new Bucket(s.Buckets[i].Time, up, down));
        }
        return new Series(merged, s.BucketSeconds * factor);
    }

    /// <summary>区间内各进程的外网流量排行。</summary>
    public static Dictionary<string, long[]> ProxyTotals(ClashMonitor? clash, DateTime from, DateTime to)
    {
        var totals = new Dictionary<string, long[]>(StringComparer.OrdinalIgnoreCase);
        for (var d = from.Date; d <= to.Date; d = d.AddDays(1))
        {
            var data = clash != null && clash.IsToday(d)
                ? clash.TodayMinute
                : MinuteStore.Load(d, MinuteStore.ProxyPrefix);

            foreach (var (name, byMinute) in data)
            {
                foreach (var (m, v) in byMinute)
                {
                    if ((uint)m >= 1440) continue;
                    var t = d.AddMinutes(m);
                    if (t < from || t >= to) continue;
                    if (!totals.TryGetValue(name, out var acc)) totals[name] = acc = new long[2];
                    acc[0] += v[0];
                    acc[1] += v[1];
                }
            }
        }
        return totals;
    }

    /// <summary>取 [from, to) 区间、指定颗粒度的序列；process 为 null 表示全部进程合计。</summary>
    public static Series Get(TrafficAggregator agg, string? process, DateTime from, DateTime to, Gran gran)
    {
        var buckets = new List<Bucket>();

        switch (gran)
        {
            case Gran.Day:
                for (var d = from.Date; d < to; d = d.AddDays(1))
                {
                    var data = agg.IsToday(d) ? agg.TodayDaily : HistoryStore.Load(d);
                    long up = 0, down = 0;
                    foreach (var (name, acc) in data)
                    {
                        if (!Match(name, process)) continue;
                        up += acc[0];
                        down += acc[1];
                    }
                    buckets.Add(new Bucket(d, up, down));
                }
                return new Series(buckets, 86400);

            case Gran.Hour:
                for (var d = from.Date; d <= to.Date; d = d.AddDays(1))
                {
                    var data = agg.IsToday(d) ? agg.TodayHourly : HistoryStore.LoadHourly(d);
                    var up = new long[24];
                    var down = new long[24];
                    foreach (var (name, arr) in data)
                    {
                        if (!Match(name, process) || arr.Length < 48) continue;
                        for (int h = 0; h < 24; h++)
                        {
                            up[h] += arr[h * 2];
                            down[h] += arr[h * 2 + 1];
                        }
                    }
                    for (int h = 0; h < 24; h++)
                    {
                        var t = d.AddHours(h);
                        if (t >= from && t < to) buckets.Add(new Bucket(t, up[h], down[h]));
                    }
                }
                return new Series(buckets, 3600);

            default:
                for (var d = from.Date; d <= to.Date; d = d.AddDays(1))
                {
                    var data = agg.IsToday(d) ? agg.TodayMinute : MinuteStore.Load(d);
                    var up = new long[1440];
                    var down = new long[1440];
                    foreach (var (name, byMinute) in data)
                    {
                        if (!Match(name, process)) continue;
                        foreach (var (m, v) in byMinute)
                        {
                            if ((uint)m >= 1440) continue;
                            up[m] += v[0];
                            down[m] += v[1];
                        }
                    }
                    for (int m = 0; m < 1440; m++)
                    {
                        var t = d.AddMinutes(m);
                        if (t >= from && t < to) buckets.Add(new Bucket(t, up[m], down[m]));
                    }
                }
                return new Series(buckets, 60);
        }
    }

    /// <summary>把过密的序列合并到最多 maxPoints 格，保证图表既好看又不卡。</summary>
    public static Series Resample(Series s, int maxPoints)
    {
        if (maxPoints < 1 || s.Buckets.Count <= maxPoints) return s;

        int factor = (int)Math.Ceiling(s.Buckets.Count / (double)maxPoints);
        var merged = new List<Bucket>(s.Buckets.Count / factor + 1);
        for (int i = 0; i < s.Buckets.Count; i += factor)
        {
            long up = 0, down = 0;
            int n = Math.Min(factor, s.Buckets.Count - i);
            for (int j = 0; j < n; j++)
            {
                up += s.Buckets[i + j].Up;
                down += s.Buckets[i + j].Down;
            }
            merged.Add(new Bucket(s.Buckets[i].Time, up, down));
        }
        return new Series(merged, s.BucketSeconds * factor);
    }

    /// <summary>区间内各进程的流量排行（整天区间走日数据，跨小时区间走分钟数据）。</summary>
    public static List<ProcTotal> TopProcesses(TrafficAggregator agg, DateTime from, DateTime to)
    {
        var totals = new Dictionary<string, long[]>(StringComparer.OrdinalIgnoreCase);

        bool wholeDays = from == from.Date && to == to.Date;
        if (wholeDays)
        {
            for (var d = from.Date; d < to; d = d.AddDays(1))
            {
                var data = agg.IsToday(d) ? agg.TodayDaily : HistoryStore.Load(d);
                foreach (var (name, acc) in data) Add(totals, name, acc[0], acc[1]);
            }
        }
        else
        {
            for (var d = from.Date; d <= to.Date; d = d.AddDays(1))
            {
                var data = agg.IsToday(d) ? agg.TodayMinute : MinuteStore.Load(d);
                foreach (var (name, byMinute) in data)
                {
                    foreach (var (m, v) in byMinute)
                    {
                        if ((uint)m >= 1440) continue;
                        var t = d.AddMinutes(m);
                        if (t >= from && t < to) Add(totals, name, v[0], v[1]);
                    }
                }
            }
        }

        return totals
            .Select(kv => new ProcTotal(kv.Key, kv.Value[0], kv.Value[1]))
            .OrderByDescending(p => p.Up)
            .ToList();
    }

    private static void Add(Dictionary<string, long[]> totals, string name, long up, long down)
    {
        if (!totals.TryGetValue(name, out var acc)) totals[name] = acc = new long[2];
        acc[0] += up;
        acc[1] += down;
    }

    private static bool Match(string name, string? process) =>
        process == null || name.Equals(process, StringComparison.OrdinalIgnoreCase);
}
