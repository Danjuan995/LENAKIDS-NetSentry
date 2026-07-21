using System.IO;

namespace NetSentry.Core;

/// <summary>
/// 三条预警规则：
/// 1. 任一进程上行速率超阈值并持续 N 秒；
/// 2. 黑名单进程产生明显上行流量（点名预警）；
/// 3. 非白名单进程当日累计上行超配额。
/// 触发时抛 Alert 事件（App 层弹通知），并写入 alerts.log。
/// </summary>
public sealed class AlertEngine
{
    private readonly AppConfig _cfg;
    private readonly Dictionary<string, double> _sustain = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _cooldown = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _quotaAlerted = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _quotaDate = DateTime.Today;

    /// <summary>本次采样中处于预警状态的进程名（供 UI 标记）。</summary>
    public HashSet<string> ActiveAlerts { get; } = new(StringComparer.OrdinalIgnoreCase);

    public event Action<string, string>? Alert;   // (标题, 内容)

    public AlertEngine(AppConfig cfg) => _cfg = cfg;

    public void Evaluate(List<ProcessStat> rows, double dtSeconds)
    {
        ActiveAlerts.Clear();

        if (DateTime.Today != _quotaDate)
        {
            _quotaDate = DateTime.Today;
            _quotaAlerted.Clear();
        }

        double rateThresholdBps = _cfg.UploadRateThresholdMbps * 1024 * 1024 / 8;
        double blacklistMinBps = _cfg.BlacklistMinUploadKBps * 1024;
        double quotaBytes = _cfg.DailyUploadQuotaGB * 1024L * 1024 * 1024;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var row in rows)
        {
            seen.Add(row.Name);

            // 白名单：确认过的正常业务，任何规则都不再打扰
            if (_cfg.IsWhitelisted(row.Name))
            {
                _sustain.Remove(row.Name);
                continue;
            }

            // 规则一：上行速率阈值 + 持续时间
            if (row.UpBps >= rateThresholdBps)
            {
                _sustain.TryGetValue(row.Name, out var s);
                s += dtSeconds;
                _sustain[row.Name] = s;
                if (s >= _cfg.UploadSustainSeconds)
                {
                    ActiveAlerts.Add(row.Name);
                    Raise("rate:" + row.Name, "上行流量异常",
                        $"{row.Name} 上行 {Fmt.Rate(row.UpBps)}，已持续 {(int)s} 秒");
                }
            }
            else
            {
                _sustain.Remove(row.Name);
            }

            // 规则二：黑名单进程偷跑
            if (row.UpBps >= blacklistMinBps && _cfg.IsBlacklisted(row.Name))
            {
                ActiveAlerts.Add(row.Name);
                Raise("black:" + row.Name, "流氓软件偷跑上行",
                    $"{row.Name}（黑名单）正在上行 {Fmt.Rate(row.UpBps)}，今日累计上行 {Fmt.Bytes(row.DayUp)}");
            }

            // 规则三：当日累计上行配额（白名单已在循环开头跳过）
            if (row.DayUp >= quotaBytes && _quotaAlerted.Add(row.Name))
            {
                ActiveAlerts.Add(row.Name);
                Raise("quota:" + row.Name, "当日上行流量超配额",
                    $"{row.Name} 今日累计上行 {Fmt.Bytes(row.DayUp)}，超过配额 {_cfg.DailyUploadQuotaGB} GB");
            }
        }

        // 消失的进程清掉持续计时
        foreach (var name in _sustain.Keys.Where(n => !seen.Contains(n)).ToList())
            _sustain.Remove(name);
    }

    private void Raise(string key, string title, string message)
    {
        var now = DateTime.Now;
        if (_cooldown.TryGetValue(key, out var last) &&
            now - last < TimeSpan.FromMinutes(_cfg.AlertCooldownMinutes))
            return;
        _cooldown[key] = now;

        try
        {
            File.AppendAllText(Path.Combine(AppConfig.DataDir, "alerts.log"),
                $"[{now:yyyy-MM-dd HH:mm:ss}] {title} | {message}{Environment.NewLine}");
        }
        catch { /* 日志失败不影响通知 */ }

        Alert?.Invoke(title, message);
    }
}
